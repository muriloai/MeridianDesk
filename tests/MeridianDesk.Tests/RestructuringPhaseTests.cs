using System.Security.Cryptography;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.DataTransfer;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class RestructuringPhaseTests
{
    private static readonly Argon2Parameters FastKdf = new(32 * 1024, 1, 1);

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"md_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static async Task<(VaultSessionService Session, string RecoveryKey)> CreateOpenVaultAsync(
        string dir,
        string password = "Password#2026",
        string? currencyCode = null,
        TimeProvider? time = null)
    {
        var session = new VaultSessionService(time ?? TimeProvider.System, VaultPaths.CreateDefault(dir, dir));
        var created = await session.CreateVaultAsync(password, "main", FastKdf, "pt-BR", currencyCode, "+55");
        Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
        return (session, created.Value!);
    }

    [TestMethod]
    public async Task CloseVault_CleanClose_CheckpointsDeletesWal_AndIncrementsSessionGeneration()
    {
        var dir = CreateTempDir("wal_clean");
        try
        {
            var (session, _) = await CreateOpenVaultAsync(dir);
            var genAfterCreate = session.SessionGeneration;
            Assert.IsGreaterThan(0, genAfterCreate);

            using (var db = session.CreateDbContext())
            {
                db.Notes.Add(new NoteItem
                {
                    Title = "Durability Check",
                    Body = "Must survive clean close",
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }

            session.CloseVault();
            Assert.IsTrue(session.LastCloseVerifiedClean);
            Assert.AreEqual(genAfterCreate + 1, session.SessionGeneration);
            Assert.IsFalse(File.Exists(session.Paths.VaultFilePath + "-wal"));

            var unlocked = await session.UnlockWithPasswordAsync("Password#2026");
            Assert.IsTrue(unlocked.IsSuccess, unlocked.ErrorMessage);
            Assert.AreEqual(genAfterCreate + 2, session.SessionGeneration);

            using (var db = session.CreateDbContext())
            {
                Assert.AreEqual(1, await db.Notes.CountAsync(n => n.Title == "Durability Check"));
            }
            session.CloseVault();
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [TestMethod]
    public async Task CloseVault_WhenCheckpointBlockedByReader_PreservesWalSidecarAndData()
    {
        var dir = CreateTempDir("wal_blocked");
        try
        {
            var (session, _) = await CreateOpenVaultAsync(dir);
            var vaultPath = session.Paths.VaultFilePath;
            var header = MdVaultHeader.TryRead(vaultPath)!;
            var masterKey = VaultCrypto.TryUnprotectWithPassword(header.ToVaultMetadata(), "Password#2026")!;

            try
            {
                // Hold an active read transaction so TRUNCATE checkpoint reports busy=1.
                using var readerConn = SqlCipherConnectionFactory.OpenEncryptedConnection(vaultPath, masterKey, readOnly: true, useMdVaultVfs: true);
                using var readerTx = readerConn.BeginTransaction();
                using (var cmd = readerConn.CreateCommand())
                {
                    cmd.Transaction = readerTx;
                    cmd.CommandText = "SELECT count(*) FROM Notes;";
                    _ = cmd.ExecuteScalar();
                }

                // Write a new note while reader holds snapshot so it stays in the WAL.
                using (var db = session.CreateDbContext())
                {
                    db.Notes.Add(new NoteItem
                    {
                        Title = "In WAL Note",
                        Body = "Protected while reader active",
                        CreatedAtUtc = DateTimeOffset.UtcNow,
                        UpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                    await db.SaveChangesAsync();
                }

                Assert.IsTrue(File.Exists(vaultPath + "-wal"), "WAL file should exist while reader holds snapshot.");
                session.CloseVault();
                Assert.IsFalse(session.LastCloseVerifiedClean, "CloseVault must detect blocked WAL checkpoint.");
                Assert.IsTrue(File.Exists(vaultPath + "-wal"), "WAL sidecar MUST be preserved when checkpoint was blocked.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }

            // Reopen after reader releases and verify the WAL commit was NOT lost.
            var reopened = await session.UnlockWithPasswordAsync("Password#2026");
            Assert.IsTrue(reopened.IsSuccess, reopened.ErrorMessage);
            using (var db = session.CreateDbContext())
            {
                Assert.AreEqual(1, await db.Notes.CountAsync(n => n.Title == "In WAL Note"));
            }
            session.CloseVault();
            Assert.IsTrue(session.LastCloseVerifiedClean);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [TestMethod]
    public async Task RotatingProtectionBackup_KeepsNewestMaxCopies_PreservesManualBackups_AndSupportsPromotion()
    {
        var dir = CreateTempDir("rotate_bkp");
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
            var (session, _) = await CreateOpenVaultAsync(dir, time: clock);

            var manualRes = await session.CreateEncryptedBackupAsync();
            Assert.IsTrue(manualRes.IsSuccess, manualRes.ErrorMessage);
            var manualPath = manualRes.Value!;

            var createdRotating = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                clock.SetUtcNow(clock.GetUtcNow().AddSeconds(5));
                var rot = await session.CreateRotatingProtectionBackupAsync(maxCopies: 3);
                Assert.IsTrue(rot.IsSuccess, rot.ErrorMessage);
                createdRotating.Add(rot.Value!);
            }

            Assert.IsTrue(File.Exists(manualPath), "Manual backup must NEVER be pruned by protection rotation.");
            var remainingRotating = Directory.GetFiles(dir, "*.protect.mdvault.bkp");
            Assert.HasCount(3, remainingRotating, "Rotation must retain exactly maxCopies=3 newest copies.");
            Assert.IsFalse(File.Exists(createdRotating[0]), "Oldest protection copy should have been pruned.");

            // Promote oldest remaining protection backup to manual so it exits rotation permanently.
            var promoted = session.PromoteProtectionBackupToManual(createdRotating[1]);
            Assert.IsTrue(promoted.IsSuccess, promoted.ErrorMessage);
            Assert.IsTrue(File.Exists(promoted.Value!));
            Assert.IsFalse(promoted.Value!.EndsWith(".protect.mdvault.bkp", StringComparison.OrdinalIgnoreCase));

            for (var i = 0; i < 3; i++)
            {
                clock.SetUtcNow(clock.GetUtcNow().AddSeconds(5));
                var rot = await session.CreateRotatingProtectionBackupAsync(maxCopies: 3);
                Assert.IsTrue(rot.IsSuccess, rot.ErrorMessage);
            }

            Assert.IsTrue(File.Exists(promoted.Value!), "Promoted manual backup must survive subsequent rotations.");
            Assert.IsTrue(File.Exists(manualPath), "Original manual backup must survive subsequent rotations.");
            session.CloseVault();
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [TestMethod]
    public void CategoryAvailabilityPolicy_ResolvesLocalGoogleRevokedAndRecordExclusionMatrix()
    {
        var settingsAllowLocal = new VaultSettings { AllowLocalContext = true };
        var settingsNoLocal = new VaultSettings { AllowLocalContext = false };

        var localOwner = OwnerContext.Local;
        Assert.AreEqual(CategoryAccessMode.LocalOnly,
            CategoryAvailabilityPolicy.ResolveAccess(localOwner, null, settingsAllowLocal, AppDomainCategory.Notes));
        Assert.AreEqual(CategoryAccessMode.NotManaged,
            CategoryAvailabilityPolicy.ResolveAccess(localOwner, null, settingsNoLocal, AppDomainCategory.Notes));

        var acc = new ConnectedAccount
        {
            Id = Guid.NewGuid(),
            Email = "user@example.com",
            Status = AccountStatus.Active,
            GrantedScopes = "contacts calendar tasks drive.appdata",
            EnableContactsSync = true,
            EnableCalendarSync = false,
            EnableMeridianDataBackup = true,
            EnableNotesBackup = true,
            EnableFinanceBackup = false
        };
        var googleOwner = OwnerContext.ForAccount(acc.Id);

        Assert.AreEqual(CategoryAccessMode.SyncEnabled,
            CategoryAvailabilityPolicy.ResolveAccess(googleOwner, acc, settingsAllowLocal, AppDomainCategory.Contacts));
        Assert.AreEqual(CategoryAccessMode.NotManaged,
            CategoryAvailabilityPolicy.ResolveAccess(googleOwner, acc, settingsAllowLocal, AppDomainCategory.Calendar));
        Assert.AreEqual(CategoryAccessMode.SyncEnabled,
            CategoryAvailabilityPolicy.ResolveAccess(googleOwner, acc, settingsAllowLocal, AppDomainCategory.Notes));
        Assert.AreEqual(CategoryAccessMode.LocalOnly,
            CategoryAvailabilityPolicy.ResolveAccess(googleOwner, acc, settingsAllowLocal, AppDomainCategory.Finance));

        // Individual record exclusion overrides category sync.
        Assert.IsTrue(CategoryAvailabilityPolicy.ShouldSyncRecord(CategoryAccessMode.SyncEnabled, excludeFromGoogleSync: false));
        Assert.IsFalse(CategoryAvailabilityPolicy.ShouldSyncRecord(CategoryAccessMode.SyncEnabled, excludeFromGoogleSync: true));

        // Revoked account degrades cleanly to LocalOnly instead of blocking local viewing/editing.
        acc.Status = AccountStatus.Revoked;
        Assert.AreEqual(CategoryAccessMode.LocalOnly,
            CategoryAvailabilityPolicy.ResolveAccess(googleOwner, acc, settingsAllowLocal, AppDomainCategory.Notes));
    }

    [TestMethod]
    public async Task PrivateVaultSync_ExcludeFromGoogleSync_NeverUploadsOrDeletesLocalNote_AndTriggersProtectionBackupBeforeRemoteDelete()
    {
        var dirA = CreateTempDir("pv_excl_a");
        var dirB = CreateTempDir("pv_excl_b");
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            var drive = new InMemoryPrivateVaultDrive();
            var (sessionA, _) = await CreateOpenVaultAsync(dirA, time: clock);
            var (sessionB, _) = await CreateOpenVaultAsync(dirB, time: clock);

            var accountId = Guid.NewGuid();
            var syncedNoteId = Guid.NewGuid();
            var localOnlyNoteId = Guid.NewGuid();

            ConnectedAccount SeedAccount(MeridianDeskDbContext db)
            {
                var acc = new ConnectedAccount
                {
                    Id = accountId,
                    ExternalAccountId = "sub-excl-1",
                    Email = "user@example.com",
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                return acc;
            }

            using (var dbA = sessionA.CreateDbContext())
            {
                SeedAccount(dbA);
                dbA.Notes.Add(new NoteItem
                {
                    Id = syncedNoteId,
                    OwnerAccountId = accountId,
                    Title = "Synced Note",
                    Body = "Goes to Drive",
                    ExcludeFromGoogleSync = false,
                    CreatedAtUtc = clock.GetUtcNow(),
                    UpdatedAtUtc = clock.GetUtcNow()
                });
                dbA.Notes.Add(new NoteItem
                {
                    Id = localOnlyNoteId,
                    OwnerAccountId = accountId,
                    Title = "Secret Local Only",
                    Body = "Never leaves vault A",
                    ExcludeFromGoogleSync = true,
                    CreatedAtUtc = clock.GetUtcNow(),
                    UpdatedAtUtc = clock.GetUtcNow()
                });
                await dbA.SaveChangesAsync();
            }

            var serviceA = new GooglePrivateVaultSyncService(drive, sessionA, clock);
            using (var dbA = sessionA.CreateDbContext())
            {
                var accA = await dbA.ConnectedAccounts.FirstAsync();
                var resA = await serviceA.SyncAsync(dbA, accA, "tok", allowUpload: true);
                Assert.IsFalse(resA.HasConflicts);
            }

            // Vault B pulls from Drive: must receive Synced Note, must NOT receive Secret Local Only.
            using (var dbB = sessionB.CreateDbContext())
            {
                SeedAccount(dbB);
                await dbB.SaveChangesAsync();
            }
            var serviceB = new GooglePrivateVaultSyncService(drive, sessionB, clock);
            using (var dbB = sessionB.CreateDbContext())
            {
                var accB = await dbB.ConnectedAccounts.FirstAsync();
                await serviceB.SyncAsync(dbB, accB, "tok", allowUpload: false);
                Assert.AreEqual(1, await dbB.Notes.CountAsync(n => n.Id == syncedNoteId));
                Assert.AreEqual(0, await dbB.Notes.CountAsync(n => n.Id == localOnlyNoteId));

                // Vault B deletes Synced Note and publishes.
                var toRemove = await dbB.Notes.FirstAsync(n => n.Id == syncedNoteId);
                dbB.Notes.Remove(toRemove);
                await dbB.SaveChangesAsync();
                clock.SetUtcNow(clock.GetUtcNow().AddMinutes(1));
                await serviceB.SyncAsync(dbB, accB, "tok", allowUpload: true);
            }

            // Vault A pulls deletion: Synced Note deleted, rotating protection backup created, Secret Local Only untouched!
            using (var dbA = sessionA.CreateDbContext())
            {
                var accA = await dbA.ConnectedAccounts.FirstAsync();
                var resA2 = await serviceA.SyncAsync(dbA, accA, "tok", allowUpload: false);
                Assert.IsFalse(resA2.HasConflicts);
                Assert.AreEqual(0, await dbA.Notes.CountAsync(n => n.Id == syncedNoteId));
                Assert.AreEqual(1, await dbA.Notes.CountAsync(n => n.Id == localOnlyNoteId));
            }

            var protectFiles = Directory.GetFiles(dirA, "*.protect.mdvault.bkp");
            Assert.HasCount(1, protectFiles, "Rotating protection backup must be created before applying remote deletions.");

            sessionA.CloseVault();
            sessionB.CloseVault();
        }
        finally
        {
            SafeDeleteDir(dirA);
            SafeDeleteDir(dirB);
        }
    }

    [TestMethod]
    public async Task PrivateVault_PromoteManualBackupAndFullDriveDeletion_EnforceGenerationGuardAndPhraseConfirmation()
    {
        var dirA = CreateTempDir("pv_gen_a");
        var dirB = CreateTempDir("pv_gen_b");
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            var drive = new InMemoryPrivateVaultDrive();
            var (sessionA, _) = await CreateOpenVaultAsync(dirA, time: clock);
            var (sessionB, _) = await CreateOpenVaultAsync(dirB, time: clock);

            var accId = Guid.NewGuid();
            void Seed(MeridianDeskDbContext db)
            {
                db.ConnectedAccounts.Add(new ConnectedAccount
                {
                    Id = accId,
                    ExternalAccountId = "sub-gen-1",
                    Email = "owner@example.com",
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableNotesBackup = true
                });
            }

            var note1Id = Guid.NewGuid();
            var note2Id = Guid.NewGuid();
            using (var dbA = sessionA.CreateDbContext())
            {
                Seed(dbA);
                dbA.Notes.Add(new NoteItem { Id = note1Id, OwnerAccountId = accId, Title = "V1 Note", Body = "Body 1", CreatedAtUtc = clock.GetUtcNow(), UpdatedAtUtc = clock.GetUtcNow() });
                await dbA.SaveChangesAsync();
            }

            var svcA = new GooglePrivateVaultSyncService(drive, sessionA, clock);
            var svcB = new GooglePrivateVaultSyncService(drive, sessionB, clock);

            string backupV1Id;
            using (var dbA = sessionA.CreateDbContext())
            {
                var acc = await dbA.ConnectedAccounts.FirstAsync();
                await svcA.SyncAsync(dbA, acc, "tok", allowUpload: true);
                var bkp = await svcA.CreateManualCloudBackupAsync(dbA, acc, "tok");
                backupV1Id = bkp.BackupId;

                clock.SetUtcNow(clock.GetUtcNow().AddMinutes(1));
                dbA.Notes.Add(new NoteItem { Id = note2Id, OwnerAccountId = accId, Title = "V2 Note", Body = "Body 2", CreatedAtUtc = clock.GetUtcNow(), UpdatedAtUtc = clock.GetUtcNow() });
                await dbA.SaveChangesAsync();
                await svcA.SyncAsync(dbA, acc, "tok", allowUpload: true);
            }

            // Client B syncs V2 and records generation G1.
            using (var dbB = sessionB.CreateDbContext())
            {
                Seed(dbB);
                await dbB.SaveChangesAsync();
                var accB = await dbB.ConnectedAccounts.FirstAsync();
                var syncB = await svcB.SyncAsync(dbB, accB, "tok", allowUpload: false);
                Assert.IsFalse(syncB.HasConflicts);
                Assert.AreEqual(2, await dbB.Notes.CountAsync());
            }

            // Client A promotes backup V1 as the new active head (generation G2).
            using (var dbA = sessionA.CreateDbContext())
            {
                var accA = await dbA.ConnectedAccounts.FirstAsync();
                clock.SetUtcNow(clock.GetUtcNow().AddMinutes(1));
                var promoted = await svcA.PromoteManualCloudBackupToActiveAsync(dbA, accA, "tok", backupV1Id);
                Assert.IsTrue(promoted.Promoted);
                Assert.IsFalse(string.IsNullOrWhiteSpace(promoted.PreservedPreviousBackupId), "Previous active head must be preserved as a recoverable manual backup.");

                var backups = await svcA.ListManualCloudBackupsAsync(accA, "tok");
                Assert.HasCount(2, backups, "Both original V1 backup and preserved V2 backup must be listed.");
            }

            // Client B must detect active-segment-replaced on both InspectRemoteAsync and SyncAsync!
            using (var dbB = sessionB.CreateDbContext())
            {
                var accB = await dbB.ConnectedAccounts.FirstAsync();
                var inspectB = await svcB.InspectRemoteAsync(dbB, accB, "tok");
                Assert.IsTrue(inspectB.HasConflicts);
                Assert.IsTrue(inspectB.ConflictKeys.Contains("active-segment-replaced"));

                var syncB = await svcB.SyncAsync(dbB, accB, "tok", allowUpload: true);
                Assert.IsTrue(syncB.HasConflicts);
                Assert.IsTrue(syncB.Conflicts.Contains("active-segment-replaced"));
            }

            // Full Drive deletion: preview, reject wrong phrase, accept exact phrase, verify empty + local state cleared.
            using (var dbA = sessionA.CreateDbContext())
            {
                var accA = await dbA.ConnectedAccounts.FirstAsync();
                var preview = await svcA.PreviewFullDriveDeletionAsync(accA, "tok");
                Assert.IsGreaterThan(0, preview.TotalFiles);
                Assert.AreEqual("APAGAR BACKUPS DE owner@example.com", preview.RequiredConfirmationPhrase);

                var rejected = await svcA.DeleteAllMeridianDriveDataAsync(dbA, accA, "tok", "WRONG PHRASE");
                Assert.IsFalse(rejected.Deleted);
                Assert.IsGreaterThan(0, drive.FileCount, "Wrong confirmation phrase must delete zero files.");

                var deleted = await svcA.DeleteAllMeridianDriveDataAsync(dbA, accA, "tok", preview.RequiredConfirmationPhrase);
                Assert.IsTrue(deleted.Deleted, deleted.Message);
                Assert.AreEqual(0, drive.FileCount, "All Meridian files must be removed from Drive.");

                var stateAfter = await dbA.PrivateVaultSyncStates.AsNoTracking().FirstAsync(s => s.ConnectedAccountId == accId);
                Assert.IsNull(stateAfter.RemoteFileId);
                Assert.IsNull(stateAfter.LastAcceptedSegmentGenerationId);
                Assert.IsNull(stateAfter.EncryptedAccountKey);
            }

            sessionA.CloseVault();
            sessionB.CloseVault();
        }
        finally
        {
            SafeDeleteDir(dirA);
            SafeDeleteDir(dirB);
        }
    }

    [TestMethod]
    public async Task BatchTransfer_All7Domains_All3Formats_21Combinations_RoundTripWithFormulaAndLeadingZeroSafety()
    {
        var srcDir = CreateTempDir("batch_src");
        var exportRoot = CreateTempDir("batch_exp");
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 15, 0, 0, TimeSpan.Zero));
            var (srcSession, _) = await CreateOpenVaultAsync(srcDir, time: clock);

            // Seed all 7 domains in source vault with tricky values: formulas, leading zeros, phone '+', multi-line text.
            using (var db = srcSession.CreateDbContext())
            {
                var person = new Person
                {
                    FullName = "Alice =SUM(A1:A2)",
                    Nickname = "000123456789012345",
                    BirthdayYear = 1992,
                    BirthdayMonth = 7,
                    BirthdayDay = 14,
                    Notes = "Line 1\nLine 2; with, comma",
                    CreatedAtUtc = clock.GetUtcNow(),
                    UpdatedAtUtc = clock.GetUtcNow()
                };
                person.Phones.Add(new PersonPhone { Id = Guid.NewGuid(), PersonId = person.Id, Label = "Mobile", RawNumber = "+5511988887777", NormalizedE164 = "+5511988887777", IsWhatsApp = true });
                person.Emails.Add(new PersonEmail { Id = Guid.NewGuid(), PersonId = person.Id, Label = "Work", Email = "alice@example.com", NormalizedEmail = "alice@example.com" });
                db.People.Add(person);

                var cal = new CalendarSource { Name = "Personal Cal", ExternalCalendarId = "cal-1" };
                db.CalendarSources.Add(cal);
                db.ScheduleEvents.Add(new ScheduleEvent
                {
                    CalendarSourceId = cal.Id,
                    Title = "Architecture Review",
                    Description = "=1+1 agenda",
                    Location = "Room 007",
                    StartAtUtc = new DateTimeOffset(2026, 6, 2, 13, 0, 0, TimeSpan.Zero),
                    EndAtUtc = new DateTimeOffset(2026, 6, 2, 14, 0, 0, TimeSpan.Zero),
                    TimeZoneId = "UTC",
                    UpdatedAtUtc = clock.GetUtcNow()
                });

                db.TodoTasks.Add(new TodoTask
                {
                    ListName = "Sprint",
                    Title = "Verify CSV neutralization",
                    Notes = "000999888777666555",
                    DueDate = new DateOnly(2026, 6, 5),
                    IsStarred = true,
                    Recurrence = TaskRecurrenceKind.Weekly,
                    SubtasksJson = TodoTaskHelper.SerializeSubtasks([new TodoTaskSubtask("Step 1", true), new TodoTaskSubtask("Step 2", false)]),
                    UpdatedAtUtc = clock.GetUtcNow()
                });

                var grp = new NoteGroup { Name = "Docs", SortOrder = 1 };
                db.NoteGroups.Add(grp);
                db.Notes.Add(new NoteItem
                {
                    GroupId = grp.Id,
                    Title = "Formula Test",
                    Body = "=HYPERLINK(\"http://evil\")\n000123456789012345",
                    ExcludeFromGoogleSync = true,
                    CreatedAtUtc = clock.GetUtcNow(),
                    UpdatedAtUtc = clock.GetUtcNow()
                });

                var payAcc = new PaymentAccount { Name = "Main Card", Kind = PaymentAccountKind.CreditCard, DueDayOfMonth = 15 };
                db.PaymentAccounts.Add(payAcc);
                var purchase = new Purchase
                {
                    PaymentAccountId = payAcc.Id,
                    Description = "Keyboard 001",
                    VendorName = "KeyShop",
                    TotalAmountCents = 45000,
                    PurchaseDate = new DateOnly(2026, 6, 1),
                    Modality = PurchaseModality.CashOrSingle,
                    InstallmentCount = 1,
                    CreatedAtUtc = clock.GetUtcNow()
                };
                db.Purchases.Add(purchase);
                db.FinancialObligations.Add(new FinancialObligation
                {
                    PurchaseId = purchase.Id,
                    PaymentAccountId = payAcc.Id,
                    StableKey = $"{purchase.Id:N}-1",
                    Description = "Keyboard 001",
                    DueDate = new DateOnly(2026, 6, 15),
                    InvoiceReferenceMonth = new DateOnly(2026, 6, 1),
                    AmountCents = 45000,
                    UpdatedAtUtc = clock.GetUtcNow()
                });
                db.BalanceSnapshots.Add(new BalanceSnapshot { AsOfDate = new DateOnly(2026, 6, 1), AmountCents = 250000, Note = "Opening", CreatedAtUtc = clock.GetUtcNow() });
                db.ExpectedIncomes.Add(new ExpectedIncome { Description = "Consulting", ExpectedDate = new DateOnly(2026, 6, 10), AmountCents = 150000 });

                var sub = new SubscriptionItem
                {
                    ServiceName = "CodeHost Pro",
                    PaidBy = "Eu",
                    IsPaidBySelf = true,
                    InformativeAmountCents = 4990,
                    NextRenewalDate = new DateOnly(2026, 7, 1),
                    PeriodUnit = RecurrenceUnit.Months,
                    PeriodInterval = 1,
                    LeadDays = 7,
                    UpdatedAtUtc = clock.GetUtcNow()
                };
                sub.History.Add(new SubscriptionNote { Id = Guid.NewGuid(), SubscriptionItemId = sub.Id, EntryDate = new DateOnly(2026, 6, 1), Content = "Initial plan", CreatedAtUtc = clock.GetUtcNow() });
                db.Subscriptions.Add(sub);

                db.FocusTimeSegments.Add(new FocusTimeSegment
                {
                    TaskTitle = "Deep Refactor",
                    StartedAtUtc = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero),
                    EndedAtUtc = new DateTimeOffset(2026, 6, 1, 9, 50, 0, TimeSpan.Zero),
                    ElapsedTicks = TimeSpan.FromMinutes(50).Ticks,
                    UpdatedAtUtc = clock.GetUtcNow()
                });

                await db.SaveChangesAsync();
            }

            var transfer = new BatchDataTransferService(clock);
            var domains = Enum.GetValues<AppDomainCategory>();
            var formats = Enum.GetValues<DataExportFormat>();

            foreach (var domain in domains)
            {
                foreach (var format in formats)
                {
                    var outDir = Path.Combine(exportRoot, $"{domain}_{format}");
                    BatchExportResult exported;
                    using (var srcDb = srcSession.CreateDbContext())
                    {
                        exported = await transfer.ExportByOwnerAsync(srcDb, domain, format, outDir);
                    }

                    Assert.HasCount(1, exported.OwnerFiles, $"Expected 1 owner export for {domain}/{format}.");
                    var files = exported.OwnerFiles[0].FilePaths;
                    Assert.IsGreaterThanOrEqualTo(1, files.Count);

                    // Verify CSV formula neutralization on Notes/Contacts.
                    if (format == DataExportFormat.Csv && domain == AppDomainCategory.Notes)
                    {
                        var csvText = await File.ReadAllTextAsync(files[0]);
                        Assert.Contains("'=HYPERLINK", csvText, "Formula cell in CSV must be neutralized with leading apostrophe.");
                    }

                    // Re-import into a brand-new clean vault and assert round-trip fidelity + zero outbox items.
                    var dstDir = CreateTempDir($"batch_dst_{domain}_{format}");
                    try
                    {
                        var (dstSession, _) = await CreateOpenVaultAsync(dstDir, time: clock);
                        using (var dstDb = dstSession.CreateDbContext())
                        {
                            var preview = await transfer.PreviewImportAsync(dstDb, domain, format, files, targetOwnerAccountId: null);
                            Assert.IsTrue(preview.CanApply, $"Preview errors for {domain}/{format}: {string.Join("; ", preview.Errors.Select(e => e.Message))}");
                            Assert.IsGreaterThan(0, preview.NewCount);

                            var applied = await transfer.ApplyImportAsync(dstDb, domain, format, files, targetOwnerAccountId: null);
                            Assert.IsTrue(applied.Applied);
                            Assert.IsGreaterThan(0, applied.InsertedCount);
                            Assert.AreEqual(0, await dstDb.SyncOutboxItems.CountAsync(), "Import must never enqueue automatic remote sync.");

                            if (domain == AppDomainCategory.Contacts)
                            {
                                var p = await dstDb.People.Include(x => x.Phones).SingleAsync();
                                Assert.AreEqual("Alice =SUM(A1:A2)", p.FullName);
                                Assert.AreEqual("000123456789012345", p.Nickname);
                                Assert.AreEqual("+5511988887777", p.Phones.Single().RawNumber);
                            }
                            else if (domain == AppDomainCategory.Notes)
                            {
                                var n = await dstDb.Notes.SingleAsync();
                                Assert.AreEqual("=HYPERLINK(\"http://evil\")\n000123456789012345", n.Body);
                                Assert.IsTrue(n.ExcludeFromGoogleSync);
                            }
                            else if (domain == AppDomainCategory.Finance)
                            {
                                Assert.AreEqual(1, await dstDb.Purchases.CountAsync(p => p.Description == "Keyboard 001"));
                                Assert.AreEqual(1, await dstDb.PaymentAccounts.CountAsync(a => a.Name == "Main Card"));
                            }
                            else if (domain == AppDomainCategory.Subscriptions)
                            {
                                var s = await dstDb.Subscriptions.Include(x => x.History).SingleAsync();
                                Assert.AreEqual("CodeHost Pro", s.ServiceName);
                                Assert.HasCount(1, s.History);
                            }
                        }
                        dstSession.CloseVault();
                    }
                    finally
                    {
                        SafeDeleteDir(dstDir);
                    }
                }
            }

            srcSession.CloseVault();
        }
        finally
        {
            SafeDeleteDir(srcDir);
            SafeDeleteDir(exportRoot);
        }
    }

    [TestMethod]
    public async Task BatchTransfer_OwnerSeparation_ManualColumnMapping_ValidationErrors_AndReadOnlyVaultExport()
    {
        var dir = CreateTempDir("batch_ro");
        var outDir = CreateTempDir("batch_ro_out");
        try
        {
            var (session, recoveryKey) = await CreateOpenVaultAsync(dir, password: "VaultPass#1");
            var googleAccId = Guid.NewGuid();
            using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(new ConnectedAccount { Id = googleAccId, ExternalAccountId = "sub-1", Email = "work@example.com" });
                db.Notes.Add(new NoteItem { OwnerAccountId = null, Title = "Local Note", Body = "Local body", CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow });
                db.Notes.Add(new NoteItem { OwnerAccountId = googleAccId, Title = "Work Note", Body = "Work body", CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();

                var transfer = new BatchDataTransferService();
                var exported = await transfer.ExportByOwnerAsync(db, AppDomainCategory.Notes, DataExportFormat.Xlsx, outDir);
                Assert.HasCount(2, exported.OwnerFiles, "Local and Google owners MUST produce separate files.");
                Assert.IsTrue(exported.OwnerFiles.Any(f => f.OwnerAccountId == null));
                Assert.IsTrue(exported.OwnerFiles.Any(f => f.OwnerAccountId == googleAccId));

                // Manual column mapping + validation error test with arbitrary headers.
                var customCsv = Path.Combine(outDir, "custom_notes.csv");
                await File.WriteAllTextAsync(customCsv, "CabecalhoTitulo,TextoNota,ColunaIgnorada\r\nNota Mapeada,Corpo ok,xyz\r\n,Sem titulo,abc\r\n");
                var mapping = new Dictionary<string, string?>
                {
                    ["CabecalhoTitulo"] = "Title",
                    ["TextoNota"] = "Body",
                    ["ColunaIgnorada"] = null
                };
                var badPreview = await transfer.PreviewImportAsync(db, AppDomainCategory.Notes, DataExportFormat.Csv, [customCsv], null, mapping);
                Assert.IsFalse(badPreview.CanApply);
                Assert.HasCount(1, badPreview.Errors);
                Assert.AreEqual(3, badPreview.Errors[0].RowNumber);
                Assert.AreEqual("Title", badPreview.Errors[0].ColumnName);

                var validCsv = Path.Combine(outDir, "valid_notes.csv");
                await File.WriteAllTextAsync(validCsv, "CabecalhoTitulo,TextoNota,ColunaIgnorada\r\nNota Mapeada,Corpo ok,xyz\r\n");
                var applyOk = await transfer.ApplyImportAsync(db, AppDomainCategory.Notes, DataExportFormat.Csv, [validCsv], googleAccId, mapping);
                Assert.IsTrue(applyOk.Applied);
                Assert.AreEqual(1, await db.Notes.CountAsync(n => n.OwnerAccountId == googleAccId && n.Title == "Nota Mapeada"));

                // Official template generation in PT-BR
                var tplPath = await transfer.GenerateOfficialTemplateAsync(AppDomainCategory.Contacts, DataExportFormat.Xlsx, outDir, includeSampleRow: true, portugueseHeaders: true);
                Assert.IsTrue(File.Exists(tplPath));
            }

            var vaultPath = session.Paths.VaultFilePath;
            session.CloseVault();

            // Read-only vault export with password AND with recovery key must leave source vault byte-for-byte untouched!
            var hashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(vaultPath)));
            var roService = new BatchDataTransferService();

            var roPass = await roService.ExportFromVaultFileReadOnlyAsync(vaultPath, "VaultPass#1", isRecoveryKey: false, AppDomainCategory.Notes, DataExportFormat.Json, Path.Combine(outDir, "ro_pass"));
            Assert.IsTrue(roPass.IsSuccess, roPass.ErrorMessage);
            Assert.AreEqual(3, roPass.Value!.TotalRecordsExported);

            var roKey = await roService.ExportFromVaultFileReadOnlyAsync(vaultPath, recoveryKey, isRecoveryKey: true, AppDomainCategory.Notes, DataExportFormat.Csv, Path.Combine(outDir, "ro_key"));
            Assert.IsTrue(roKey.IsSuccess, roKey.ErrorMessage);
            Assert.AreEqual(3, roKey.Value!.TotalRecordsExported);

            var hashAfter = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(vaultPath)));
            Assert.AreEqual(hashBefore, hashAfter, "Read-only vault export must NEVER modify the source vault file.");
        }
        finally
        {
            SafeDeleteDir(dir);
            SafeDeleteDir(outDir);
        }
    }

    [TestMethod]
    public async Task IntraVaultCopyMove_CopiesIndependentlyAndMovesSafelyBetweenOwners()
    {
        var dir = CreateTempDir("copymove");
        try
        {
            var (session, _) = await CreateOpenVaultAsync(dir);
            var accA = Guid.NewGuid();
            var accB = Guid.NewGuid();

            using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(new ConnectedAccount { Id = accA, ExternalAccountId = "sub-a", Email = "a@example.com" });
                db.ConnectedAccounts.Add(new ConnectedAccount { Id = accB, ExternalAccountId = "sub-b", Email = "b@example.com" });

                var note = new NoteItem { OwnerAccountId = null, Title = "Shared Idea", Body = "Details", CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow };
                db.Notes.Add(note);

                var payAcc = new PaymentAccount { OwnerAccountId = accA, Name = "Card A" };
                db.PaymentAccounts.Add(payAcc);
                var purchase = new Purchase { OwnerAccountId = accA, PaymentAccountId = payAcc.Id, Description = "Laptop", TotalAmountCents = 500000, PurchaseDate = new DateOnly(2026, 6, 1), CreatedAtUtc = DateTimeOffset.UtcNow };
                db.Purchases.Add(purchase);
                db.FinancialObligations.Add(new FinancialObligation { OwnerAccountId = accA, PurchaseId = purchase.Id, PaymentAccountId = payAcc.Id, StableKey = "k1", Description = "Laptop 1/1", DueDate = new DateOnly(2026, 7, 1), InvoiceReferenceMonth = new DateOnly(2026, 7, 1), AmountCents = 500000, UpdatedAtUtc = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();

                var svc = new IntraVaultRecordCopyMoveService();

                // Copy Note: Local -> Google A (source preserved, independent copy created).
                var copyRes = await svc.TransferAsync(db, AppDomainCategory.Notes, note.Id, accA, RecordTransferMode.Copy);
                Assert.IsTrue(copyRes.Succeeded);
                Assert.AreNotEqual(note.Id, copyRes.DestinationRecordId);
                Assert.AreEqual(1, await db.Notes.CountAsync(n => n.OwnerAccountId == null && n.Id == note.Id));
                Assert.AreEqual(1, await db.Notes.CountAsync(n => n.OwnerAccountId == accA && n.Id == copyRes.DestinationRecordId));

                // Move Purchase + Obligation: Google A -> Google B (destination verified before removing source).
                var moveRes = await svc.TransferAsync(db, AppDomainCategory.Finance, purchase.Id, accB, RecordTransferMode.Move);
                Assert.IsTrue(moveRes.Succeeded);
                Assert.AreEqual(0, await db.Purchases.CountAsync(p => p.OwnerAccountId == accA && p.Id == purchase.Id));
                Assert.AreEqual(1, await db.Purchases.CountAsync(p => p.OwnerAccountId == accB && p.Id == moveRes.DestinationRecordId));
                Assert.AreEqual(1, await db.FinancialObligations.CountAsync(o => o.OwnerAccountId == accB && o.PurchaseId == moveRes.DestinationRecordId));
            }

            session.CloseVault();
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task EncryptedCurrency_StoredOnlyInEncryptedVaultSettings_NotPublicHeader_AndRestoredOnBothUnlockPaths()
    {
        var dir = CreateTempDir("enc_currency");
        var previousCurrency = DomainPrimitives.ActiveCurrencyCode;
        try
        {
            var (session, recoveryKey) = await CreateOpenVaultAsync(dir, password: "Pass#Currency1", currencyCode: "BRL");
            var vaultPath = session.Paths.VaultFilePath;

            // Public cleartext header must NOT expose the user's real currency preference.
            var publicHeader = MdVaultHeader.TryRead(vaultPath)!;
            Assert.AreEqual(DomainPrimitives.DefaultCurrencyCode, publicHeader.CurrencyCode);
            Assert.AreEqual("BRL", DomainPrimitives.ActiveCurrencyCode);
            using (var db = session.CreateDbContext())
            {
                Assert.AreEqual("BRL", (await db.Settings.AsNoTracking().SingleAsync()).CurrencyCode);
            }
            session.CloseVault();

            // Simulate another session changing active currency, then unlock with password -> must restore BRL from encrypted DB.
            DomainPrimitives.SetActiveCurrency("EUR");
            var unlockPass = await session.UnlockWithPasswordAsync("Pass#Currency1");
            Assert.IsTrue(unlockPass.IsSuccess, unlockPass.ErrorMessage);
            Assert.AreEqual("BRL", DomainPrimitives.ActiveCurrencyCode);

            // Update currency to GBP -> stored in encrypted VaultSettings, still not leaked to public header.
            session.UpdateHeaderPublicPreferences(currencyCode: "GBP");
            Assert.AreEqual("GBP", DomainPrimitives.ActiveCurrencyCode);
            Assert.AreEqual(DomainPrimitives.DefaultCurrencyCode, MdVaultHeader.TryRead(vaultPath)!.CurrencyCode);
            using (var db = session.CreateDbContext())
            {
                Assert.AreEqual("GBP", (await db.Settings.AsNoTracking().SingleAsync()).CurrencyCode);
            }
            session.CloseVault();

            // Unlock with recovery key -> must restore GBP from encrypted DB.
            DomainPrimitives.SetActiveCurrency("USD");
            var unlockKey = await session.UnlockWithRecoveryKeyAsync(recoveryKey, "Pass#Currency2", FastKdf);
            Assert.IsTrue(unlockKey.IsSuccess, unlockKey.ErrorMessage);
            Assert.AreEqual("GBP", DomainPrimitives.ActiveCurrencyCode);
            session.CloseVault();
        }
        finally
        {
            DomainPrimitives.SetActiveCurrency(previousCurrency);
            SafeDeleteDir(dir);
        }
    }

    private sealed class InMemoryPrivateVaultDrive : IGooglePrivateVaultDrivePort
    {
        private readonly Dictionary<string, (GoogleAppDataFile Meta, byte[] Bytes)> _files = new(StringComparer.Ordinal);
        private int _seq;

        public int FileCount => _files.Count;

        public Task<GoogleAppDataFile?> FindAsync(string accessToken, string fileName, CancellationToken cancellationToken = default)
        {
            var match = _files.Values.FirstOrDefault(v => string.Equals(v.Meta.Name, fileName, StringComparison.Ordinal));
            return Task.FromResult<GoogleAppDataFile?>(match.Meta);
        }

        public Task<IReadOnlyList<GoogleAppDataFile>> FindAllAsync(string accessToken, string fileNamePrefix, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<GoogleAppDataFile> matches = _files.Values
                .Where(v => v.Meta.Name.StartsWith(fileNamePrefix, StringComparison.Ordinal))
                .Select(v => v.Meta)
                .ToList();
            return Task.FromResult(matches);
        }

        public Task<byte[]> DownloadAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            if (!_files.TryGetValue(fileId, out var entry))
                throw new FileNotFoundException(fileId);
            return Task.FromResult((byte[])entry.Bytes.Clone());
        }

        public Task<GoogleAppDataFile> UploadAsync(string accessToken, string fileName, string? existingFileId, byte[] content, CancellationToken cancellationToken = default)
        {
            var id = !string.IsNullOrWhiteSpace(existingFileId) ? existingFileId : $"f-{++_seq}";
            var meta = new GoogleAppDataFile(id, fileName, $"rev-{_seq}", DateTimeOffset.UtcNow);
            _files[id] = (meta, (byte[])content.Clone());
            return Task.FromResult(meta);
        }

        public Task DeleteAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            _files.Remove(fileId);
            return Task.CompletedTask;
        }
    }
}
