using System.Net;
using System.Text;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class GoogleCompatibilityAndMultiVersionTests
{
    private static VaultPaths CreateTempPaths(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_gcompat_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return VaultPaths.CreateDefault(root);
    }

    private static void SafeCleanup(VaultPaths paths)
    {
        try
        {
            if (Directory.Exists(paths.DataDirectory))
                Directory.Delete(paths.DataDirectory, recursive: true);
        }
        catch { }
    }

    [TestMethod]
    public async Task GoogleCompatibilityProbe_DetectsDeprecated410AndOfflineWithoutDisruptingLocalVault()
    {
        var paths = CreateTempPaths("probe");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaProbe123", "probe", Argon2Parameters.FastForTests)).IsSuccess);

            var endpoint = new FakeCompatibilityEndpoint { NetworkAvailable = false };
            var probe = new GoogleCompatibilityProbe(session, endpoint);

            // 1. Offline mode returns Offline status cleanly
            var offline = await probe.CheckPreConnectCompatibilityAsync();
            Assert.AreEqual(SyncHealthStatus.Offline, offline.Status);

            // 2. Broken / deprecated API contract (410 Gone) locks Google sync with RequiresAppUpdate
            endpoint.NetworkAvailable = true;
            endpoint.NextResponse = new GoogleEndpointHealthResponse(true, HttpStatusCode.Gone);
            var gone = await probe.CheckPreConnectCompatibilityAsync();
            Assert.AreEqual(SyncHealthStatus.RequiresAppUpdate, gone.Status);
            Assert.IsFalse(string.IsNullOrWhiteSpace(gone.Message));

            // 3. Upgrade Required (426) also locks Google sync
            endpoint.NextResponse = new GoogleEndpointHealthResponse(true, (HttpStatusCode)426);
            var upgradeReq = await probe.CheckPreConnectCompatibilityAsync();
            Assert.AreEqual(SyncHealthStatus.RequiresAppUpdate, upgradeReq.Status);

            // 4. Healthy (200) unlocks connection
            endpoint.NextResponse = new GoogleEndpointHealthResponse(true, HttpStatusCode.OK);
            var ok = await probe.CheckPreConnectCompatibilityAsync();
            Assert.AreEqual(SyncHealthStatus.Healthy, ok.Status);
        }
        finally
        {
            SafeCleanup(paths);
        }
    }

    [TestMethod]
    public async Task CheckRemoteCompatibility_DetectsNewerRemoteManifestAndBlocksOverwrite()
    {
        var paths = CreateTempPaths("remote_newer");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 5, 10, 0, 0, TimeSpan.Zero));
        var drive = new GoogleAccountLifecycleTests.MemoryAppDataDrive();

        try
        {
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaApp123", "local", Argon2Parameters.FastForTests)).IsSuccess);

            var key = GooglePrivateVaultCipher.CreateAccountKey();
            var recoveryJson = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial("shared-google-user", key));
            await drive.UploadAsync("tok", "meridian-private-vault-key-v1.json", null, recoveryJson);

            var newerManifest = new GoogleRemoteHeadManifest(
                ManifestVersion: 1,
                GoogleAccountId: "shared-google-user",
                ActiveRemoteSchemaVersion: 99,
                ActiveSeriesLabel: "v99.0",
                ActiveStreamPrefix: "meridian-private-vault-s99-",
                ActiveHeadCommitId: "commit-99",
                LastSyncedWriteAtUtc: time.GetUtcNow());
            await drive.UploadAsync(
                "tok",
                GoogleRemoteManifestCodec.ManifestFileName,
                null,
                GoogleRemoteManifestCodec.EncryptManifest("shared-google-user", key, newerManifest));

            Guid accId;
            using (var db = session.CreateDbContext())
            {
                var acc = new ConnectedAccount
                {
                    ExternalAccountId = "shared-google-user",
                    Email = "user@gmail.com",
                    DisplayName = "User",
                    EncryptedAccessToken = session.ProtectSecret("tok", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = session.ProtectSecret("ref", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                db.Notes.Add(new NoteItem { OwnerAccountId = acc.Id, Title = "Local Note", Body = "Keep safe" });
                await db.SaveChangesAsync();
                accId = acc.Id;
            }

            var sync = new GooglePrivateVaultSyncService(drive, session, time);
            using (var db = session.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == accId);
                var compat = await sync.CheckRemoteCompatibilityAsync(db, acc, "tok");
                Assert.AreEqual(SyncHealthStatus.RemoteSchemaNewer, compat.Status);

                var blockedSync = await sync.SyncAsync(db, acc, "tok", allowUpload: true);
                Assert.IsFalse(string.IsNullOrWhiteSpace(blockedSync.Notice));
                Assert.AreEqual(0, drive.CommitUploadCount);
            }
        }
        finally
        {
            SafeCleanup(paths);
        }
    }

    private sealed class FakeCompatibilityEndpoint : IGoogleCompatibilityEndpoint
    {
        public bool NetworkAvailable { get; set; } = true;
        public GoogleEndpointHealthResponse NextResponse { get; set; } = new(true, HttpStatusCode.OK);
        public bool IsNetworkAvailable() => NetworkAvailable;
        public Task<GoogleEndpointHealthResponse> CheckContractAsync(CancellationToken cancellationToken = default) => Task.FromResult(NextResponse);
    }
}
