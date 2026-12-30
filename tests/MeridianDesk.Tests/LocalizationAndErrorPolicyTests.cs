using System.Globalization;
using System.Net;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.Extensions.Logging;

namespace MeridianDesk.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class LocalizationAndErrorPolicyTests
{
    [GeneratedRegex(@"\{(\d+)(?:[^}]*)\}")]
    private static partial Regex FormatPlaceholderRegex();

    [TestMethod]
    public void ResxResources_AllKeysExistInEnglishAndPortugueseWithMatchingPlaceholders()
    {
        var enCulture = CultureInfo.GetCultureInfo("en");
        var ptCulture = CultureInfo.GetCultureInfo("pt-BR");

        var properties = typeof(Strings)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string) && p.Name != nameof(Strings.Culture))
            .ToList();

        Assert.IsGreaterThan(1000, properties.Count, $"Expected >1000 localized keys, found {properties.Count}.");

        var manager = Strings.ResourceManager;
        var neutralAttr = typeof(Strings).Assembly.GetCustomAttribute<NeutralResourcesLanguageAttribute>();
        Assert.AreEqual("en", neutralAttr?.CultureName);

        foreach (var prop in properties)
        {
            var enValue = manager.GetString(prop.Name, enCulture);
            var ptValue = manager.GetString(prop.Name, ptCulture);

            Assert.IsFalse(string.IsNullOrWhiteSpace(enValue), $"Missing neutral/en resource for key '{prop.Name}'.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(ptValue), $"Missing pt-BR resource for key '{prop.Name}'.");

            var enPlaceholders = FormatPlaceholderRegex()
                .Matches(enValue!)
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .OrderBy(x => x)
                .ToArray();
            var ptPlaceholders = FormatPlaceholderRegex()
                .Matches(ptValue!)
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .OrderBy(x => x)
                .ToArray();

            CollectionAssert.AreEqual(
                enPlaceholders,
                ptPlaceholders,
                $"Placeholder index mismatch for key '{prop.Name}': EN='{enValue}' vs PT-BR='{ptValue}'.");
        }
    }

    [TestMethod]
    public void StringsCultureSwitch_ResolvesEnglishAndPortugueseAtRuntime()
    {
        var previousStringsCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            Assert.IsFalse(string.IsNullOrWhiteSpace(Strings.Login_ViewLocationButton));
            var enIncompatible = Strings.Format(Strings.Vault_SchemaIncompatible, "vault-data", 0, 1);
            Assert.Contains("vault-data", enIncompatible);
            Assert.Contains("selected vault", enIncompatible, StringComparison.OrdinalIgnoreCase);

            Strings.Culture = CultureInfo.GetCultureInfo("pt-BR");
            Assert.IsFalse(string.IsNullOrWhiteSpace(Strings.Login_ViewLocationButton));
            var ptIncompatible = Strings.Format(Strings.Vault_SchemaIncompatible, "vault-data", 0, 1);
            Assert.Contains("vault-data", ptIncompatible);
            Assert.Contains("cofre selecionado", ptIncompatible, StringComparison.OrdinalIgnoreCase);
            Assert.AreNotEqual(enIncompatible, ptIncompatible);
        }
        finally
        {
            Strings.Culture = previousStringsCulture;
        }
    }

    [TestMethod]
    public void VaultSchemaVersion_IsV1_And_VersionIsConfiguredOnAppAssembly()
    {
        int actualSchemaVersion = VaultSessionService.CurrentSchemaVersionValue;
        Assert.AreEqual(1, actualSchemaVersion);

        var paths = VaultPaths.CreateDefault(@"C:\temp\meridian\vault-data", @"C:\temp\meridian\backups");
        Assert.AreEqual("vault-data", paths.GetFolderLabel());

        var appVersion = typeof(MeridianDesk.App.App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.IsFalse(string.IsNullOrWhiteSpace(appVersion));
        Assert.StartsWith("0.1.0", appVersion);
    }

    [TestMethod]
    public async Task ErrorSanitizerAndLogs_HideSensitiveDataFromUsers_And_SimplifyReleaseLogs()
    {
        const string sensitiveSecret = "CPF-999.888.777-66 access_token=ya29.super-secret-oauth-token C:\\Users\\alice\\vault.db";
        var rawException = new IOException($"Failure reading {sensitiveSecret}");

        var userMessage = ErrorSanitizer.ToUserSafeMessage(
            rawException,
            "Safe fallback error.",
            cancelledMessage: "Cancelled.",
            unauthorizedMessage: "Unauthorized.",
            forbiddenMessage: "Forbidden.",
            notFoundMessage: "Not found.",
            rateLimitedMessage: "Rate limited.");

        Assert.AreEqual("Safe fallback error.", userMessage);
        Assert.DoesNotContain("999.888.777-66", userMessage);
        Assert.DoesNotContain("ya29.super-secret", userMessage);
        Assert.DoesNotContain(@"C:\Users\alice", userMessage);

        var http401 = new HttpRequestException("Bearer secret-token-value", null, HttpStatusCode.Unauthorized);
        Assert.AreEqual("Unauthorized.", ErrorSanitizer.ToUserSafeMessage(http401, "Safe fallback error.", unauthorizedMessage: "Unauthorized."));

        var safeEx = new UserSafeException("Please enter a task title.");
        Assert.IsInstanceOfType<InvalidOperationException>(safeEx);
        Assert.AreEqual("Please enter a task title.", ErrorSanitizer.ToUserSafeMessage(safeEx, "Safe fallback error."));

        var root = Path.Combine(Path.GetTempPath(), $"md_errlog_{Guid.NewGuid():N}");
        try
        {
            var appLogPath = Path.Combine(root, "diag.log");
            var transferLogPath = Path.Combine(root, "transfer.log");
            var appLog = new AppDiagnosticLog(path: appLogPath);
            var transferLog = new TransferDiagnosticLog(path: transferLogPath);

            appLog.RecordException("VaultSync", "TestStage", rawException, "corr-123");
            appLog.RecordLogEntry(LogLevel.Error, "MeridianDesk.Test", 42, $"Secret message {sensitiveSecret}", rawException);
            await transferLog.TryWriteAsync(
                new RecordTransferOperation
                {
                    RecordKind = TransferRecordKind.Contact,
                    State = TransferOperationState.ReadyToApply
                },
                "create-dest",
                rawException);

            var diagText = await File.ReadAllTextAsync(appLogPath);
            var transferText = await File.ReadAllTextAsync(transferLogPath);

            bool detailedLogging = ErrorSanitizer.IsDetailedLoggingEnabled;
#if DEBUG
            Assert.IsTrue(detailedLogging);
            Assert.Contains("|DEBUG|", diagText);
            Assert.Contains("CPF-999.888.777-66", diagText);
            Assert.Contains("|DEBUG|", transferText);
            Assert.Contains("access_token=[REDACTED]", transferText);
            Assert.DoesNotContain("ya29.super-secret-oauth-token", transferText);
#else
            Assert.IsFalse(detailedLogging);
            Assert.Contains("|RELEASE|", diagText);
            Assert.Contains(typeof(IOException).FullName!, diagText);
            Assert.DoesNotContain("CPF-999.888.777-66", diagText);
            Assert.DoesNotContain("ya29.super-secret", diagText);
            Assert.DoesNotContain(@"C:\Users\alice", diagText);
            Assert.DoesNotContain("Secret message", diagText);

            Assert.Contains("|RELEASE|", transferText);
            Assert.Contains(typeof(IOException).FullName!, transferText);
            Assert.DoesNotContain("CPF-999.888.777-66", transferText);
            Assert.DoesNotContain("ya29.super-secret", transferText);
            Assert.DoesNotContain(@"C:\Users\alice", transferText);
#endif
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
