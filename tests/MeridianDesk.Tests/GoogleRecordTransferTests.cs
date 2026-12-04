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
            var destination = CreateConnectedAccount("google-destination-local-task", "destination-local-task-token", time);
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
            var source = CreateConnectedAccount("google-event-no-etag-source", "event-no-etag-source-token", time);
            var destination = CreateConnectedAccount("google-event-no-etag-dest", "event-no-etag-dest-token", time);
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
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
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
            var source = CreateConnectedAccount("google-source-change", "source-change-token", time);
            var destination = CreateConnectedAccount("google-destination-change", "destination-change-token", time);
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
            var destination = CreateConnectedAccount("google-race-dest", "race-token", time);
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
