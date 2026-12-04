using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class GoogleRecordTransferTests
{
    private sealed class PrivateTransferPort : IGooglePrivateVaultTransferPort
    {
        public Task<GoogleTransferValidation> ValidateTransferBundleAsync(
            ConnectedAccount? source, string? sourceAccessToken, ConnectedAccount? destination, string? destinationAccessToken,
            RecordTransferOperation operation, string sourceBundleJson, string destinationBundleJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GoogleTransferValidation(true, false, false, null));

        public Task<PrivateVaultTransferCommit> UpsertTransferBundleAsync(ConnectedAccount destination, string accessToken,
            RecordTransferOperation operation, string destinationBundleJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateVaultTransferCommit("commit-dest", DateTimeOffset.UtcNow));

        public Task<PrivateVaultTransferCommit> DeleteTransferBundleFromSourceAsync(ConnectedAccount source, string accessToken,
            RecordTransferOperation operation, string sourceBundleJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateVaultTransferCommit("commit-source", DateTimeOffset.UtcNow));

        public Task RollbackTransferBundleAsync(ConnectedAccount destination, string accessToken,
            RecordTransferOperation operation, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [TestMethod]
    public async Task LocalTaskTransferredToGoogle_RebindsExistingFocusSegmentsWithoutChangingElapsedTime()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer1", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var owner = new ConnectedAccount
            {
                ExternalAccountId = "google-user-1",
                Email = "owner@example.test",
                DisplayName = "Owner",
                EncryptedAccessToken = "valid-token",
                TokenExpiresAtUtc = time.GetUtcNow().AddHours(1),
                EnableTasksSync = true
            };
            var list = new TaskListSource { ConnectedAccountId = owner.Id, ExternalTaskListId = "remote-list", Name = "Work" };
            var task = new TodoTask { Title = "Prepare report", Notes = "Keep the existing focus history" };
            var segment = new FocusTimeSegment
            {
                TaskId = task.Id,
                OwnerAccountId = null,
                TaskTitle = task.Title,
                StartedAtUtc = time.GetUtcNow().AddMinutes(-45),
                EndedAtUtc = time.GetUtcNow(),
                ElapsedTicks = TimeSpan.FromMinutes(45).Ticks,
                UpdatedAtUtc = time.GetUtcNow()
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(owner);
                db.TaskListSources.Add(list);
                db.TodoTasks.Add(task);
                db.FocusTimeSegments.Add(segment);
                await db.SaveChangesAsync();
            }

            var sync = new FakeGoogleSyncPort();
            var auth = new FakeGoogleAuthPort();
            var executor = new GoogleRecordTransferPort(session, sync,
                new GoogleAccountAccessTokenProvider(session, auth, time), new PrivateTransferPort());
            var service = new GoogleRecordTransferService(session, executor, time, new GoogleAccountOperationCoordinator());

            var result = await service.StartOnlineAsync(TransferRecordKind.Task, task.Id, owner.Id, list.Id);

            Assert.IsTrue(result.Succeeded, result.Message);
            Assert.HasCount(1, sync.UpsertedTasks);
            await using var verify = session.CreateDbContext();
            var transferred = await verify.TodoTasks.SingleAsync(x => x.Id == task.Id);
            var trackedSegment = await verify.FocusTimeSegments.SingleAsync(x => x.Id == segment.Id);
            Assert.AreEqual(owner.Id, transferred.OwnerAccountId);
            Assert.AreEqual("task-1", transferred.ExternalTaskId);
            Assert.AreEqual(owner.Id, trackedSegment.OwnerAccountId);
            Assert.AreEqual(owner.ExternalAccountId, trackedSegment.TaskSourceAccountExternalId);
            Assert.AreEqual(list.ExternalTaskListId, trackedSegment.TaskListExternalId);
            Assert.AreEqual("task-1", trackedSegment.TaskExternalId);
            Assert.AreEqual(TimeSpan.FromMinutes(45).Ticks, trackedSegment.ElapsedTicks);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SharedCalendarEventTransfer_IsBlockedBeforeAnyRemoteCreateOrDelete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_shared_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer2", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = new ConnectedAccount
            {
                ExternalAccountId = "google-source",
                Email = "source@example.test",
                DisplayName = "Source",
                EncryptedAccessToken = "source-token",
                TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
            };
            var destination = new ConnectedAccount
            {
                ExternalAccountId = "google-destination",
                Email = "destination@example.test",
                DisplayName = "Destination",
                EncryptedAccessToken = "destination-token",
                TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
            };
            var sourceCalendar = new CalendarSource { ConnectedAccountId = source.Id, ExternalCalendarId = "shared-calendar" };
            var destinationCalendar = new CalendarSource { ConnectedAccountId = destination.Id, ExternalCalendarId = "shared-calendar" };
            var ev = new ScheduleEvent
            {
                OwnerAccountId = source.Id,
                CalendarSourceId = sourceCalendar.Id,
                ExternalEventId = "shared-event",
                RemoteETag = "etag-1",
                Title = "Shared event",
                StartAtUtc = time.GetUtcNow(),
                EndAtUtc = time.GetUtcNow().AddHours(1)
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.CalendarSources.AddRange(sourceCalendar, destinationCalendar);
                db.ScheduleEvents.Add(ev);
                await db.SaveChangesAsync();
            }

            var sync = new FakeGoogleSyncPort();
            var executor = new GoogleRecordTransferPort(session, sync,
                new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time), new PrivateTransferPort());
            var service = new GoogleRecordTransferService(session, executor, time, new GoogleAccountOperationCoordinator());

            var result = await service.StartOnlineAsync(TransferRecordKind.Event, ev.Id, destination.Id, destinationCalendar.Id);

            Assert.IsFalse(result.Succeeded);
            Assert.IsFalse(result.NeedsUserChoice);
            Assert.AreEqual(0, sync.UpsertedEventsCount);
            Assert.AreEqual(0, sync.DeletedEventsCount);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task GoogleTaskWithMissingSourceVersion_IsConflictAndNeverCreatesOrDeletes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_conflict_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer3", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("google-source-task", "source-task-token", time);
            var destination = CreateConnectedAccount("google-destination-task", "destination-task-token", time);
            var sourceList = new TaskListSource { ConnectedAccountId = source.Id, ExternalTaskListId = "source-list", Name = "Source" };
            var destinationList = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "destination-list", Name = "Destination" };
            var task = new TodoTask
            {
                OwnerAccountId = source.Id,
                TaskListSourceId = sourceList.Id,
                ExternalTaskId = "source-task",
                RemoteETag = "etag-base",
                Title = "Do not duplicate"
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.TaskListSources.AddRange(sourceList, destinationList);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }
            var sync = new FakeGoogleSyncPort();
            var service = CreateService(session, sync, time);

            var result = await service.StartOnlineAsync(TransferRecordKind.Task, task.Id, destination.Id, destinationList.Id);

            Assert.IsFalse(result.Succeeded);
            Assert.AreEqual(0, sync.UpsertedTasks.Count);
            Assert.AreEqual(0, sync.DeletedTasksCount);
            await using var verify = session.CreateDbContext();
            Assert.AreEqual(source.Id, (await verify.TodoTasks.SingleAsync(x => x.Id == task.Id)).OwnerAccountId);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ChangedGoogleEventSource_IsConflictBeforeDestinationCreate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_event_conflict_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer7", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("google-event-source", "event-source-token", time);
            var destination = CreateConnectedAccount("google-event-dest", "event-dest-token", time);
            var sourceCalendar = new CalendarSource { ConnectedAccountId = source.Id, ExternalCalendarId = "source-calendar" };
            var destinationCalendar = new CalendarSource { ConnectedAccountId = destination.Id, ExternalCalendarId = "destination-calendar" };
            var starts = time.GetUtcNow().AddDays(2);
            var ev = new ScheduleEvent
            {
                OwnerAccountId = source.Id,
                CalendarSourceId = sourceCalendar.Id,
                ExternalEventId = "event-1",
                RemoteETag = "etag-local-base",
                Title = "Changed source event",
                StartAtUtc = starts,
                EndAtUtc = starts.AddHours(1)
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.CalendarSources.AddRange(sourceCalendar, destinationCalendar);
                db.ScheduleEvents.Add(ev);
                await db.SaveChangesAsync();
            }
            var sync = new FakeGoogleSyncPort();
            sync.EventsByCalendar[sourceCalendar.ExternalCalendarId] =
            [
                new RemoteEventPayload("event-1", null, "etag-current-google", ev.Title, null, null, starts, starts.AddHours(1),
                    "UTC", false, null, null, false)
            ];
            var service = CreateService(session, sync, time);

            var result = await service.StartOnlineAsync(TransferRecordKind.Event, ev.Id, destination.Id, destinationCalendar.Id);

            Assert.IsFalse(result.Succeeded);
            Assert.AreEqual(0, sync.UpsertedEventsCount);
            Assert.AreEqual(0, sync.DeletedEventsCount);
            await using var verify = session.CreateDbContext();
            Assert.AreEqual(source.Id, (await verify.ScheduleEvents.SingleAsync(x => x.Id == ev.Id)).OwnerAccountId);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeferredTransferCancellation_RequiresPreviewConfirmationAndRestoresOriginalRecord()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_cancel_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer4", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var destination = CreateConnectedAccount("google-cancel-dest", "cancel-token", time);
            var list = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "cancel-list", Name = "Destination" };
            var task = new TodoTask { Title = "Original title" };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(destination);
                db.TaskListSources.Add(list);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }
            var service = CreateService(session, new FakeGoogleSyncPort(), time);
            var started = await service.StartDeferredAsync(TransferRecordKind.Task, task.Id, destination.Id, list.Id);
            Assert.IsTrue(started.Succeeded, started.Message);
            Assert.IsNotNull(started.OperationId);

            await using (var editDb = session.CreateDbContext())
            {
                var edited = await editDb.TodoTasks.SingleAsync(x => x.Id == task.Id);
                edited.Title = "Edited while pending";
                await editDb.SaveChangesAsync();
            }
            var preview = await service.PreviewCancellationAsync(started.OperationId.Value);
            Assert.IsTrue(preview.LocalEditsWouldBeDiscarded);
            var declined = await service.CancelAsync(started.OperationId.Value, discardEditedDestinationData: false);
            Assert.IsTrue(declined.NeedsUserChoice);

            await using (var secondEditDb = session.CreateDbContext())
            {
                var edited = await secondEditDb.TodoTasks.SingleAsync(x => x.Id == task.Id);
                edited.Title = "Edited after preview";
                await secondEditDb.SaveChangesAsync();
            }
            var staleConfirmation = await service.CancelAsync(started.OperationId.Value, discardEditedDestinationData: true,
                expectedPreviewFingerprint: preview.Fingerprint);
            Assert.IsTrue(staleConfirmation.NeedsUserChoice);

            preview = await service.PreviewCancellationAsync(started.OperationId.Value);
            Assert.IsTrue(preview.LocalEditsWouldBeDiscarded);
            var cancelled = await service.CancelAsync(started.OperationId.Value, discardEditedDestinationData: true,
                expectedPreviewFingerprint: preview.Fingerprint);

            Assert.IsTrue(cancelled.Succeeded, cancelled.Message);
            await using var verify = session.CreateDbContext();
            var restored = await verify.TodoTasks.SingleAsync(x => x.Id == task.Id);
            Assert.IsNull(restored.OwnerAccountId);
            Assert.AreEqual("Original title", restored.Title);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AmbiguousTaskCreate_IsNeverBlindlyRetriedOrAdoptedFromTitleMatch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_retry_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer5", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var destination = CreateConnectedAccount("google-retry-dest", "retry-token", time);
            var list = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "retry-list", Name = "Destination" };
            var task = new TodoTask { Title = "Ambiguous task", DueDate = new DateOnly(2026, 12, 10) };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(destination);
                db.TaskListSources.Add(list);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }
            var sync = new FakeGoogleSyncPort { SimulateAmbiguousTimeoutOnTaskUpsert = true };
            var service = CreateService(session, sync, time);

            var firstAttempt = await service.StartOnlineAsync(TransferRecordKind.Task, task.Id, destination.Id, list.Id);
            Assert.IsFalse(firstAttempt.Succeeded);
            Assert.IsNotNull(firstAttempt.OperationId);
            Assert.AreEqual(1, sync.UpsertedTasks.Count);
            Assert.AreEqual(1, sync.Tasks.Count);

            var retry = await service.CompleteOnlineAsync(firstAttempt.OperationId.Value, proceedDespitePossibleDuplicate: true);

            Assert.IsFalse(retry.Succeeded);
            Assert.AreEqual(1, sync.UpsertedTasks.Count);
            await using var verify = session.CreateDbContext();
            Assert.IsNull((await verify.TodoTasks.SingleAsync(x => x.Id == task.Id)).ExternalTaskId);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeferredFinanceTransfer_MapsPaymentAccountAndCancellationRestoresWholePurchaseBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_finance_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransfer6", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var destination = CreateConnectedAccount("google-finance-dest", "finance-token", time);
            var sourcePaymentAccount = new PaymentAccount { Name = "Cartão pessoal", Kind = PaymentAccountKind.CreditCard };
            var destinationPaymentAccount = new PaymentAccount
            {
                OwnerAccountId = destination.Id,
                Name = "Cartão empresa",
                Kind = PaymentAccountKind.CreditCard
            };
            var purchase = new Purchase
            {
                Description = "Notebook",
                PaymentAccountId = sourcePaymentAccount.Id,
                TotalAmountCents = 120000,
                PurchaseDate = new DateOnly(2026, 12, 1),
                Modality = PurchaseModality.Installments,
                InstallmentCount = 2,
                CreatedAtUtc = time.GetUtcNow()
            };
            var first = new FinancialObligation
            {
                PurchaseId = purchase.Id,
                PaymentAccountId = sourcePaymentAccount.Id,
                StableKey = "transfer-finance-1",
                Description = "Notebook 1/2",
                InstallmentNumber = 1,
                TotalInstallments = 2,
                DueDate = new DateOnly(2027, 1, 10),
                InvoiceReferenceMonth = new DateOnly(2027, 1, 1),
                AmountCents = 60000
            };
            var second = new FinancialObligation
            {
                PurchaseId = purchase.Id,
                PaymentAccountId = sourcePaymentAccount.Id,
                StableKey = "transfer-finance-2",
                Description = "Notebook 2/2",
                InstallmentNumber = 2,
                TotalInstallments = 2,
                DueDate = new DateOnly(2027, 2, 10),
                InvoiceReferenceMonth = new DateOnly(2027, 2, 1),
                AmountCents = 60000
            };
            var settlement = new SettlementEntry
            {
                Kind = SettlementKind.ObligationPayment,
                FinancialObligationId = first.Id,
                SettledDate = new DateOnly(2027, 1, 10),
                AmountCents = 10000
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(destination);
                db.PaymentAccounts.AddRange(sourcePaymentAccount, destinationPaymentAccount);
                db.Purchases.Add(purchase);
                db.FinancialObligations.AddRange(first, second);
                db.SettlementEntries.Add(settlement);
                await db.SaveChangesAsync();
            }
            var service = CreateService(session, new FakeGoogleSyncPort(), time);

            var started = await service.StartDeferredAsync(TransferRecordKind.Finance, first.Id, destination.Id, destinationPaymentAccount.Id);

            Assert.IsTrue(started.Succeeded, started.Message);
            await using (var movedDb = session.CreateDbContext())
            {
                Assert.AreEqual(destination.Id, (await movedDb.Purchases.SingleAsync(x => x.Id == purchase.Id)).OwnerAccountId);
                Assert.AreEqual(destinationPaymentAccount.Id, (await movedDb.Purchases.SingleAsync(x => x.Id == purchase.Id)).PaymentAccountId);
                Assert.AreEqual(destination.Id, (await movedDb.FinancialObligations.SingleAsync(x => x.Id == second.Id)).OwnerAccountId);
                Assert.AreEqual(destination.Id, (await movedDb.SettlementEntries.SingleAsync(x => x.Id == settlement.Id)).OwnerAccountId);
            }

            var cancelled = await service.CancelAsync(started.OperationId!.Value, discardEditedDestinationData: true);

            Assert.IsTrue(cancelled.Succeeded, cancelled.Message);
            await using var verify = session.CreateDbContext();
            Assert.IsNull((await verify.Purchases.SingleAsync(x => x.Id == purchase.Id)).OwnerAccountId);
            Assert.AreEqual(sourcePaymentAccount.Id, (await verify.Purchases.SingleAsync(x => x.Id == purchase.Id)).PaymentAccountId);
            Assert.IsNull((await verify.FinancialObligations.SingleAsync(x => x.Id == second.Id)).OwnerAccountId);
            Assert.AreEqual(sourcePaymentAccount.Id, (await verify.FinancialObligations.SingleAsync(x => x.Id == second.Id)).PaymentAccountId);
            Assert.IsNull((await verify.SettlementEntries.SingleAsync(x => x.Id == settlement.Id)).OwnerAccountId);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static ConnectedAccount CreateConnectedAccount(string externalId, string accessToken, TimeProvider time) => new()
    {
        ExternalAccountId = externalId,
        Email = externalId + "@example.test",
        DisplayName = externalId,
        EncryptedAccessToken = accessToken,
        TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
    };

    private static GoogleRecordTransferService CreateService(VaultSessionService session, IGoogleSyncPort sync, TimeProvider time)
    {
        var executor = new GoogleRecordTransferPort(session, sync,
            new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time), new PrivateTransferPort());
        return new GoogleRecordTransferService(session, executor, time, new GoogleAccountOperationCoordinator());
    }
}
