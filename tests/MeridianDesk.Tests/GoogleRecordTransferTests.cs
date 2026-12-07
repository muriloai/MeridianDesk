using System.Text.Json;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Accounts;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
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
                EncryptedAccessToken = session.ProtectSecret("valid-token", VaultCrypto.AccountAccessTokenPurpose),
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
            var service = new GoogleRecordTransferService(session, executor, time, new AccountOperationCoordinator(),
                new TransferDiagnosticLog(Path.Combine(root, "diag.log")));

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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task LocalTaskWithMeridianOnlyFieldsIsBlockedBeforeGoogleMutation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_local_task_fields_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferLocal", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var destination = CreateConnectedAccount("google-destination-local-task", "destination-local-task-token", time, session);
            var destinationList = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "destination-list", Name = "Destination" };
            var task = new TodoTask
            {
                OwnerAccountId = null,
                Title = "Tarefa Meridian",
                LocalReminderTime = new TimeOnly(9, 30),
                IsStarred = true,
                Recurrence = TaskRecurrenceKind.Weekly,
                SubtasksJson = "[{\"title\":\"Etapa local\",\"isDone\":false}]"
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(destination);
                db.TaskListSources.Add(destinationList);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }
            var sync = new FakeGoogleSyncPort();
            var service = CreateService(session, sync, time);

            var result = await service.StartOnlineAsync(TransferRecordKind.Task, task.Id, destination.Id, destinationList.Id);

            Assert.IsFalse(result.Succeeded);
            Assert.Contains("não preserva", result.Message);
            Assert.IsEmpty(sync.UpsertedTasks);
            Assert.AreEqual(0, sync.DeletedTasksCount);
            await using var verify = session.CreateDbContext();
            var unchanged = await verify.TodoTasks.SingleAsync(item => item.Id == task.Id);
            Assert.IsNull(unchanged.OwnerAccountId);
            Assert.IsNull(unchanged.ExternalTaskId);
            Assert.AreEqual(TaskRecurrenceKind.Weekly, unchanged.Recurrence);
            Assert.IsTrue(unchanged.IsStarred);
            Assert.AreEqual(new TimeOnly(9, 30), unchanged.LocalReminderTime);

            var offlineTask = new TodoTask
            {
                OwnerAccountId = null,
                Title = "Tarefa pendente offline",
                LocalReminderTime = new TimeOnly(10, 15),
                IsStarred = true,
                Recurrence = TaskRecurrenceKind.Weekly,
                SubtasksJson = "[{\"title\":\"Etapa local\",\"isDone\":false}]"
            };
            await using (var db = session.CreateDbContext())
            {
                db.TodoTasks.Add(offlineTask);
                await db.SaveChangesAsync();
            }
            var deferred = await service.StartDeferredAsync(
                TransferRecordKind.Task, offlineTask.Id, destination.Id, destinationList.Id);
            Assert.IsTrue(deferred.Succeeded, deferred.Message);
            await using var deferredDb = session.CreateDbContext();
            var deferredTask = await deferredDb.TodoTasks.SingleAsync(item => item.Id == offlineTask.Id);
            Assert.AreEqual(destination.Id, deferredTask.OwnerAccountId);
            Assert.AreEqual(TaskRecurrenceKind.Weekly, deferredTask.Recurrence);
            Assert.IsTrue(deferredTask.IsStarred);
            Assert.AreEqual(new TimeOnly(10, 15), deferredTask.LocalReminderTime);
            Assert.IsNull(deferredTask.ExternalTaskId, "A deferred transfer must not claim success in Google.");
            Assert.IsEmpty(sync.UpsertedTasks);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
                EncryptedAccessToken = session.ProtectSecret("source-token", VaultCrypto.AccountAccessTokenPurpose),
                TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
            };
            var destination = new ConnectedAccount
            {
                ExternalAccountId = "google-destination",
                Email = "destination@example.test",
                DisplayName = "Destination",
                EncryptedAccessToken = session.ProtectSecret("destination-token", VaultCrypto.AccountAccessTokenPurpose),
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
            var service = new GoogleRecordTransferService(session, executor, time, new AccountOperationCoordinator(),
                new TransferDiagnosticLog(Path.Combine(root, "diag.log")));

            var result = await service.StartOnlineAsync(TransferRecordKind.Event, ev.Id, destination.Id, destinationCalendar.Id);

            Assert.IsFalse(result.Succeeded);
            Assert.IsFalse(result.NeedsUserChoice);
            Assert.AreEqual(0, sync.UpsertedEventsCount);
            Assert.AreEqual(0, sync.DeletedEventsCount);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var source = CreateConnectedAccount("google-source-task", "source-task-token", time, session);
            var destination = CreateConnectedAccount("google-destination-task", "destination-task-token", time, session);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var source = CreateConnectedAccount("google-event-source", "event-source-token", time, session);
            var destination = CreateConnectedAccount("google-event-dest", "event-dest-token", time, session);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task GoogleEventWithoutSourceVersion_IsBlockedBeforeDestinationCreate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_event_no_etag_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferNoEventETag", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("google-event-no-etag-source", "event-no-etag-source-token", time, session);
            var destination = CreateConnectedAccount("google-event-no-etag-dest", "event-no-etag-dest-token", time, session);
            var sourceCalendar = new CalendarSource { ConnectedAccountId = source.Id, ExternalCalendarId = "source-event-list" };
            var destinationCalendar = new CalendarSource { ConnectedAccountId = destination.Id, ExternalCalendarId = "destination-event-list" };
            var starts = time.GetUtcNow().AddDays(2);
            var ev = new ScheduleEvent
            {
                OwnerAccountId = source.Id,
                CalendarSourceId = sourceCalendar.Id,
                ExternalEventId = "event-without-source-version",
                RemoteETag = null,
                Title = "Evento sem versão",
                StartAtUtc = starts,
                EndAtUtc = starts.AddHours(1),
                SyncState = MeridianDesk.Core.People.SyncState.Synced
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
                new RemoteEventPayload(ev.ExternalEventId!, null, "current-event-etag", ev.Title, null, null,
                    starts, starts.AddHours(1), "UTC", false, null, null, false)
            ];
            var service = CreateService(session, sync, time);

            var result = await service.StartOnlineAsync(TransferRecordKind.Event, ev.Id, destination.Id, destinationCalendar.Id);

            Assert.IsFalse(result.Succeeded);
            Assert.Contains("mudou no Google", result.Message ?? string.Empty);
            Assert.AreEqual(0, sync.UpsertedEventsCount);
            Assert.AreEqual(0, sync.DeletedEventsCount);
            await using var verify = session.CreateDbContext();
            Assert.AreEqual(source.Id, (await verify.ScheduleEvents.SingleAsync(item => item.Id == ev.Id)).OwnerAccountId);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task GoogleSourceChangesDuringDeferredEventAndTaskTransfers_AreAuditedWithoutDeletingDestinationDrafts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_source_delete_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferSourceDelete", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("google-source-change", "source-change-token", time, session);
            var destination = CreateConnectedAccount("google-destination-change", "destination-change-token", time, session);
            var sourceCalendar = new CalendarSource { ConnectedAccountId = source.Id, ExternalCalendarId = "primary", Name = "Origem" };
            var destinationCalendar = new CalendarSource { ConnectedAccountId = destination.Id, ExternalCalendarId = "destination-primary", Name = "Destino" };
            var sourceList = new TaskListSource { ConnectedAccountId = source.Id, ExternalTaskListId = "list-1", Name = "Origem" };
            var destinationList = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "destination-list", Name = "Destino" };
            var starts = time.GetUtcNow().AddDays(2);
            var ev = new ScheduleEvent
            {
                OwnerAccountId = source.Id,
                CalendarSourceId = sourceCalendar.Id,
                ExternalEventId = "event-deleted-at-source",
                RemoteETag = "event-etag-original",
                Title = "Rascunho do evento",
                StartAtUtc = starts,
                EndAtUtc = starts.AddHours(1),
                SyncState = MeridianDesk.Core.People.SyncState.Synced
            };
            var task = new TodoTask
            {
                OwnerAccountId = source.Id,
                TaskListSourceId = sourceList.Id,
                ExternalTaskId = "task-deleted-at-source",
                RemoteETag = "task-etag-original",
                Title = "Rascunho da tarefa",
                SyncState = MeridianDesk.Core.People.SyncState.Synced
            };
            var updatedEvent = new ScheduleEvent
            {
                OwnerAccountId = source.Id,
                CalendarSourceId = sourceCalendar.Id,
                ExternalEventId = "event-updated-at-source",
                RemoteETag = "event-etag-original-2",
                Title = "Rascunho do evento atualizado",
                StartAtUtc = starts.AddDays(1),
                EndAtUtc = starts.AddDays(1).AddHours(1),
                SyncState = MeridianDesk.Core.People.SyncState.Synced
            };
            var updatedTask = new TodoTask
            {
                OwnerAccountId = source.Id,
                TaskListSourceId = sourceList.Id,
                ExternalTaskId = "task-updated-at-source",
                RemoteETag = "task-etag-original-2",
                Title = "Rascunho da tarefa atualizada",
                SyncState = MeridianDesk.Core.People.SyncState.Synced
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.CalendarSources.AddRange(sourceCalendar, destinationCalendar);
                db.TaskListSources.AddRange(sourceList, destinationList);
                db.ScheduleEvents.Add(ev);
                db.TodoTasks.Add(task);
                db.ScheduleEvents.Add(updatedEvent);
                db.TodoTasks.Add(updatedTask);
                await db.SaveChangesAsync();
            }

            var transferPort = new FakeGoogleSyncPort();
            var transfers = CreateService(session, transferPort, time);
            var eventTransfer = await transfers.StartDeferredAsync(TransferRecordKind.Event, ev.Id, destination.Id, destinationCalendar.Id);
            var taskTransfer = await transfers.StartDeferredAsync(TransferRecordKind.Task, task.Id, destination.Id, destinationList.Id);
            var updatedEventTransfer = await transfers.StartDeferredAsync(TransferRecordKind.Event, updatedEvent.Id, destination.Id, destinationCalendar.Id);
            var updatedTaskTransfer = await transfers.StartDeferredAsync(TransferRecordKind.Task, updatedTask.Id, destination.Id, destinationList.Id);
            Assert.IsTrue(eventTransfer.Succeeded, eventTransfer.Message);
            Assert.IsTrue(taskTransfer.Succeeded, taskTransfer.Message);
            Assert.IsTrue(updatedEventTransfer.Succeeded, updatedEventTransfer.Message);
            Assert.IsTrue(updatedTaskTransfer.Succeeded, updatedTaskTransfer.Message);

            transferPort.EventsByCalendar["primary"] =
            [
                new RemoteEventPayload(ev.ExternalEventId!, null, "event-etag-deleted", ev.Title, null, null,
                    starts, starts.AddHours(1), "UTC", false, null, null, true),
                new RemoteEventPayload(updatedEvent.ExternalEventId!, null, "event-etag-updated", "Alterado no Google", null, null,
                    updatedEvent.StartAtUtc, updatedEvent.EndAtUtc, "UTC", false, null, null, false)
            ];
            transferPort.Tasks.Add(new RemoteTaskPayload(updatedTask.ExternalTaskId!, "task-etag-updated",
                "Alterada no Google", null, null, false, null));
            var sync = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), transferPort, time);

            await sync.SyncSingleAccountAsync(source.Id);

            await using var verify = session.CreateDbContext();
            Assert.IsTrue(await verify.ScheduleEvents.AnyAsync(item => item.Id == ev.Id && item.OwnerAccountId == destination.Id));
            Assert.IsTrue(await verify.TodoTasks.AnyAsync(item => item.Id == task.Id && item.OwnerAccountId == destination.Id));
            Assert.IsTrue(await verify.ScheduleEvents.AnyAsync(item => item.Id == updatedEvent.Id && item.OwnerAccountId == destination.Id));
            Assert.IsTrue(await verify.TodoTasks.AnyAsync(item => item.Id == updatedTask.Id && item.OwnerAccountId == destination.Id));
            var eventOperation = await verify.RecordTransferOperations.SingleAsync(item => item.Id == eventTransfer.OperationId);
            var taskOperation = await verify.RecordTransferOperations.SingleAsync(item => item.Id == taskTransfer.OperationId);
            var updatedEventOperation = await verify.RecordTransferOperations.SingleAsync(item => item.Id == updatedEventTransfer.OperationId);
            var updatedTaskOperation = await verify.RecordTransferOperations.SingleAsync(item => item.Id == updatedTaskTransfer.OperationId);
            Assert.AreEqual(TransferOperationState.Conflict, eventOperation.State);
            Assert.AreEqual(TransferOperationState.Conflict, taskOperation.State);
            Assert.AreEqual(TransferOperationState.Conflict, updatedEventOperation.State);
            Assert.AreEqual(TransferOperationState.Conflict, updatedTaskOperation.State);
            Assert.Contains("removida durante a transferência", eventOperation.LastError ?? string.Empty);
            Assert.Contains("removida durante a transferência", taskOperation.LastError ?? string.Empty);
            Assert.Contains("mudou durante a transferência", updatedEventOperation.LastError ?? string.Empty);
            Assert.Contains("mudou durante a transferência", updatedTaskOperation.LastError ?? string.Empty);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var destination = CreateConnectedAccount("google-cancel-dest", "cancel-token", time, session);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CompletingAndCancellingSameTransfer_OnlyOneOperationWins()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_race_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferRace", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var destination = CreateConnectedAccount("google-race-dest", "race-token", time, session);
            var list = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "race-list", Name = "Destination" };
            var task = new TodoTask { Title = "Task under transfer" };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(destination);
                db.TaskListSources.Add(list);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }

            var sync = new FakeGoogleSyncPort();
            var service = CreateService(session, sync, time);
            var started = await service.StartDeferredAsync(TransferRecordKind.Task, task.Id, destination.Id, list.Id);
            Assert.IsTrue(started.Succeeded, started.Message);
            Assert.IsNotNull(started.OperationId);

            var outcomes = await Task.WhenAll(
                service.CompleteOnlineAsync(started.OperationId.Value),
                service.CancelAsync(started.OperationId.Value, discardEditedDestinationData: true));

            Assert.AreEqual(1, outcomes.Count(outcome => outcome.Succeeded), "Completion and cancellation must serialize; only one can commit.");
            await using var verify = session.CreateDbContext();
            var operation = await verify.RecordTransferOperations.SingleAsync(item => item.Id == started.OperationId.Value);
            var finalTask = await verify.TodoTasks.SingleAsync(item => item.Id == task.Id);
            if (operation.State == TransferOperationState.Completed)
            {
                Assert.AreEqual(destination.Id, finalTask.OwnerAccountId);
                Assert.AreEqual(1, sync.UpsertedTasks.Count);
            }
            else
            {
                Assert.AreEqual(TransferOperationState.Cancelled, operation.State);
                Assert.IsNull(finalTask.OwnerAccountId);
                Assert.AreEqual(0, sync.UpsertedTasks.Count);
            }
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var destination = CreateConnectedAccount("google-retry-dest", "retry-token", time, session);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var destination = CreateConnectedAccount("google-finance-dest", "finance-token", time, session);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static ConnectedAccount CreateConnectedAccount(string externalId, string accessToken, TimeProvider time, IVaultSession? session = null) => new()
    {
        ExternalAccountId = externalId,
        Email = externalId + "@example.test",
        DisplayName = externalId,
        EncryptedAccessToken = session is not null
            ? session.ProtectSecret(accessToken, VaultCrypto.AccountAccessTokenPurpose)
            : accessToken,
        TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
    };

    private static GoogleRecordTransferService CreateService(VaultSessionService session, IGoogleSyncPort sync, TimeProvider time)
    {
        var executor = new GoogleRecordTransferPort(session, sync,
            new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time), new PrivateTransferPort());
        var diagDir = Path.GetDirectoryName(session.Paths.DataDirectory) ?? Path.GetTempPath();
        return new GoogleRecordTransferService(session, executor, time, new AccountOperationCoordinator(),
            new TransferDiagnosticLog(Path.Combine(diagDir, "diag.log")));
    }

    [TestMethod]
    public async Task ContactTransfer_DestinationEditAndAmbiguousTimeoutRetry_CompletesWithoutDuplicates()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_contact_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferContact", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("src-contact", "src-contact-tok", time, session);
            source.EnableContactsSync = true;
            var destination = CreateConnectedAccount("dest-contact", "dest-contact-tok", time, session);
            destination.EnableContactsSync = true;
            var person = new Person
            {
                OwnerAccountId = source.Id,
                FullName = "Ana Original",
                Notes = "Nota inicial"
            };
            person.Provenances.Add(new PersonProvenance
            {
                PersonId = person.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = source.ExternalAccountId,
                ExternalRecordId = "people/src-1",
                RemoteETag = "etag-src-1"
            });
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.People.Add(person);
                await db.SaveChangesAsync();
            }

            var sync = new FakeGoogleSyncPort { PersistUpsertsInRemoteState = true };
            sync.ContactsByToken["src-contact-tok"] =
            [
                new RemoteContactPayload("people/src-1", "etag-src-1", "Ana Original", null, null, null, null, [], [], [], "Nota inicial")
            ];
            var service = CreateService(session, sync, time);

            var deferred = await service.StartDeferredAsync(TransferRecordKind.Contact, person.Id, destination.Id, null);
            Assert.IsTrue(deferred.Succeeded, deferred.Message);

            await using (var editDb = session.CreateDbContext())
            {
                var tracked = await editDb.People.SingleAsync(p => p.Id == person.Id);
                tracked.FullName = "Ana Editada no Destino";
                tracked.Notes = "Nota editada durante transferência";
                await editDb.SaveChangesAsync();
            }

            sync.SimulateAmbiguousTimeoutOnContactUpsert = true;
            var ambiguousAttempt = await service.CompleteOnlineAsync(deferred.OperationId!.Value);
            Assert.IsFalse(ambiguousAttempt.Succeeded);
            Assert.HasCount(1, sync.ContactsByToken["dest-contact-tok"]);

            var retry = await service.CompleteOnlineAsync(deferred.OperationId.Value, proceedDespitePossibleDuplicate: true);
            Assert.IsTrue(retry.Succeeded, retry.Message);
            Assert.HasCount(1, sync.ContactsByToken["dest-contact-tok"]);
            Assert.AreEqual("Ana Editada no Destino", sync.ContactsByToken["dest-contact-tok"][0].FullName);
            Assert.AreEqual(1, sync.DeletedContactsCount);

            await using var verify = session.CreateDbContext();
            var finalPerson = await verify.People.Include(p => p.Provenances).SingleAsync(p => p.Id == person.Id);
            Assert.AreEqual(destination.Id, finalPerson.OwnerAccountId);
            Assert.AreEqual("Ana Editada no Destino", finalPerson.FullName);
            Assert.IsFalse(finalPerson.Provenances.Any(pr => pr.ExternalAccountId == source.ExternalAccountId));
            Assert.IsTrue(finalPerson.Provenances.Any(pr => pr.ExternalAccountId == destination.ExternalAccountId));
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task EventTransfer_DestinationEditAndAmbiguousTimeoutRetry_UsesDeterministicIdWithoutDuplicate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_event_amb_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferEvent", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("src-ev", "src-ev-tok", time, session);
            source.EnableCalendarSync = true;
            var destination = CreateConnectedAccount("dest-ev", "dest-ev-tok", time, session);
            destination.EnableCalendarSync = true;
            var srcCal = new CalendarSource { ConnectedAccountId = source.Id, ExternalCalendarId = "cal-src", Name = "Origem" };
            var destCal = new CalendarSource { ConnectedAccountId = destination.Id, ExternalCalendarId = "cal-dest", Name = "Destino" };
            var ev = new ScheduleEvent
            {
                OwnerAccountId = source.Id,
                CalendarSourceId = srcCal.Id,
                ExternalEventId = "remote-ev-src",
                RemoteETag = "etag-ev-src",
                Title = "Reunião Original",
                StartAtUtc = time.GetUtcNow().AddHours(2),
                EndAtUtc = time.GetUtcNow().AddHours(3)
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.CalendarSources.AddRange(srcCal, destCal);
                db.ScheduleEvents.Add(ev);
                await db.SaveChangesAsync();
            }

            var sync = new FakeGoogleSyncPort { PersistUpsertsInRemoteState = true };
            sync.EventsByCalendar["cal-src"] =
            [
                new RemoteEventPayload("remote-ev-src", null, "etag-ev-src", "Reunião Original", null, null,
                    ev.StartAtUtc, ev.EndAtUtc, ev.TimeZoneId, false, null, null, false)
            ];
            var service = CreateService(session, sync, time);
            var deferred = await service.StartDeferredAsync(TransferRecordKind.Event, ev.Id, destination.Id, destCal.Id);
            Assert.IsTrue(deferred.Succeeded, deferred.Message);

            await using (var editDb = session.CreateDbContext())
            {
                var tracked = await editDb.ScheduleEvents.SingleAsync(x => x.Id == ev.Id);
                tracked.Title = "Reunião Editada no Destino";
                tracked.Location = "Sala Azul";
                await editDb.SaveChangesAsync();
            }

            sync.SimulateAmbiguousTimeoutOnEventUpsert = true;
            var first = await service.CompleteOnlineAsync(deferred.OperationId!.Value);
            Assert.IsFalse(first.Succeeded);
            Assert.HasCount(1, sync.EventsByCalendar["cal-dest"]);

            var retry = await service.CompleteOnlineAsync(deferred.OperationId.Value, proceedDespitePossibleDuplicate: true);
            Assert.IsTrue(retry.Succeeded, retry.Message);
            Assert.HasCount(1, sync.EventsByCalendar["cal-dest"]);
            Assert.AreEqual("Reunião Editada no Destino", sync.EventsByCalendar["cal-dest"][0].Title);
            Assert.HasCount(1, sync.ConditionallyDeletedEvents);

            await using var verify = session.CreateDbContext();
            var finalEv = await verify.ScheduleEvents.SingleAsync(x => x.Id == ev.Id);
            Assert.AreEqual(destination.Id, finalEv.OwnerAccountId);
            Assert.AreEqual(destCal.Id, finalEv.CalendarSourceId);
            Assert.AreEqual("Reunião Editada no Destino", finalEv.Title);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task TaskTransfer_DestinationEditAndAmbiguousOriginDeleteRetry_CompletesCleanly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_task_del_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        var opened = await session.CreateVaultAsync("SenhaTransferTaskDel", Argon2Parameters.FastForTests);
        Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
        try
        {
            var source = CreateConnectedAccount("src-task", "src-task-tok", time, session);
            source.EnableTasksSync = true;
            var destination = CreateConnectedAccount("dest-task", "dest-task-tok", time, session);
            destination.EnableTasksSync = true;
            var srcList = new TaskListSource { ConnectedAccountId = source.Id, ExternalTaskListId = "list-src", Name = "Origem" };
            var destList = new TaskListSource { ConnectedAccountId = destination.Id, ExternalTaskListId = "list-dest", Name = "Destino" };
            var task = new TodoTask
            {
                OwnerAccountId = source.Id,
                TaskListSourceId = srcList.Id,
                ExternalTaskId = "remote-task-src",
                RemoteETag = "etag-task-src",
                Title = "Tarefa Original"
            };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.TaskListSources.AddRange(srcList, destList);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }

            var sync = new FakeGoogleSyncPort();
            sync.Tasks.Add(new RemoteTaskPayload("remote-task-src", "etag-task-src", "Tarefa Original", null, null, false, null));
            var service = CreateService(session, sync, time);
            var deferred = await service.StartDeferredAsync(TransferRecordKind.Task, task.Id, destination.Id, destList.Id);
            Assert.IsTrue(deferred.Succeeded, deferred.Message);

            await using (var editDb = session.CreateDbContext())
            {
                var tracked = await editDb.TodoTasks.SingleAsync(x => x.Id == task.Id);
                tracked.Title = "Tarefa Editada no Destino";
                await editDb.SaveChangesAsync();
            }

            sync.SimulateAmbiguousTimeoutOnTaskDelete = true;
            var first = await service.CompleteOnlineAsync(deferred.OperationId!.Value);
            Assert.IsFalse(first.Succeeded);
            Assert.AreEqual(1, sync.DeletedTasksCount);

            var retry = await service.CompleteOnlineAsync(deferred.OperationId.Value);
            Assert.IsTrue(retry.Succeeded, retry.Message);
            Assert.AreEqual(1, sync.DeletedTasksCount);
            Assert.HasCount(1, sync.Tasks);
            Assert.AreEqual("Tarefa Editada no Destino", sync.Tasks[0].Title);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PrivateDomainTransfers_NoteSubscriptionFinance_WithRealPrivateVaultSyncService_ReplicateDestinationEditsAndRecoverFromLostResponse()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_transfer_private_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var verifyRoot = Path.Combine(Path.GetTempPath(), $"md_transfer_private_verify_{Guid.NewGuid():N}");
        var verifyPaths = VaultPaths.CreateDefault(Path.Combine(verifyRoot, "data"), Path.Combine(verifyRoot, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        using var verifySession = new VaultSessionService(time, verifyPaths);
        Assert.IsTrue((await session.CreateVaultAsync("SenhaPrivateMain", Argon2Parameters.FastForTests)).IsSuccess);
        Assert.IsTrue((await verifySession.CreateVaultAsync("SenhaPrivateVerify", Argon2Parameters.FastForTests)).IsSuccess);
        try
        {
            var source = new ConnectedAccount
            {
                ExternalAccountId = "priv-src-sub",
                Email = "priv-src@example.test",
                DisplayName = "PrivSource",
                EncryptedAccessToken = session.ProtectSecret("priv-src-tok", VaultCrypto.AccountAccessTokenPurpose),
                TokenExpiresAtUtc = time.GetUtcNow().AddHours(1),
                GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                EnableMeridianDataBackup = true,
                EnableNotesBackup = true,
                EnableSubscriptionsBackup = true,
                EnableFinanceBackup = true
            };
            var destination = new ConnectedAccount
            {
                ExternalAccountId = "priv-dest-sub",
                Email = "priv-dest@example.test",
                DisplayName = "PrivDest",
                EncryptedAccessToken = session.ProtectSecret("priv-dest-tok", VaultCrypto.AccountAccessTokenPurpose),
                TokenExpiresAtUtc = time.GetUtcNow().AddHours(1),
                GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                EnableMeridianDataBackup = true,
                EnableNotesBackup = true,
                EnableSubscriptionsBackup = true,
                EnableFinanceBackup = true
            };
            var srcGroup = new NoteGroup { OwnerAccountId = source.Id, Name = "Grupo Origem" };
            var destGroup = new NoteGroup { OwnerAccountId = destination.Id, Name = "Grupo Destino" };
            var note = new NoteItem { OwnerAccountId = source.Id, GroupId = srcGroup.Id, Title = "Nota Privada", Body = "Corpo inicial" };
            var sub = new SubscriptionItem
            {
                OwnerAccountId = source.Id,
                ServiceName = "Assinatura Inicial",
                InformativeAmountCents = 2500,
                NextRenewalDate = new DateOnly(2027, 1, 1)
            };
            var srcPayAcc = new PaymentAccount { OwnerAccountId = source.Id, Name = "Cartão Origem", Kind = PaymentAccountKind.CreditCard };
            var destPayAcc = new PaymentAccount { OwnerAccountId = destination.Id, Name = "Cartão Destino", Kind = PaymentAccountKind.CreditCard };
            var purchase = new Purchase
            {
                OwnerAccountId = source.Id,
                PaymentAccountId = srcPayAcc.Id,
                Description = "Compra Privada",
                TotalAmountCents = 30000,
                PurchaseDate = new DateOnly(2026, 12, 1),
                CreatedAtUtc = time.GetUtcNow()
            };
            var obligation = new FinancialObligation
            {
                OwnerAccountId = source.Id,
                PurchaseId = purchase.Id,
                PaymentAccountId = srcPayAcc.Id,
                StableKey = "priv-fin-1",
                Description = "Parcela Privada",
                DueDate = new DateOnly(2027, 1, 10),
                InvoiceReferenceMonth = new DateOnly(2027, 1, 1),
                AmountCents = 30000
            };

            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(source, destination);
                db.NoteGroups.AddRange(srcGroup, destGroup);
                db.Notes.Add(note);
                db.Subscriptions.Add(sub);
                db.PaymentAccounts.AddRange(srcPayAcc, destPayAcc);
                db.Purchases.Add(purchase);
                db.FinancialObligations.Add(obligation);
                await db.SaveChangesAsync();
            }

            var drive = new GoogleAccountLifecycleTests.MemoryAppDataDrive(
                token => token.StartsWith("priv-src", StringComparison.Ordinal) ? "source" : "destination");
            var privateVault = new GooglePrivateVaultSyncService(drive, session, time);
            await using (var db = session.CreateDbContext())
            {
                var trackedSource = await db.ConnectedAccounts.SingleAsync(a => a.Id == source.Id);
                await privateVault.SyncAsync(db, trackedSource, "priv-src-tok", allowUpload: true);
            }

            var port = new GoogleRecordTransferPort(session, new FakeGoogleSyncPort(),
                new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time), privateVault);
            var service = new GoogleRecordTransferService(session, port, time, new AccountOperationCoordinator(),
                new TransferDiagnosticLog(Path.Combine(root, "diag.log")));

            var noteDeferred = await service.StartDeferredAsync(TransferRecordKind.Note, note.Id, destination.Id, destGroup.Id);
            var subDeferred = await service.StartDeferredAsync(TransferRecordKind.Subscription, sub.Id, destination.Id, null);
            var finDeferred = await service.StartDeferredAsync(TransferRecordKind.Finance, obligation.Id, destination.Id, destPayAcc.Id);
            Assert.IsTrue(noteDeferred.Succeeded, noteDeferred.Message);
            Assert.IsTrue(subDeferred.Succeeded, subDeferred.Message);
            Assert.IsTrue(finDeferred.Succeeded, finDeferred.Message);

            await using (var editDb = session.CreateDbContext())
            {
                (await editDb.Notes.SingleAsync(x => x.Id == note.Id)).Body = "Corpo editado após pendente";
                (await editDb.Subscriptions.SingleAsync(x => x.Id == sub.Id)).ServiceName = "Assinatura Editada";
                (await editDb.FinancialObligations.SingleAsync(x => x.Id == obligation.Id)).Description = "Parcela Editada";
                await editDb.SaveChangesAsync();
            }

            // Simulate lost response on Note archive commit upload -> idempotent retry completes cleanly.
            drive.ThrowTimeoutAfterNextDataUploadCommit = true;
            var noteLoss = await service.CompleteOnlineAsync(noteDeferred.OperationId!.Value);
            Assert.IsFalse(noteLoss.Succeeded);
            var noteRetry = await service.CompleteOnlineAsync(noteDeferred.OperationId.Value);
            Assert.IsTrue(noteRetry.Succeeded, noteRetry.Message);

            var subResult = await service.CompleteOnlineAsync(subDeferred.OperationId!.Value);
            Assert.IsTrue(subResult.Succeeded, subResult.Message);
            var finResult = await service.CompleteOnlineAsync(finDeferred.OperationId!.Value);
            Assert.IsTrue(finResult.Succeeded, finResult.Message);

            // Verify using a fresh vault reading only from MemoryAppDataDrive for destination & source.
            var checkDest = CreateConnectedAccount("priv-dest-sub", "priv-dest-tok", time, verifySession);
            checkDest.GrantedScopes = "https://www.googleapis.com/auth/drive.appdata";
            checkDest.EnableMeridianDataBackup = true;
            checkDest.EnableNotesBackup = true;
            checkDest.EnableSubscriptionsBackup = true;
            checkDest.EnableFinanceBackup = true;
            var checkSource = CreateConnectedAccount("priv-src-sub", "priv-src-tok", time, verifySession);
            checkSource.GrantedScopes = "https://www.googleapis.com/auth/drive.appdata";
            checkSource.EnableMeridianDataBackup = true;
            checkSource.EnableNotesBackup = true;
            checkSource.EnableSubscriptionsBackup = true;
            checkSource.EnableFinanceBackup = true;
            await using (var vdb = verifySession.CreateDbContext())
            {
                vdb.ConnectedAccounts.AddRange(checkDest, checkSource);
                await vdb.SaveChangesAsync();
            }
            var verifySync = new GooglePrivateVaultSyncService(drive, verifySession, time);
            await using (var vdb = verifySession.CreateDbContext())
            {
                await verifySync.SyncAsync(vdb, await vdb.ConnectedAccounts.SingleAsync(a => a.Id == checkDest.Id), "priv-dest-tok", allowUpload: false);
                await verifySync.SyncAsync(vdb, await vdb.ConnectedAccounts.SingleAsync(a => a.Id == checkSource.Id), "priv-src-tok", allowUpload: false);

                var destNote = await vdb.Notes.SingleAsync(n => n.Id == note.Id);
                Assert.AreEqual(checkDest.Id, destNote.OwnerAccountId);
                Assert.AreEqual("Corpo editado após pendente", destNote.Body);

                var destSub = await vdb.Subscriptions.SingleAsync(s => s.Id == sub.Id);
                Assert.AreEqual(checkDest.Id, destSub.OwnerAccountId);
                Assert.AreEqual("Assinatura Editada", destSub.ServiceName);

                var destObligation = await vdb.FinancialObligations.SingleAsync(f => f.Id == obligation.Id);
                Assert.AreEqual(checkDest.Id, destObligation.OwnerAccountId);
                Assert.AreEqual("Parcela Editada", destObligation.Description);
            }
        }
        finally
        {
            session.Dispose();
            verifySession.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            if (Directory.Exists(verifyRoot))
                Directory.Delete(verifyRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task ConcurrentSyncAndEditors_WaitOnAccountAndRecordLeaseWithoutCorruptionOrDeadlock()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_concurrency_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        Assert.IsTrue((await session.CreateVaultAsync("SenhaConc123", Argon2Parameters.FastForTests)).IsSuccess);
        try
        {
            var account = CreateConnectedAccount("conc-acc", "conc-tok", time, session);
            account.EnableContactsSync = true;
            account.EnableTasksSync = true;
            var taskList = new TaskListSource { ConnectedAccountId = account.Id, ExternalTaskListId = "list-1", Name = "Principal" };
            var task = new TodoTask { OwnerAccountId = account.Id, TaskListSourceId = taskList.Id, Title = "Tarefa concorrente", SyncState = SyncState.Pending };
            var person = new Person { OwnerAccountId = account.Id, FullName = "Pessoa Concorrente" };
            var group = new NoteGroup { OwnerAccountId = account.Id, Name = "Notas Concorrentes" };
            var note = new NoteItem { OwnerAccountId = account.Id, GroupId = group.Id, Title = "Nota Concorrente", Body = "Inicial" };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(account);
                db.TaskListSources.Add(taskList);
                db.TodoTasks.Add(task);
                db.People.Add(person);
                db.NoteGroups.Add(group);
                db.Notes.Add(note);
                await db.SaveChangesAsync();
            }

            var enteredRemotePush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRemotePush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var syncPort = new FakeGoogleSyncPort
            {
                OnBeforeRemoteCallAsync = op =>
                {
                    if (op == "UpsertTask")
                    {
                        enteredRemotePush.TrySetResult();
                        return releaseRemotePush.Task;
                    }
                    return Task.CompletedTask;
                }
            };
            var contextService = new ContextService(session);
            await contextService.InitializeAsync();
            await contextService.SetCurrentAsync(OwnerContext.All);
            var accountCoordinator = new AccountOperationCoordinator();
            var mutationCoordinator = new RecordMutationCoordinator();
            var orchestrator = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), syncPort, time,
                operationCoordinator: accountCoordinator, recordMutationCoordinator: mutationCoordinator);
            var notesService = new NotesService(session, time, contextService, accountCoordinator, mutationCoordinator);
            var alertsService = new AlertEngineService(session, time, null, contextService, accountCoordinator, mutationCoordinator);
            var dockService = new FocusDockService(session, time, mutationCoordinator, accountCoordinator);
            try
            {
                await dockService.ActivateAsync();
                Assert.IsTrue(await dockService.UnlockEditingAsync("SenhaConc123"));

                var syncTask = orchestrator.SyncSingleAccountAsync(account.Id);
                await enteredRemotePush.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // While sync holds accountCoordinator -> mutationCoordinator, editors for the same owner/record must wait.
                var muteTask = alertsService.MutePersonBirthdaysAsync(person.Id, true);
                var noteEditTask = notesService.UpdateNoteAsync(note.Id, note.Title, "Editado após lock");
                var dockEditTask = dockService.PinAsync(task.Id);
                await Task.Delay(80);
                Assert.IsFalse(muteTask.IsCompleted, "AlertEngineService must wait while sync holds accountCoordinator.");
                Assert.IsFalse(noteEditTask.IsCompleted, "NotesService must wait while sync holds accountCoordinator.");
                Assert.IsFalse(dockEditTask.IsCompleted, "FocusDockService must wait while sync holds accountCoordinator.");

                releaseRemotePush.TrySetResult();
                await Task.WhenAll(syncTask, muteTask, noteEditTask, dockEditTask).WaitAsync(TimeSpan.FromSeconds(10));

                await using (var verify = session.CreateDbContext())
                {
                    Assert.IsTrue((await verify.People.SingleAsync(p => p.Id == person.Id)).MuteBirthdays);
                    Assert.AreEqual("Editado após lock", (await verify.Notes.SingleAsync(n => n.Id == note.Id)).Body);
                }
                Assert.IsTrue((await dockService.ReadAsync()).Queue.Any(q => q.Id == task.Id));
                await dockService.CloseAsync();
            }
            finally
            {
                dockService.Dispose();
            }
        }
        finally
        {
            session.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                for (var i = 0; i < 10; i++)
                {
                    try
                    { Directory.Delete(root, recursive: true); break; }
                    catch (IOException) when (i < 9) { await Task.Delay(50); }
                }
            }
        }
    }

    [TestMethod]
    public async Task FocusDock_CheckpointsDoNotExtendInactivityLockAndNeverDeadlockWithRemovalOrSync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_dock_conc_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        Assert.IsTrue((await session.CreateVaultAsync("SenhaDockConc123", Argon2Parameters.FastForTests)).IsSuccess);
        try
        {
            var account = CreateConnectedAccount("dock-acc", "dock-tok", time, session);
            var task = new TodoTask { OwnerAccountId = account.Id, Title = "Tarefa em foco" };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(account);
                db.TodoTasks.Add(task);
                await db.SaveChangesAsync();
            }

            var accountCoordinator = new AccountOperationCoordinator();
            var mutationCoordinator = new RecordMutationCoordinator();
            using var dock = new FocusDockService(session, time, mutationCoordinator, accountCoordinator);
            await dock.ActivateAsync();
            Assert.IsTrue(await dock.UnlockEditingAsync("SenhaDockConc123"));
            await dock.PinAsync(task.Id);
            await dock.StartAsync(task.Id);
            // Re-unlock while running (StartAsync locks editing automatically)
            Assert.IsTrue(await dock.UnlockEditingAsync("SenhaDockConc123"));

            // Advance 3 minutes -> Checkpoint preserves progress and keeps unlocked
            time.SetUtcNow(time.GetUtcNow().AddMinutes(3));
            await dock.CheckpointAsync();
            await dock.EditAsync(task.Id, "Tarefa em foco 1", null);
            Assert.IsTrue(dock.IsEditingUnlocked);

            // Advance 6 minutes (> IdleLockMinutes=5) calling CheckpointAsync:
            // CheckpointAsync alone MUST NOT reset the inactivity timeout.
            time.SetUtcNow(time.GetUtcNow().AddMinutes(6));
            await dock.CheckpointAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => dock.EditAsync(task.Id, "Bloqueado", null));
            Assert.IsFalse(dock.IsEditingUnlocked, "CheckpointAsync must preserve checkpoint without extending UI edit inactivity lock.");
            await dock.PauseAsync();

            var removal = new AccountRemovalService(session, dock, null, accountCoordinator);
            var orchestrator = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time,
                operationCoordinator: accountCoordinator, recordMutationCoordinator: mutationCoordinator);

            // Stress concurrent operations across all 3 lock levels without deadlock.
            await Task.WhenAll(
                dock.CheckpointAsync(),
                orchestrator.SyncAllAccountsAsync(),
                removal.RemoveLocallyAsync(account.Id, discardPending: true))
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            session.Dispose();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task TransferDiagnosticLog_FallsBackOnReadOnlyBaseAndLogsSanitizedNonRemoteFailuresWithCorrelation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_diag_log_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var devRoot = Path.Combine(root, "dev-repo");
            Directory.CreateDirectory(devRoot);
            await File.WriteAllTextAsync(Path.Combine(devRoot, "MeridianDesk.slnx"), "solution");
            var devSubdir = Path.Combine(devRoot, "bin", "Debug");
            Directory.CreateDirectory(devSubdir);
            var devLog = new TransferDiagnosticLog(baseDirectory: devSubdir);
            Assert.AreEqual(Path.Combine(devRoot, "meridian-contextos.log"), devLog.PathName);

            // File blocking directory creation causes CanWriteToDirectory(readOnlyBase) == false, falling back cleanly.
            var readOnlyFileAsBase = Path.Combine(root, "readonly-dist-marker.txt");
            await File.WriteAllTextAsync(readOnlyFileAsBase, "blocked");
            var fallbackDir = Path.Combine(root, "local-appdata-meridian");
            var distLog = new TransferDiagnosticLog(baseDirectory: readOnlyFileAsBase, fallbackDirectory: fallbackDir);
            Assert.AreEqual(Path.Combine(fallbackDir, "meridian-contextos.log"), distLog.PathName);

            // Unexpected non-remote failure outside remote try/catch in CompleteOnlineAsync logs sanitized metadata & preserves journal.
            var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaDiag123", Argon2Parameters.FastForTests)).IsSuccess);

            var secretTaskTitle = "TituloConfidencialDoUsuario";
            var op = new RecordTransferOperation
            {
                RecordKind = TransferRecordKind.Task,
                RecordId = Guid.NewGuid(), // Missing local record triggers unexpected InvalidOperationException before remote calls
                State = TransferOperationState.ReadyToApply,
                SnapshotJson = JsonSerializer.Serialize(new { Title = secretTaskTitle }),
                CreatedAtUtc = time.GetUtcNow(),
                UpdatedAtUtc = time.GetUtcNow()
            };
            await using (var db = session.CreateDbContext())
            {
                db.RecordTransferOperations.Add(op);
                await db.SaveChangesAsync();
            }

            var port = new GoogleRecordTransferPort(session, new FakeGoogleSyncPort(),
                new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time), new PrivateTransferPort());
            var service = new GoogleRecordTransferService(session, port, time, new AccountOperationCoordinator(), distLog);

            var failed = await service.CompleteOnlineAsync(op.Id);
            Assert.IsFalse(failed.Succeeded);
            Assert.Contains(op.Id.ToString("N"), failed.Message);
            Assert.Contains(distLog.PathName, failed.Message);
            Assert.IsTrue(File.Exists(distLog.PathName));

            var logText = await File.ReadAllTextAsync(distLog.PathName);
            Assert.Contains(op.Id.ToString("N"), logText);
            Assert.Contains(TransferRecordKind.Task.ToString(), logText);
            Assert.DoesNotContain(secretTaskTitle, logText, "Diagnostic log must never leak record payloads.");

            await using var verify = session.CreateDbContext();
            var preserved = await verify.RecordTransferOperations.SingleAsync(x => x.Id == op.Id);
            Assert.AreEqual(TransferOperationState.ReadyToApply, preserved.State);
            Assert.AreEqual(failed.Message, preserved.LastError);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
