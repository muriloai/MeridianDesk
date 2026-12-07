using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public sealed record GoogleOAuthClientOptions(string ClientId, string? ClientSecret = null);

public sealed class GoogleOAuthDesktopAdapter(
    GoogleOAuthClientOptions options,
    HttpClient httpClient,
    Action<Uri>? openBrowser = null,
    MeridianDesk.Infrastructure.Vault.IVaultSession? vaultSession = null,
    IAppDeploymentEnvironment? deploymentEnvironment = null) : IGoogleAuthPort
{
    public static readonly TimeSpan LoopbackCallbackTimeout = TimeSpan.FromMinutes(3);

    public Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        IReadOnlyList<string> scopes,
        CancellationToken cancellationToken = default) =>
        AuthorizeInteractiveAsync(scopes, credentialOverride: null, cancellationToken);

    public async Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        IReadOnlyList<string> scopes,
        OAuthClientCredentials? credentialOverride,
        CancellationToken cancellationToken = default)
    {
        var (clientId, clientSecret) = credentialOverride is not null && !string.IsNullOrWhiteSpace(credentialOverride.ClientId)
            ? (credentialOverride.ClientId.Trim(),
               string.IsNullOrWhiteSpace(credentialOverride.ClientSecret) ? null : credentialOverride.ClientSecret.Trim())
            : await ResolveCredentialsAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new UserSafeException(Strings.GoogleAuth_ConfigureCredentialsFirst);
        }

        var port = GetAvailableLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/callback/";
        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = GenerateCodeChallenge(codeVerifier);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        var scopeParam = Uri.EscapeDataString(string.Join(' ', scopes));
        var authUrl =
            $"https://accounts.google.com/o/oauth2/v2/auth?client_id={Uri.EscapeDataString(clientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&response_type=code&scope={scopeParam}" +
            $"&code_challenge={codeChallenge}&code_challenge_method=S256" +
            $"&state={state}&access_type=offline&prompt=consent";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        (openBrowser ?? DefaultOpenBrowser)(new Uri(authUrl));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(LoopbackCallbackTimeout);
        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync().WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UserSafeException(Strings.GoogleAuth_CallbackTimedOut);
        }
        var query = context.Request.QueryString;
        var returnedState = query["state"];
        var code = query["code"];
        var error = query["error"];

        var responseHtml = string.IsNullOrEmpty(error)
            ? Strings.GoogleAuth_HtmlSuccess
            : Strings.Format(Strings.GoogleAuth_HtmlCancelled, WebUtility.HtmlEncode(error));

        var buffer = Encoding.UTF8.GetBytes(responseHtml);
        context.Response.ContentLength64 = buffer.Length;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.OutputStream.WriteAsync(buffer, cancellationToken);
        context.Response.Close();

        if (!string.IsNullOrEmpty(error))
        {
            throw new UserSafeException(Strings.Format(Strings.GoogleAuth_DeniedFormat, ErrorSanitizer.SanitizeField(error)));
        }

        if (!string.Equals(state, returnedState, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(code))
        {
            throw new UserSafeException(Strings.GoogleAuth_InvalidCallbackState);
        }

        return await ExchangeCodeAsync(clientId, clientSecret, code, codeVerifier, redirectUri, string.Join(' ', scopes), cancellationToken);
    }

    public async Task<OAuthTokenResult> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var (clientId, clientSecret) = await ResolveCredentialsAsync(cancellationToken);
        return await RefreshTokenWithCredentialsAsync(refreshToken, clientId, clientSecret, cancellationToken);
    }

    public Task<OAuthTokenResult> RefreshTokenAsync(
        string refreshToken,
        OAuthClientCredentials? credentialOverride,
        CancellationToken cancellationToken = default)
    {
        if (credentialOverride is not null && !string.IsNullOrWhiteSpace(credentialOverride.ClientId))
        {
            return RefreshTokenWithCredentialsAsync(
                refreshToken,
                credentialOverride.ClientId.Trim(),
                string.IsNullOrWhiteSpace(credentialOverride.ClientSecret) ? null : credentialOverride.ClientSecret.Trim(),
                cancellationToken);
        }

        return RefreshTokenAsync(refreshToken, cancellationToken);
    }

    private async Task<OAuthTokenResult> RefreshTokenWithCredentialsAsync(
        string refreshToken,
        string clientId,
        string? clientSecret,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new UserSafeException(Strings.GoogleAuth_ConfigureProfileBeforeSync);
        }

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            form["client_secret"] = clientSecret;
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
        string clientId,
        string? clientSecret,
        string code,
        string codeVerifier,
        string redirectUri,
        string fallbackScopes,
        CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            form["client_secret"] = clientSecret;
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

    private async Task<(string ClientId, string? ClientSecret)> ResolveCredentialsAsync(CancellationToken cancellationToken)
    {
        if (vaultSession is not null && vaultSession.IsVaultOpened)
        {
            using var db = vaultSession.CreateDbContext();
            var profile = (await db.GoogleOAuthProfiles.AsNoTracking()
                .ToListAsync(cancellationToken))
                .OrderBy(p => p.CreatedAtUtc)
                .FirstOrDefault();
            if (profile is not null)
            {
                var decId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.OAuthClientIdPurpose);
                var decSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.OAuthClientSecretPurpose);
                if (!string.IsNullOrWhiteSpace(decId))
                {
                    return (decId.Trim(), string.IsNullOrWhiteSpace(decSecret) ? null : decSecret.Trim());
                }
            }
        }

        var allowHostEnvFallback = deploymentEnvironment?.IsZeroResidueActive(vaultSession?.Paths.VaultFilePath) != true;
        var envOrOptionId = allowHostEnvFallback ? Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID") : null;
        var clientId = !string.IsNullOrWhiteSpace(options.ClientId) ? options.ClientId : envOrOptionId ?? string.Empty;
        var clientSecret = !string.IsNullOrWhiteSpace(options.ClientSecret)
            ? options.ClientSecret
            : (allowHostEnvFallback ? Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_SECRET") : null);
        return (clientId.Trim(), string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim());
    }

    public static bool TryParseClientSecretsJson(string json, out string clientId, out string? clientSecret)
    {
        clientId = string.Empty;
        clientSecret = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("installed", out var installed))
            {
                root = installed;
            }
            else if (root.TryGetProperty("web", out var web))
            {
                root = web;
            }

            if (root.TryGetProperty("client_id", out var idProp))
            {
                var id = idProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(id))
                {
                    clientId = id;
                    clientSecret = root.TryGetProperty("client_secret", out var secProp)
                        ? secProp.GetString()?.Trim()
                        : null;
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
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
