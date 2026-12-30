using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Deployment;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class VaultEvolutionAndPortabilityTests
{
    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"md_evol_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [TestMethod]
    public async Task DataWriteTimestampTracksDomainDataOnlyAfterTransactionCommit()
    {
        var root = CreateTempRoot("data_stamp");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaTimestamp123", "timing", Argon2Parameters.FastForTests)).IsSuccess);
            var vaultPath = session.Paths.VaultFilePath;
            var initialHeader = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(initialHeader);

            time.SetUtcNow(time.GetUtcNow().AddHours(1));
            using (var db = session.CreateDbContext())
            {
                var settings = await db.Settings.SingleAsync();
                settings.DailySummaryTime = new TimeOnly(9, 15);
                await db.SaveChangesAsync();
                db.ConnectedAccounts.Add(new ConnectedAccount
                {
                    ExternalAccountId = "timestamp-account",
                    Email = "timestamp@example.test",
                    DisplayName = "Timestamp account",
                    PeopleSyncToken = "cursor-1"
                });
                await db.SaveChangesAsync();
            }

            var afterOperationalChanges = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterOperationalChanges);
            Assert.AreEqual(initialHeader.SequenceNumber, afterOperationalChanges.SequenceNumber);
            Assert.AreEqual(initialHeader.LastDataWriteAtUtc, afterOperationalChanges.LastDataWriteAtUtc);

            time.SetUtcNow(time.GetUtcNow().AddHours(1));
            using (var db = session.CreateDbContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                db.People.Add(new Person
                {
                    FullName = "Pessoa revertida",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
                var beforeRollback = MdVaultHeader.TryRead(vaultPath);
                Assert.IsNotNull(beforeRollback);
                Assert.AreEqual(initialHeader.SequenceNumber, beforeRollback.SequenceNumber);
                await transaction.RollbackAsync();
            }

            var afterRollback = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterRollback);
            Assert.AreEqual(initialHeader.SequenceNumber, afterRollback.SequenceNumber);
            Assert.AreEqual(initialHeader.LastDataWriteAtUtc, afterRollback.LastDataWriteAtUtc);

            time.SetUtcNow(time.GetUtcNow().AddHours(1));
            using (var db = session.CreateDbContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                db.People.Add(new Person
                {
                    FullName = "Pessoa confirmada",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
                db.People.Add(new Person
                {
                    FullName = "Outra pessoa confirmada",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();

                var beforeCommit = MdVaultHeader.TryRead(vaultPath);
                Assert.IsNotNull(beforeCommit);
                Assert.AreEqual(initialHeader.SequenceNumber, beforeCommit.SequenceNumber);
                await transaction.CommitAsync();
            }

            var afterCommit = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterCommit);
            Assert.AreEqual(initialHeader.SequenceNumber + 1, afterCommit.SequenceNumber);
            Assert.AreEqual(time.GetUtcNow(), afterCommit.LastDataWriteAtUtc);

            time.SetUtcNow(time.GetUtcNow().AddHours(-1));
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    FullName = "Pessoa após recuo do relógio",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }
            var afterClockRollback = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterClockRollback);
            Assert.AreEqual(afterCommit.SequenceNumber, afterClockRollback.SequenceNumber);
            Assert.AreEqual(afterCommit.LastDataWriteAtUtc, afterClockRollback.LastDataWriteAtUtc);

            var visibleHistory = await session.GetSchemaHistoryAsync();
            Assert.IsFalse(visibleHistory.Any(entry => entry.StepKey == MeridianDeskDbContext.DataWriteMarkerStepKey));
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task DataWriteMarkerReconcilesHeaderAfterHeaderWriteFailure()
    {
        var root = CreateTempRoot("data_stamp_reconcile");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            string vaultPath;
            MdVaultHeaderData originalHeader;
            DateTimeOffset committedMarkerAtUtc;
            string recoveryKey;
            using (var session = new VaultSessionService(
                time,
                paths,
                headerTimestampWriter: (_, _) => throw new IOException("simulated header write failure")))
            {
                var created = await session.CreateVaultAsync("SenhaReconcile123", "reconcile", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
                recoveryKey = created.Value!;
                vaultPath = session.Paths.VaultFilePath;
                originalHeader = MdVaultHeader.TryRead(vaultPath)!;
                time.SetUtcNow(time.GetUtcNow().AddHours(2));
                time.SetUtcNow(time.GetUtcNow().AddTicks(1));
                using (var db = session.CreateDbContext())
                {
                    db.People.Add(new Person
                    {
                        FullName = "Pessoa após falha de cabeçalho",
                        CreatedAtUtc = time.GetUtcNow(),
                        UpdatedAtUtc = time.GetUtcNow()
                    });
                    await db.SaveChangesAsync();
                }

                var headerAfterFailedWrite = MdVaultHeader.TryRead(vaultPath);
                Assert.IsNotNull(headerAfterFailedWrite);
                Assert.AreEqual(originalHeader.SequenceNumber, headerAfterFailedWrite.SequenceNumber);
                committedMarkerAtUtc = time.GetUtcNow();

                time.SetUtcNow(time.GetUtcNow().AddHours(-1));
                using (var db = session.CreateDbContext())
                {
                    db.People.Add(new Person
                    {
                        FullName = "Pessoa após recuo do relógio",
                        CreatedAtUtc = time.GetUtcNow(),
                        UpdatedAtUtc = time.GetUtcNow()
                    });
                    await db.SaveChangesAsync();
                }
                session.CloseVault();
            }

            using (var rejectedPasswordUnlock = new VaultSessionService(
                       time,
                       VaultPaths.ForFile(vaultPath),
                       headerTimestampWriter: (_, _) => throw new IOException("simulated reconciliation failure")))
            {
                var passwordUnlockResult = await rejectedPasswordUnlock.UnlockWithPasswordAsync("SenhaReconcile123");
                Assert.IsFalse(passwordUnlockResult.IsSuccess);
                Assert.AreEqual(Strings.Vault_DataTimestampReconcileFailed, passwordUnlockResult.ErrorMessage);
                Assert.IsFalse(rejectedPasswordUnlock.IsVaultOpened);
                Assert.AreEqual(originalHeader.SequenceNumber, MdVaultHeader.TryRead(vaultPath)!.SequenceNumber);
            }

            using (var rejectedRecoveryUnlock = new VaultSessionService(
                       time,
                       VaultPaths.ForFile(vaultPath),
                       headerTimestampWriter: (_, _) => throw new IOException("simulated reconciliation failure")))
            {
                var recoveryUnlockResult = await rejectedRecoveryUnlock.UnlockWithRecoveryKeyAsync(
                    recoveryKey,
                    "NovaSenhaReconcile123",
                    Argon2Parameters.FastForTests);
                Assert.IsFalse(recoveryUnlockResult.IsSuccess);
                Assert.AreEqual(Strings.Vault_DataTimestampReconcileFailed, recoveryUnlockResult.ErrorMessage);
                Assert.IsFalse(rejectedRecoveryUnlock.IsVaultOpened);
            }

            using var reopened = new VaultSessionService(time, VaultPaths.ForFile(vaultPath));
            var unlock = await reopened.UnlockWithPasswordAsync("SenhaReconcile123");
            Assert.IsTrue(unlock.IsSuccess, unlock.ErrorMessage);
            var reconciledHeader = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(reconciledHeader);
            Assert.IsGreaterThan(originalHeader.SequenceNumber, reconciledHeader.SequenceNumber);
            Assert.AreEqual(committedMarkerAtUtc.ToUnixTimeMilliseconds(), reconciledHeader.LastDataWriteAtUtc.ToUnixTimeMilliseconds());
            using var verify = reopened.CreateDbContext();
            Assert.AreEqual(2, await verify.People.CountAsync());
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task SyncCursorsSnapshotsOutboxAndOperationJournalsDoNotAdvanceDataTimestamp()
    {
        var root = CreateTempRoot("sync_metadata_timestamp");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaSyncMetadata123", "sync-metadata", Argon2Parameters.FastForTests)).IsSuccess);
            var vaultPath = session.Paths.VaultFilePath;
            var original = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(original);

            var accountId = Guid.NewGuid();
            var personId = Guid.NewGuid();
            var eventId = Guid.NewGuid();
            var provenanceId = Guid.NewGuid();
            var calendarSourceId = Guid.NewGuid();
            time.SetUtcNow(time.GetUtcNow().AddMinutes(1));
            using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(new ConnectedAccount
                {
                    Id = accountId,
                    ExternalAccountId = "sync-metadata-account",
                    Email = "sync-metadata@example.test",
                    DisplayName = "Sync metadata account",
                    PeopleSyncToken = "cursor-before"
                });
                db.People.Add(new Person
                {
                    Id = personId,
                    FullName = "Contato sincronizado",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.ScheduleEvents.Add(new ScheduleEvent
                {
                    Id = eventId,
                    OwnerAccountId = accountId,
                    CalendarSourceId = calendarSourceId,
                    ExternalEventId = "remote-event-1",
                    Title = "Evento sincronizado",
                    StartAtUtc = time.GetUtcNow(),
                    EndAtUtc = time.GetUtcNow().AddHours(1),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }

            var afterDomainWrite = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterDomainWrite);
            Assert.IsGreaterThan(original.SequenceNumber, afterDomainWrite.SequenceNumber);

            time.SetUtcNow(time.GetUtcNow().AddHours(1));
            using (var db = session.CreateDbContext())
            {
                db.PersonProvenances.Add(new PersonProvenance
                {
                    Id = provenanceId,
                    PersonId = personId,
                    SourceKind = ContactSourceKind.GooglePeople,
                    ExternalAccountId = "sync-metadata-account",
                    ExternalRecordId = "remote-person-1",
                    SyncState = SyncState.Pending
                });
                await db.SaveChangesAsync();
            }

            var afterProvenanceAdded = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterProvenanceAdded);
            Assert.AreEqual(afterDomainWrite.SequenceNumber, afterProvenanceAdded.SequenceNumber);
            Assert.AreEqual(afterDomainWrite.LastDataWriteAtUtc, afterProvenanceAdded.LastDataWriteAtUtc);

            using (var db = session.CreateDbContext())
            {
                var account = await db.ConnectedAccounts.SingleAsync(item => item.Id == accountId);
                account.PeopleSyncToken = "cursor-after";
                db.CalendarSources.Add(new CalendarSource
                {
                    Id = calendarSourceId,
                    ConnectedAccountId = accountId,
                    ExternalCalendarId = "remote-calendar-1",
                    Name = "Calendar",
                    SyncToken = "calendar-cursor"
                });

                var provenance = await db.PersonProvenances.SingleAsync(item => item.Id == provenanceId);
                provenance.RemoteETag = "etag-2";
                provenance.SyncState = SyncState.Synced;
                provenance.BaseSnapshotJson = "{\"remote\":true}";
                provenance.RemoteConflictSnapshotJson = "{\"conflict\":true}";
                provenance.LastSyncedAtUtc = time.GetUtcNow();

                var scheduleEvent = await db.ScheduleEvents.SingleAsync(item => item.Id == eventId);
                scheduleEvent.SyncState = SyncState.Synced;
                scheduleEvent.RemoteETag = "event-etag-2";
                scheduleEvent.BaseSnapshotJson = "{\"remote\":true}";
                scheduleEvent.RemoteConflictSnapshotJson = "{\"conflict\":true}";

                db.SyncOutboxItems.Add(new SyncOutboxItem
                {
                    ConnectedAccountId = accountId,
                    OperationKind = OutboxOperationKind.UpsertEvent,
                    EntityType = "ScheduleEvent",
                    EntityId = eventId,
                    PayloadJson = "{\"event\":true}",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.RecordTransferOperations.Add(new RecordTransferOperation
                {
                    RecordKind = TransferRecordKind.Event,
                    RecordId = eventId,
                    State = TransferOperationState.Validating,
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.GoogleRecordDeletionOperations.Add(new GoogleRecordDeletionOperation
                {
                    RecordKind = TransferRecordKind.Event,
                    RecordId = eventId,
                    ConnectedAccountId = accountId,
                    ContainerExternalId = "remote-calendar-1",
                    ExternalRecordId = "remote-event-1",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }

            var afterOperationalWrites = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterOperationalWrites);
            Assert.AreEqual(afterDomainWrite.SequenceNumber, afterOperationalWrites.SequenceNumber);
            Assert.AreEqual(afterDomainWrite.LastDataWriteAtUtc, afterOperationalWrites.LastDataWriteAtUtc);

            using (var db = session.CreateDbContext())
            {
                var provenance = await db.PersonProvenances.SingleAsync(item => item.Id == provenanceId);
                db.PersonProvenances.Remove(provenance);
                await db.SaveChangesAsync();
            }

            var afterProvenanceRemoved = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterProvenanceRemoved);
            Assert.AreEqual(afterDomainWrite.SequenceNumber, afterProvenanceRemoved.SequenceNumber);
            Assert.AreEqual(afterDomainWrite.LastDataWriteAtUtc, afterProvenanceRemoved.LastDataWriteAtUtc);
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task OwnerTransfersAndContactPreferencesAdvanceDataTimestamp()
    {
        var root = CreateTempRoot("data_owner");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaOwnerData123", "owner-data", Argon2Parameters.FastForTests)).IsSuccess);
            var vaultPath = session.Paths.VaultFilePath;
            var original = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(original);
            var personId = Guid.NewGuid();
            var noteId = Guid.NewGuid();
            time.SetUtcNow(time.GetUtcNow().AddMinutes(1));

            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    Id = personId,
                    FullName = "Pessoa transferida",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.Notes.Add(new NoteItem
                {
                    Id = noteId,
                    Title = "Nota transferida",
                    Body = "Conteúdo",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.SaveChanges();
            }

            var afterCreate = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterCreate);
            Assert.AreEqual(original.SequenceNumber + 1, afterCreate.SequenceNumber);

            time.SetUtcNow(time.GetUtcNow().AddHours(1));
            using (var db = session.CreateDbContext())
            {
                var person = await db.People.SingleAsync(item => item.Id == personId);
                person.MuteBirthdays = true;
                var note = await db.Notes.SingleAsync(item => item.Id == noteId);
                note.OwnerAccountId = Guid.NewGuid();
                await db.SaveChangesAsync();
            }

            var afterOwnerAndPreferenceChange = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(afterOwnerAndPreferenceChange);
            Assert.AreEqual(afterCreate.SequenceNumber + 1, afterOwnerAndPreferenceChange.SequenceNumber);
            Assert.AreEqual(time.GetUtcNow(), afterOwnerAndPreferenceChange.LastDataWriteAtUtc);
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task MdVaultHeader_DualSlot_SurvivesHalfWrittenSlotCorruptionAndReadsLastWriteWithoutPassword()
    {
        var root = CreateTempRoot("header");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using (var session = new VaultSessionService(time, paths))
            {
                var created = await session.CreateVaultAsync("SenhaHeader123", "work", Argon2Parameters.FastForTests, "pt-BR");
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
                Assert.EndsWith("work.v1.0.mdvault", paths.VaultFilePath, StringComparison.OrdinalIgnoreCase);
                Assert.IsFalse(File.Exists(Path.Combine(root, "vault.meta.json")), "Manifest vault.meta.json must not exist.");

                time.SetUtcNow(time.GetUtcNow().AddHours(3));
                using (var db = session.CreateDbContext())
                {
                    db.People.Add(new Person { FullName = "Lucas Header", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() });
                    await db.SaveChangesAsync();
                }

                // Read-only unencrypted header inspection without password
                var inspector = new VaultInspector();
                var inspected = inspector.InspectFile(paths.VaultFilePath);
                Assert.AreEqual(VaultInspectionStatus.ValidCompatible, inspected.Status);
                Assert.AreEqual("pt-BR", inspected.UiLanguage);
                Assert.AreEqual(time.GetUtcNow(), inspected.LastDataWriteAtUtc);

                var history = await session.GetSchemaHistoryAsync();
                Assert.IsNotEmpty(history);
                session.CloseVault();
            }

            // WAL/SHM/Lock must be absent after clean CloseVault
            Assert.IsFalse(File.Exists(paths.VaultFilePath + "-wal"));
            Assert.IsFalse(File.Exists(paths.VaultFilePath + "-shm"));
            Assert.IsFalse(File.Exists(paths.LockFilePath));

            // Corrupt slot B (bytes 2048..4095) simulating half-written header crash -> slot A must recover transparently
            var (latestHeader, activeSlot) = MdVaultHeader.TryReadWithSlot(paths.VaultFilePath);
            Assert.IsNotNull(latestHeader);
            var targetCorruptOffset = activeSlot == 1 ? MdVaultHeader.SlotSize : 0;
            await using (var fs = new FileStream(paths.VaultFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Position = targetCorruptOffset;
                var garbage = new byte[MdVaultHeader.SlotSize];
                RandomNumberGenerator.Fill(garbage);
                await fs.WriteAsync(garbage);
                fs.Flush(true);
            }

            var recovered = MdVaultHeader.TryRead(paths.VaultFilePath);
            Assert.IsNotNull(recovered, "Header must recover from intact alternating slot.");
            Assert.AreEqual(latestHeader.VaultId, recovered.VaultId);
            Assert.AreEqual("pt-BR", recovered.UiLanguage);
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task UnsupportedNonMdVaultFile_IsRejectedByInspectionAndUnlockWithoutChangingFiles()
    {
        var root = CreateTempRoot("non_mdvault_rejected");
        var unknownDirectory = Path.Combine(root, "unknown");
        var sourceDirectory = Path.Combine(root, "source");
        Directory.CreateDirectory(unknownDirectory);
        Directory.CreateDirectory(sourceDirectory);
        var password = "SenhaTeste123";
        var rawDatabasePath = Path.Combine(unknownDirectory, "vault.db");
        var rawMetadataPath = Path.Combine(unknownDirectory, "vault.meta.json");

        try
        {
            var sourcePaths = VaultPaths.ForFile(Path.Combine(sourceDirectory, "source.v1.0.mdvault"));
            VaultMetadata metadata;
            byte[] sourceBytes;
            using (var sourceSession = new VaultSessionService(
                       new FakeTimeProvider(new DateTimeOffset(2026, 7, 3, 12, 0, 0, TimeSpan.Zero)), sourcePaths))
            {
                var created = await sourceSession.CreateVaultAsync(
                    password, "unsupported fixture", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
                metadata = sourceSession.CurrentMetadata!;
                sourceBytes = await File.ReadAllBytesAsync(sourceSession.Paths.VaultFilePath);
                sourceSession.CloseVault();
            }

            Assert.IsGreaterThan(MdVaultHeader.TotalHeaderSize, sourceBytes.Length);
            await File.WriteAllBytesAsync(
                rawDatabasePath,
                sourceBytes[MdVaultHeader.TotalHeaderSize..]);
            await File.WriteAllTextAsync(rawMetadataPath, JsonSerializer.Serialize(metadata));

            var databaseHashBefore = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(rawDatabasePath)));
            var metadataHashBefore = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(rawMetadataPath)));
            var inspector = new VaultInspector();

            var inspection = inspector.InspectFile(rawDatabasePath);
            Assert.AreEqual(VaultInspectionStatus.NotMeridianVault, inspection.Status);
            Assert.IsFalse(string.IsNullOrWhiteSpace(inspection.ErrorMessage));
            Assert.IsFalse(inspector.TryVerifyCredentialsReadOnly(
                rawDatabasePath, password, isRecoveryKey: false, out var rawMasterKey));
            Assert.IsNull(rawMasterKey);

            using (var session = new VaultSessionService(
                       new FakeTimeProvider(new DateTimeOffset(2026, 7, 3, 12, 0, 0, TimeSpan.Zero)),
                       VaultPaths.ForFile(rawDatabasePath)))
            {
                var unlock = await session.UnlockWithPasswordAsync(password);
                Assert.IsFalse(unlock.IsSuccess);
                Assert.IsFalse(string.IsNullOrWhiteSpace(unlock.ErrorMessage));
            }

            Assert.AreEqual(databaseHashBefore, Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(rawDatabasePath))));
            Assert.AreEqual(metadataHashBefore, Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(rawMetadataPath))));
            CollectionAssert.AreEquivalent(
                new[] { rawDatabasePath, rawMetadataPath },
                Directory.GetFiles(unknownDirectory));
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task VaultRestore_InspectsBkpNonDestructively_PreservesForeignCorruptOrNewerBkpByteForByte()
    {
        var root = CreateTempRoot("restore_bkp");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 1, 8, 0, 0, TimeSpan.Zero));
        try
        {
            var activeDir = Path.Combine(root, "active");
            var backupSourceDir = Path.Combine(root, "external");
            Directory.CreateDirectory(activeDir);
            Directory.CreateDirectory(backupSourceDir);

            // 1. Create active vault with newer LastDataWriteAtUtc
            var activePaths = VaultPaths.CreateDefault(activeDir);
            string activeVaultFilePath;
            using (var activeSession = new VaultSessionService(time, activePaths))
            {
                Assert.IsTrue((await activeSession.CreateVaultAsync("SenhaActive1", "personal", Argon2Parameters.FastForTests)).IsSuccess);
                activeVaultFilePath = activeSession.Paths.VaultFilePath;
                time.AdvanceDays(7);
                using (var db = activeSession.CreateDbContext())
                {
                    db.People.Add(new Person { FullName = "Semana Nova", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() });
                    await db.SaveChangesAsync();
                }
                activeSession.CloseVault();
            }

            // 2. Arbitrary named backup without version in filename (.bkp only)
            var validAnonBkp = Path.Combine(backupSourceDir, "meu_arquivo_antigo.bkp");
            var anonPaths = VaultPaths.CreateDefault(backupSourceDir);
            using (var anonSession = new VaultSessionService(new FakeTimeProvider(new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero)), anonPaths))
            {
                Assert.IsTrue((await anonSession.CreateVaultAsync("SenhaAnon1", "anon", Argon2Parameters.FastForTests)).IsSuccess);
                anonSession.CloseVault();
            }
            File.Move(anonPaths.VaultFilePath, validAnonBkp);

            // 3. Corrupt / foreign / newer .bkp files
            var foreignBkp = Path.Combine(backupSourceDir, "not_meridian.bkp");
            await File.WriteAllBytesAsync(foreignBkp, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
            var foreignHashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(foreignBkp)));

            var corruptHeaderBkp = Path.Combine(backupSourceDir, "corrupted_header.bkp");
            var corruptBytes = new byte[MdVaultHeader.TotalHeaderSize + 128];
            RandomNumberGenerator.Fill(corruptBytes);
            await File.WriteAllBytesAsync(corruptHeaderBkp, corruptBytes);
            var corruptHashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(corruptHeaderBkp)));

            var newerBkp = Path.Combine(backupSourceDir, "future.v9.0.mdvault.bkp");
            File.Copy(validAnonBkp, newerBkp);
            var (nh, _) = MdVaultHeader.TryReadWithSlot(newerBkp);
            MdVaultHeader.WriteUpdatedSlot(newerBkp, nh! with { SchemaVersion = 9, SeriesLabel = "v9.0" });
            var newerHashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(newerBkp)));

            using var activeSessionForRestore = new VaultSessionService(time, activePaths);
            var inspector = new VaultInspector();

            // Foreign & corrupt & newer .bkp must fail without modifying filename, extension, or a single byte
            var foreignRes = await activeSessionForRestore.RestoreBackupAsync(foreignBkp);
            Assert.IsFalse(foreignRes.Succeeded);
            Assert.AreEqual(foreignHashBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(foreignBkp))));

            var corruptRes = await activeSessionForRestore.RestoreBackupAsync(corruptHeaderBkp);
            Assert.IsFalse(corruptRes.Succeeded);
            Assert.AreEqual(corruptHashBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(corruptHeaderBkp))));

            var newerRes = await activeSessionForRestore.RestoreBackupAsync(newerBkp);
            Assert.IsFalse(newerRes.Succeeded);
            Assert.Contains("v9.0", newerRes.ErrorMessage!);
            Assert.AreEqual(newerHashBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(newerBkp))));

            // Arbitrary valid .bkp without version in name succeeds & adopts canonical versioned filename without overwriting active vault
            var anonRes = await activeSessionForRestore.RestoreBackupAsync(validAnonBkp);
            Assert.IsTrue(anonRes.Succeeded, anonRes.ErrorMessage);
            Assert.IsNotNull(anonRes.RestoredVaultFilePath);
            Assert.IsTrue(File.Exists(anonRes.RestoredVaultFilePath!));
            Assert.EndsWith(".v1.0.mdvault", anonRes.RestoredVaultFilePath!, StringComparison.OrdinalIgnoreCase);
            Assert.IsTrue(File.Exists(activeVaultFilePath), "Active vault must never be silently clobbered during restore.");

            // Comparative discovery around application shows main vault newer than older backup
            var discovery = inspector.DiscoverAroundApplication([activeDir, backupSourceDir]);
            Assert.IsTrue(discovery.MainVaults.Any(v => v.VaultId == MdVaultHeader.TryRead(activeVaultFilePath)!.VaultId));
            Assert.IsTrue(discovery.BackupFiles.Any(b => b.FilePath == newerBkp && b.IsNewerThanCurrentApp));
            Assert.IsTrue(discovery.BackupFiles.Any(b => b.FilePath == validAnonBkp && !b.IsNewerThanCurrentApp));
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task PortableMode_SuppressesHostLogsAndEnvFallback_And_DeploymentLifecycleWorks()
    {
        var root = CreateTempRoot("deploy_portable");
        var originalPortableMode = DiagnosticPathResolver.IsPortableMode;
        try
        {
            var portableDir = Path.Combine(root, "usb-portable");
            var programDir = Path.Combine(root, "localappdata-programs");
            var userVaultsDir = Path.Combine(root, "localappdata-vaults");
            var hostLogProbeDir = Path.Combine(root, "host-diag-probe");
            Directory.CreateDirectory(portableDir);
            Directory.CreateDirectory(hostLogProbeDir);

            var fakeExe = Path.Combine(portableDir, "MeridianDesk.exe");
            await File.WriteAllBytesAsync(fakeExe, [0x4D, 0x5A, 0x00, 0x01]);

            var env = new AppDeploymentEnvironment(fakeExe, portableDir, programDir, userVaultsDir);
            Assert.AreEqual(DeploymentMode.Portable, env.Mode);
            Assert.IsTrue(env.IsPortableMode());

            // In portable mode, DiagnosticPathResolver.IsPortableMode suppresses automatic host logs
            DiagnosticPathResolver.IsPortableMode = true;
            var diagLog = new AppDiagnosticLog(baseDirectory: hostLogProbeDir);
            diagLog.RecordException("PortableCheck", "ShouldStayInMemoryOnly", new InvalidOperationException("must not write"));
            var transferLog = new TransferDiagnosticLog(baseDirectory: hostLogProbeDir);
            await transferLog.TryWriteAsync(new RecordTransferOperation(), "PortableTransfer", new InvalidOperationException("must not write"));
            Assert.IsEmpty(Directory.GetFiles(hostLogProbeDir), "Portable execution must write zero files into host diagnostic folders.");

            // Portable OAuth loopback adapter must refuse host MERIDIAN_GOOGLE_CLIENT_ID env var when portable mode is active
            Environment.SetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID", "host-leaked-client-id");
            try
            {
                using var http = new HttpClient();
                var oauth = new GoogleOAuthDesktopAdapter(new GoogleOAuthClientOptions(string.Empty), http, deploymentEnvironment: env);
                var ex = await Assert.ThrowsExactlyAsync<UserSafeException>(() => oauth.AuthorizeInteractiveAsync(["openid"]));
                Assert.AreEqual(Strings.GoogleAuth_ConfigureCredentialsFirst, ex.Message);
            }
            finally
            {
                Environment.SetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID", null);
            }

            // Create vault alongside portable USB exe and test Install + Replace + Import + Uninstall (on disk without registry side effects or clean)
            var vaultSourceDir = Path.Combine(portableDir, "vaults");
            var vaultPaths = VaultPaths.CreateDefault(vaultSourceDir);
            using (var session = new VaultSessionService(TimeProvider.System, vaultPaths))
            {
                Assert.IsTrue((await session.CreateVaultAsync("SenhaUsb123", "travel", Argon2Parameters.FastForTests)).IsSuccess);
                session.CloseVault();
            }

            var importResult = await env.ImportVaultFileAsync(vaultPaths.VaultFilePath, targetDirectory: userVaultsDir);
            Assert.IsTrue(importResult.IsSuccess, importResult.ErrorMessage);
            Assert.IsTrue(File.Exists(importResult.Value!));
            Assert.StartsWith(userVaultsDir, importResult.Value!, StringComparison.OrdinalIgnoreCase);
            Assert.IsTrue(File.Exists(vaultPaths.VaultFilePath), "Import copies without deleting user's source USB vault.");

            // Installed mode verification (simulated marker in isolated localappdata-programs)
            Directory.CreateDirectory(programDir);
            var installedExe = Path.Combine(programDir, "MeridianDesk.exe");
            File.Copy(fakeExe, installedExe, overwrite: true);
            await File.WriteAllTextAsync(Path.Combine(programDir, ".installed"), "1.0.0");
            var installedEnv = new AppDeploymentEnvironment(installedExe, programDir, programDir, userVaultsDir);
            Assert.AreEqual(DeploymentMode.Installed, installedEnv.Mode);
            Assert.IsFalse(installedEnv.IsPortableMode());
            Assert.AreEqual(userVaultsDir, installedEnv.GetDefaultVaultsDirectory());
        }
        finally
        {
            DiagnosticPathResolver.IsPortableMode = originalPortableMode;
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public void SecurityBoundaries_VaultGateIsIsolated_And_LockClearsSensitiveUiCollectionsAndFailsClosedTokens()
    {
        var gateCtorParams = typeof(VaultGateViewModel).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).ToList();
        Assert.DoesNotContain(typeof(IVaultSession), gateCtorParams, "VaultGateViewModel must not depend directly on unrestricted IVaultSession.");
        Assert.DoesNotContain(typeof(IUnlockedVaultSession), gateCtorParams);
        Assert.DoesNotContain(typeof(MeridianDeskDbContext), gateCtorParams);
        CollectionAssert.Contains(gateCtorParams, typeof(IVaultGateFacade));

        var root = CreateTempRoot("sec_lock");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue(session.CreateVaultAsync("SenhaLock123", "vault", Argon2Parameters.FastForTests).GetAwaiter().GetResult().IsSuccess);

            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person { FullName = "Sensitive Person", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() });
                db.ConnectedAccounts.Add(new ConnectedAccount
                {
                    ExternalAccountId = "sec-ext-1",
                    Email = "secret@example.test",
                    DisplayName = "Secret User",
                    EncryptedAccessToken = "plaintext-not-enc-v1-must-fail-closed",
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
                });
                db.SaveChanges();
            }

            // Verify GoogleAccountAccessTokenProvider fails closed on non enc:v1: token (no plaintext fallback!)
            var tokenProvider = new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time);
            using (var dbCheck = session.CreateDbContext())
            {
                var badAcc = dbCheck.ConnectedAccounts.Single();
                Assert.ThrowsAsync<HttpRequestException>(() => tokenProvider.GetValidAccessTokenAsync(badAcc)).GetAwaiter().GetResult();
            }

            // Build MainViewModel, verify Lock clears PeopleList, ConnectedAccounts, VaultSchemaHistoryEntries, SyncCompatibility state
            var contexts = new ContextService(session);
            var today = new TodayQueryService(session, time);
            var alerts = new AlertEngineService(session, time, new NullNotifyChannel());
            var import = new ContactImportService(session, time);
            var finance = new FinanceService(session, time);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time, accessTokenProvider: tokenProvider);
            var accountSync = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(session, today, alerts, import, finance, subs, notes, accountSync, time, contexts);

            vm.HasConfirmedRecoverySaved = true;
            vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            vm.LoadPeopleAsync().GetAwaiter().GetResult();
            vm.LoadSettingsAsync().GetAwaiter().GetResult();
            Assert.IsNotEmpty(vm.PeopleList);
            Assert.IsNotEmpty(vm.ConnectedAccounts);

            vm.IsSyncBlockedByCompatibility = true;
            vm.SyncCompatibilityWarningText = "Should clear";

            vm.Lock();

            Assert.IsTrue(vm.IsLocked);
            Assert.IsEmpty(vm.PeopleList);
            Assert.IsEmpty(vm.ConnectedAccounts);
            Assert.IsEmpty(vm.VaultSchemaHistoryEntries);
            Assert.IsFalse(vm.IsSyncBlockedByCompatibility);
            Assert.IsNull(vm.SyncCompatibilityWarningText);
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    private sealed class NullNotifyChannel : INotificationChannel
    {
        public Task DeliverWindowsNotificationAsync(Core.Alerts.AlertItem alert, bool genericMode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeliverFloatingBannerAsync(Core.Alerts.AlertItem alert, bool genericMode, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
