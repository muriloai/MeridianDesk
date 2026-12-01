using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.Infrastructure.Google;

public sealed record GoogleOAuthClientOptions(string ClientId, string? ClientSecret = null);

public sealed class GoogleOAuthDesktopAdapter(
    GoogleOAuthClientOptions options,
    HttpClient httpClient,
    Action<Uri>? openBrowser = null) : IGoogleAuthPort
{
    public async Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        IReadOnlyList<string> scopes,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.ClientId))
        {
            throw new InvalidOperationException("O ClientId OAuth do aplicativo não está configurado.");
        }

        var port = GetAvailableLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/callback/";
        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = GenerateCodeChallenge(codeVerifier);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        var scopeParam = Uri.EscapeDataString(string.Join(' ', scopes));
        var authUrl =
            $"https://accounts.google.com/o/oauth2/v2/auth?client_id={Uri.EscapeDataString(options.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&response_type=code&scope={scopeParam}" +
            $"&code_challenge={codeChallenge}&code_challenge_method=S256" +
            $"&state={state}&access_type=offline&prompt=consent";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        (openBrowser ?? DefaultOpenBrowser)(new Uri(authUrl));

        var context = await listener.GetContextAsync().WaitAsync(cancellationToken);
        var query = context.Request.QueryString;
        var returnedState = query["state"];
        var code = query["code"];
        var error = query["error"];

        var responseHtml = string.IsNullOrEmpty(error)
            ? "<html><body><h3>Autorização concluída. Você pode fechar esta aba e voltar ao Meridian Desk.</h3></body></html>"
            : $"<html><body><h3>Autorização cancelada ou recusada ({WebUtility.HtmlEncode(error)}).</h3></body></html>";

        var buffer = Encoding.UTF8.GetBytes(responseHtml);
        context.Response.ContentLength64 = buffer.Length;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.OutputStream.WriteAsync(buffer, cancellationToken);
        context.Response.Close();

        if (!string.IsNullOrEmpty(error))
        {
            throw new InvalidOperationException($"Autorização Google recusada: {error}");
        }

        if (!string.Equals(state, returnedState, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("Retorno OAuth inválido ou estado divergente.");
        }

        return await ExchangeCodeAsync(code, codeVerifier, redirectUri, string.Join(' ', scopes), cancellationToken);
    }

    public async Task<OAuthTokenResult> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        };
        if (!string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            form["client_secret"] = options.ClientSecret;
        }

        using var res = await httpClient.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form), cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("access_token").GetString() ?? "";
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        var scope = root.TryGetProperty("scope", out var sc) ? sc.GetString() ?? "" : "";

        var (sub, email, name) = await FetchUserInfoAsync(accessToken, cancellationToken);
        return new OAuthTokenResult(sub, email, name, accessToken, refreshToken, DateTimeOffset.UtcNow.AddSeconds(expiresIn), scope);
    }

    private async Task<OAuthTokenResult> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        string fallbackScopes,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        };
        if (!string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            form["client_secret"] = options.ClientSecret;
        }

        using var res = await httpClient.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form), cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("access_token").GetString() ?? "";
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        var scope = root.TryGetProperty("scope", out var sc) ? sc.GetString() ?? fallbackScopes : fallbackScopes;

        var (sub, email, name) = await FetchUserInfoAsync(accessToken, cancellationToken);
        return new OAuthTokenResult(sub, email, name, accessToken, refreshToken, DateTimeOffset.UtcNow.AddSeconds(expiresIn), scope);
    }

    private async Task<(string Sub, string Email, string Name)> FetchUserInfoAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var root = doc.RootElement;
        var sub = root.TryGetProperty("sub", out var s) ? s.GetString() ?? "" : "";
        var email = root.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";
        var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? email : email;
        return (sub, email, name);
    }

    private static int GetAvailableLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string GenerateCodeVerifier()
        => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string GenerateCodeChallenge(string verifier)
        => Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void DefaultOpenBrowser(Uri uri)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = uri.ToString(),
            UseShellExecute = true
        });
    }
}
