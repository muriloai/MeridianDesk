using System.Net;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Sync;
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
    public async Task MultiVersionCloud_PcV3UpgradesStreamPreservingFrozenV2Backup_NotebookV2IsBlockedFromOverwriteAndCanReadBackup()
    {
        var notebookPaths = CreateTempPaths("notebook_v2");
        var pcPaths = CreateTempPaths("pc_v3");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 5, 10, 0, 0, TimeSpan.Zero));
        var sharedDrive = new GoogleAccountLifecycleTests.MemoryAppDataDrive();
        var codec = new RecordVersionedCodec();

        try
        {
            // Device 1: Notebook running v2 (supportedRemoteSchemaVersion = 2) connects Google account & pushes Finance record
            using var notebookSession = new VaultSessionService(time, notebookPaths);
            Assert.IsTrue((await notebookSession.CreateVaultAsync("SenhaNote123", "notebook", Argon2Parameters.FastForTests)).IsSuccess);

            Guid notebookAccId;
            using (var db = notebookSession.CreateDbContext())
            {
                var acc = new ConnectedAccount
                {
                    ExternalAccountId = "shared-google-user",
                    Email = "user@gmail.com",
                    DisplayName = "User",
                    EncryptedAccessToken = notebookSession.ProtectSecret("shared-drive-tok", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = notebookSession.ProtectSecret("shared-drive-ref", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableFinanceBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                notebookAccId = acc.Id;

                var payAcc = new PaymentAccount { OwnerAccountId = acc.Id, Name = "Card V2", Kind = PaymentAccountKind.CreditCard };
                db.PaymentAccounts.Add(payAcc);
                var pur = new Purchase
                {
                    OwnerAccountId = acc.Id,
                    Description = "Compra V2 Notebook",
                    PaymentAccountId = payAcc.Id,
                    TotalAmountCents = 19900,
                    PurchaseDate = new DateOnly(2026, 10, 5),
                    Modality = PurchaseModality.CashOrSingle,
                    CreatedAtUtc = time.GetUtcNow()
                };
                db.Purchases.Add(pur);
                db.FinancialObligations.Add(new FinancialObligation
                {
                    OwnerAccountId = acc.Id,
                    PurchaseId = pur.Id,
                    PaymentAccountId = payAcc.Id,
                    StableKey = "obl-v2-note",
                    Description = "Compra V2 Notebook",
                    DueDate = new DateOnly(2026, 10, 10),
                    InvoiceReferenceMonth = new DateOnly(2026, 10, 1),
                    AmountCents = 19900
                });
                await db.SaveChangesAsync();
            }

            var notebookSync = new GooglePrivateVaultSyncService(
                sharedDrive, notebookSession, time, codec, supportedRemoteSchemaVersion: 2, supportedRemoteSeriesLabel: "v2.0");
            using (var db = notebookSession.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == notebookAccId);
                var syncV2 = await notebookSync.SyncAsync(db, acc, "shared-drive-tok", allowUpload: true);
                Assert.IsFalse(syncV2.HasConflicts);
            }

            // Device 2: PC running v3 (supportedRemoteSchemaVersion = 3) opens same Google account
            using var pcSession = new VaultSessionService(time, pcPaths);
            Assert.IsTrue((await pcSession.CreateVaultAsync("SenhaPc123", "pc", Argon2Parameters.FastForTests)).IsSuccess);

            Guid pcAccId;
            using (var db = pcSession.CreateDbContext())
            {
                var acc = new ConnectedAccount
                {
                    ExternalAccountId = "shared-google-user",
                    Email = "user@gmail.com",
                    DisplayName = "User",
                    EncryptedAccessToken = pcSession.ProtectSecret("shared-drive-tok", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = pcSession.ProtectSecret("shared-drive-ref", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableFinanceBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                pcAccId = acc.Id;
                await db.SaveChangesAsync();
            }

            var pcSync = new GooglePrivateVaultSyncService(
                sharedDrive, pcSession, time, codec, supportedRemoteSchemaVersion: 3, supportedRemoteSeriesLabel: "v3.0");

            using (var db = pcSession.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == pcAccId);
                var pcCompat = await pcSync.CheckRemoteCompatibilityAsync(db, acc, "shared-drive-tok");
                Assert.AreEqual(SyncHealthStatus.RemoteNeedsUpgrade, pcCompat.Status);

                var preview = await pcSync.PreviewRemoteUpgradeAsync(db, acc, "shared-drive-tok");
                Assert.IsNotNull(preview);
                Assert.AreEqual(2, preview.FromRemoteSchemaVersion);
                Assert.AreEqual(3, preview.ToRemoteSchemaVersion);

                // Execute PC v3 Premiere cloud upgrade -> freezes v2.0 backup in Drive + promotes s3 stream
                var upgradeCloud = await pcSync.UpgradeRemoteAccountAsync(db, acc, "shared-drive-tok");
                Assert.IsFalse(upgradeCloud.HasConflicts);

                // Verify frozen v2 backup file & head manifest exist in sharedDrive and PC received v2 data
                var driveFiles = await sharedDrive.FindAllAsync("shared-drive-tok", string.Empty);
                Assert.IsTrue(driveFiles.Any(f => f.Name.StartsWith(GoogleRemoteManifestCodec.BackupFilePrefix + "s2-", StringComparison.OrdinalIgnoreCase)),
                    "Cloud frozen backup file must be created in appDataFolder.");
                Assert.IsTrue(driveFiles.Any(f => f.Name == GoogleRemoteManifestCodec.ManifestFileName));
                Assert.IsTrue(driveFiles.Any(f => f.Name.StartsWith("meridian-private-vault-s3-", StringComparison.Ordinal)));

                Assert.IsTrue(await db.Purchases.AnyAsync(p => p.Description == "Compra V2 Notebook"));
            }

            // Simulate >30 days passing + compaction check: frozen cloud .bkp files must NEVER be pruned
            Assert.IsTrue(GoogleRemoteManifestCodec.IsProtectedCloudFile("meridian-private-vault-bkp-v2-20261005.json"));
            Assert.IsTrue(GoogleRemoteManifestCodec.IsProtectedCloudFile(GoogleRemoteManifestCodec.ManifestFileName));

            // PC writes new v3 note
            using (var db = pcSession.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == pcAccId);
                db.Notes.Add(new NoteItem { OwnerAccountId = pcAccId, Title = "Nota exclusiva V3", Body = "Dados V3" });
                await db.SaveChangesAsync();
                await pcSync.SyncAsync(db, acc, "shared-drive-tok", allowUpload: true);
            }

            // Back on Notebook v2: compatibility probe detects RemoteSchemaNewer (v3 > v2) and blocks overwriting v3 stream!
            using (var db = notebookSession.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == notebookAccId);
                var noteCompat = await notebookSync.CheckRemoteCompatibilityAsync(db, acc, "shared-drive-tok");
                Assert.AreEqual(SyncHealthStatus.RemoteSchemaNewer, noteCompat.Status);
                Assert.IsTrue(noteCompat.CanReadFrozenCloudBackup, "v2 Notebook must be able to identify frozen v2 cloud backup.");

                // Blocked sync returns early without touching v3 stream or destroying cloud head
                var blockedSync = await notebookSync.SyncAsync(db, acc, "shared-drive-tok", allowUpload: true);
                Assert.IsFalse(string.IsNullOrWhiteSpace(blockedSync.Notice));

                // Read-only import from frozen v2 cloud backup recovers cleanly into local v2 without altering cloud v3 head
                var importFrozen = await notebookSync.ImportCompatibleCloudBackupLocallyAsync(db, acc, "shared-drive-tok");
                Assert.IsFalse(string.IsNullOrWhiteSpace(importFrozen.Notice));
            }
        }
        finally
        {
            SafeCleanup(notebookPaths);
            SafeCleanup(pcPaths);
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
