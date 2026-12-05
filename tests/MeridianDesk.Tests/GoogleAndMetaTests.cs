using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Import;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

internal sealed class FakeGoogleAuthPort : IGoogleAuthPort
{
    private int _counter;
    public int RefreshCallCount { get; private set; }
    public Queue<OAuthTokenResult> NextAuthorizeResults { get; } = new();
    public bool SimulateAuthorizeFailure { get; set; }
    public GoogleOAuthClientCredentials? LastCredentialOverride { get; private set; }

    public Task<OAuthTokenResult> AuthorizeInteractiveAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default)
        => AuthorizeInteractiveAsync(scopes, credentialOverride: null, cancellationToken);

    public Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        IReadOnlyList<string> scopes,
        GoogleOAuthClientCredentials? credentialOverride,
        CancellationToken cancellationToken = default)
    {
        LastCredentialOverride = credentialOverride;
        if (SimulateAuthorizeFailure)
        {
            throw new InvalidOperationException("Autorização Google recusada: access_denied");
        }
        if (NextAuthorizeResults.Count > 0)
        {
            return Task.FromResult(NextAuthorizeResults.Dequeue());
        }
        var n = Interlocked.Increment(ref _counter);
        return Task.FromResult(new OAuthTokenResult(
            $"sub-{n}", $"user{n}@gmail.com", $"Usuario {n}", $"tok-{n}", $"ref-{n}",
            DateTimeOffset.UtcNow.AddHours(1), string.Join(' ', scopes)));
    }

    public Task<OAuthTokenResult> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        RefreshCallCount++;
        return Task.FromResult(new OAuthTokenResult("sub-1", "user1@gmail.com", "Usuario 1", "new-tok", refreshToken, DateTimeOffset.UtcNow.AddHours(1), "contacts calendar tasks"));
    }
}

internal sealed class FakeGoogleSyncPort : IGoogleSyncPort
{
    public bool SimulateUnauthorized { get; set; }
    public bool SimulateAmbiguousTimeoutOnUpsert { get; set; }
    public bool SimulateAmbiguousTimeoutOnTaskUpsert { get; set; }
    public bool SimulateAmbiguousTimeoutOnContactUpsert { get; set; }
    public bool SimulateAmbiguousTimeoutOnEventUpsert { get; set; }
    public bool SimulateAmbiguousTimeoutOnTaskDelete { get; set; }
    public bool SimulateAmbiguousTimeoutOnContactDelete { get; set; }
    public bool PersistUpsertsInRemoteState { get; set; }
    public bool SimulateExpiredSyncTokenOnce { get; set; }
    public Func<string, Task>? OnBeforeRemoteCallAsync { get; set; }
    public Dictionary<string, List<RemoteContactPayload>> ContactsByToken { get; } = new();
    public List<RemoteContactPayload> UpsertedContacts { get; } = [];
    public List<RemoteTaskPayload> UpsertedTasks { get; } = [];
    public List<RemoteTaskPayload> Tasks { get; } = [];
    public List<(string CalendarId, string EventId, string ETag)> ConditionallyDeletedEvents { get; } = [];
    public int DeletedContactsCount { get; private set; }
    public int DeletedTasksCount { get; private set; }
    public int UpsertedEventsCount { get; private set; }
    public int DeletedEventsCount { get; private set; }
    public List<string> FetchedContactTokens { get; } = [];
    public Dictionary<string, List<RemoteEventPayload>> EventsByCalendar { get; } = new(StringComparer.Ordinal);
    private int _nextId;
    private int _contactEtagSeq = 1;
    private int _taskEtagSeq;

    public async Task<GoogleSyncPageResult<RemoteContactPayload>> FetchContactsAsync(string accessToken, string? syncToken, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("FetchContacts");
        FetchedContactTokens.Add(accessToken);
        if (SimulateUnauthorized)
            throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        if (SimulateExpiredSyncTokenOnce && syncToken is not null)
        {
            SimulateExpiredSyncTokenOnce = false;
            return new GoogleSyncPageResult<RemoteContactPayload>([], null, SyncTokenExpired: true);
        }

        ContactsByToken.TryGetValue(accessToken, out var list);
        return new GoogleSyncPageResult<RemoteContactPayload>(list?.ToList() ?? [], "sync-tok-2", false);
    }

    public async Task<(string ExternalRecordId, string ETag)> UpsertContactAsync(string accessToken, string? existingResourceName, string? existingETag, RemoteContactPayload contact, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("UpsertContact");
        if (SimulateUnauthorized)
            throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        if (SimulateAmbiguousTimeoutOnUpsert)
            throw new TimeoutException("Network dropped after send.");
        UpsertedContacts.Add(contact);
        var id = existingResourceName ?? $"people/new-{++_nextId}";
        var etag = $"etag-updated-{++_contactEtagSeq}";
        if (PersistUpsertsInRemoteState)
        {
            if (!ContactsByToken.TryGetValue(accessToken, out var list))
            {
                list = [];
                ContactsByToken[accessToken] = list;
            }
            var stored = contact with { ExternalRecordId = id, ETag = etag };
            var idx = list.FindIndex(c => c.ExternalRecordId == id);
            if (idx >= 0)
                list[idx] = stored;
            else
                list.Add(stored);
        }
        if (SimulateAmbiguousTimeoutOnContactUpsert && existingResourceName is null)
        {
            SimulateAmbiguousTimeoutOnContactUpsert = false;
            throw new TimeoutException("Simulated lost contact response after server commit.");
        }
        return (id, etag);
    }

    public async Task DeleteContactAsync(string accessToken, string resourceName, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("DeleteContact");
        if (SimulateUnauthorized)
            throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        DeletedContactsCount++;
        foreach (var contacts in ContactsByToken.Values)
            contacts.RemoveAll(contact => contact.ExternalRecordId == resourceName);
        if (SimulateAmbiguousTimeoutOnContactDelete)
        {
            SimulateAmbiguousTimeoutOnContactDelete = false;
            throw new TimeoutException("Simulated lost contact delete response.");
        }
    }

    public Task<IReadOnlyList<RemoteCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RemoteCalendarInfo>>([new RemoteCalendarInfo("primary", "Principal", "#2563EB", false)]);

    public async Task<GoogleSyncPageResult<RemoteEventPayload>> FetchEventsAsync(string accessToken, string externalCalendarId, string? syncToken, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("FetchEvents");
        EventsByCalendar.TryGetValue(externalCalendarId, out var events);
        return new GoogleSyncPageResult<RemoteEventPayload>(events?.ToList() ?? [], "cal-sync-1", false);
    }

    public async Task<(string ExternalEventId, string ETag)> UpsertEventAsync(string accessToken, string externalCalendarId, string? existingEventId, RemoteEventPayload payload, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("UpsertEvent");
        UpsertedEventsCount++;
        var id = existingEventId ?? (string.IsNullOrWhiteSpace(payload.ExternalEventId) ? $"ev-{++_nextId}" : payload.ExternalEventId);
        var etag = $"ev-etag-{++_nextId}";
        if (PersistUpsertsInRemoteState)
        {
            if (!EventsByCalendar.TryGetValue(externalCalendarId, out var list))
            {
                list = [];
                EventsByCalendar[externalCalendarId] = list;
            }
            var stored = payload with { ExternalEventId = id, ETag = etag };
            var idx = list.FindIndex(e => e.ExternalEventId == id);
            if (idx >= 0)
                list[idx] = stored;
            else
                list.Add(stored);
        }
        if (SimulateAmbiguousTimeoutOnEventUpsert)
        {
            SimulateAmbiguousTimeoutOnEventUpsert = false;
            throw new TimeoutException("Simulated lost event response after server commit.");
        }
        return (id, etag);
    }

    public Task<(string ExternalEventId, string ETag)> UpsertTransferEventAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        string idempotentEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken = default) =>
        UpsertEventAsync(accessToken, externalCalendarId, existingEventId ?? idempotentEventId, payload, cancellationToken);

    public Task DeleteEventAsync(string accessToken, string externalCalendarId, string externalEventId, CancellationToken cancellationToken = default)
    {
        DeletedEventsCount++;
        if (EventsByCalendar.TryGetValue(externalCalendarId, out var events))
            events.RemoveAll(ev => ev.ExternalEventId == externalEventId);
        return Task.CompletedTask;
    }

    public Task DeleteEventIfMatchAsync(string accessToken, string externalCalendarId, string externalEventId, string expectedETag,
        CancellationToken cancellationToken = default)
    {
        ConditionallyDeletedEvents.Add((externalCalendarId, externalEventId, expectedETag));
        return DeleteEventAsync(accessToken, externalCalendarId, externalEventId, cancellationToken);
    }

    public Task<IReadOnlyList<RemoteTaskListInfo>> ListTaskListsAsync(string accessToken, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RemoteTaskListInfo>>([new RemoteTaskListInfo("list-1", "Minhas Tarefas")]);

    public async Task<IReadOnlyList<RemoteTaskPayload>> FetchTasksAsync(string accessToken, string externalTaskListId, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("FetchTasks");
        return Tasks.ToArray();
    }

    public async Task<(string ExternalTaskId, string ETag)> UpsertTaskAsync(string accessToken, string externalTaskListId, string? existingTaskId, RemoteTaskPayload payload, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("UpsertTask");
        UpsertedTasks.Add(payload);
        var id = existingTaskId ?? $"task-{++_nextId}";
        var etag = $"task-etag-{++_taskEtagSeq}";
        var remote = payload with { ExternalTaskId = id, ETag = etag };
        var existing = Tasks.FindIndex(task => task.ExternalTaskId == id);
        if (existing >= 0)
            Tasks[existing] = remote;
        else
            Tasks.Add(remote);
        if (SimulateAmbiguousTimeoutOnTaskUpsert && existingTaskId is null)
        {
            SimulateAmbiguousTimeoutOnTaskUpsert = false;
            throw new TimeoutException("Simulated lost task response after server commit.");
        }
        return (id, etag);
    }

    public async Task DeleteTaskAsync(string accessToken, string externalTaskListId, string externalTaskId, CancellationToken cancellationToken = default)
    {
        if (OnBeforeRemoteCallAsync is not null)
            await OnBeforeRemoteCallAsync("DeleteTask");
        DeletedTasksCount++;
        Tasks.RemoveAll(task => task.ExternalTaskId == externalTaskId);
        if (SimulateAmbiguousTimeoutOnTaskDelete)
        {
            SimulateAmbiguousTimeoutOnTaskDelete = false;
            throw new TimeoutException("Simulated lost task delete response.");
        }
    }
}

[TestClass]
public sealed class GoogleAndMetaTests
{
    private static async Task<(VaultSessionService Session, VaultPaths Paths, FakeTimeProvider Time)> CreateVaultAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_gm_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var res = await session.CreateVaultAsync("SenhaGoogle1", Argon2Parameters.FastForTests);
        Assert.IsTrue(res.IsSuccess, res.ErrorMessage);
        return (session, paths, time);
    }

    private static void Cleanup(VaultSessionService session, VaultPaths paths)
    {
        session.Dispose();
        var root = Directory.GetParent(paths.DataDirectory)?.FullName;
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PublicContactSyncDoesNoRefreshOrHttpWhenContactsAreDisabled()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);
            var connected = await orchestrator.ConnectAccountAsync(["contacts"], enableContacts: false);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;
            var personId = Guid.NewGuid();
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    Id = personId,
                    OwnerAccountId = account.Id,
                    FullName = "Preservar contato",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }

            var report = await orchestrator.SyncContactsForAccountAsync(account.Id, pushPending: true, pullFromGoogle: true);

            Assert.AreEqual(0, report.ContactsPulled);
            Assert.AreEqual(0, report.OutboxProcessed);
            Assert.AreEqual(0, auth.RefreshCallCount, "Disabled contact sync must return before OAuth refresh.");
            Assert.AreEqual(0, sync.FetchedContactTokens.Count, "Disabled contact sync must not call Google APIs.");
            Assert.AreEqual(0, sync.UpsertedContacts.Count);
            using var after = session.CreateDbContext();
            Assert.AreEqual("Preservar contato", (await after.People.SingleAsync(person => person.Id == personId)).FullName);
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public async Task DisabledContactAuditSyncDoesNotRefreshExpiredTokenOrCallGoogle()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);
            var connected = await orchestrator.ConnectAccountAsync(
                ["contacts"], enableContacts: false, enableCalendar: false, enableTasks: false,
                enableMeridianDataBackup: false);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            using (var db = session.CreateDbContext())
            {
                var account = await db.ConnectedAccounts.SingleAsync();
                account.TokenExpiresAtUtc = time.GetUtcNow().AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            var report = await orchestrator.SyncDomainForAccountAsync(connected.Value!.Id, SyncAuditDomainKind.Contact);

            Assert.AreEqual(0, report.ContactsPulled);
            Assert.AreEqual(0, report.OutboxProcessed);
            Assert.AreEqual(0, auth.RefreshCallCount);
            Assert.IsEmpty(sync.FetchedContactTokens);
            Assert.IsEmpty(sync.UpsertedContacts);
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public async Task GoogleContactDeletionRechecksRemoteChangesBeforeConfirmingAndDeleting()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);
            var connected = await orchestrator.ConnectAccountAsync(["contacts"]);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;
            var recordId = Guid.NewGuid();
            var original = new RemoteContactPayload("people/contact-1", "etag-1", "Ana", null, null, null, null, [], [], [], "nota original");
            sync.ContactsByToken["tok-1"] = [original];
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    Id = recordId,
                    OwnerAccountId = account.Id,
                    FullName = original.FullName,
                    Notes = original.Notes,
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow(),
                    Provenances =
                    [
                        new PersonProvenance
                        {
                            SourceKind = ContactSourceKind.GooglePeople,
                            ExternalAccountId = account.Id.ToString(),
                            ExternalRecordId = original.ExternalRecordId,
                            RemoteETag = original.ETag,
                            SyncState = SyncState.Synced,
                            BaseSnapshotJson = ContactAuditSnapshot.FromRemote(original).Serialize(),
                            LastSyncedAtUtc = time.GetUtcNow()
                        }
                    ]
                });
                await db.SaveChangesAsync();
            }

            var initial = await orchestrator.BeginRecordDeletionAsync(TransferRecordKind.Contact, recordId);
            Assert.IsNotNull(initial);
            Assert.IsTrue(initial.NeedsFinalConfirmation, initial.Message);
            Assert.AreEqual(0, sync.DeletedContactsCount);

            var changedRemote = original with { ETag = "etag-2", FullName = "Ana atualizada no Google", Notes = "nova nota remota" };
            sync.ContactsByToken["tok-1"] = [changedRemote];
            var changedReview = await orchestrator.ConfirmRecordDeletionAsync(initial.OperationId, initial.ConfirmationFingerprint);

            Assert.IsNotNull(changedReview);
            Assert.IsTrue(changedReview.NeedsRestoreConfirmation, changedReview.Message);
            Assert.IsTrue(changedReview.Differences.Any(diff => diff.FieldName == "Nome" && diff.RemoteValue == "Ana atualizada no Google"));
            Assert.AreEqual(0, sync.DeletedContactsCount, "A mudança remota deve invalidar a confirmação anterior.");
            using (var db = session.CreateDbContext())
                Assert.AreEqual("Ana", (await db.People.SingleAsync(person => person.Id == recordId)).FullName);

            var restoredReview = await orchestrator.AcceptRemoteVersionForDeletionAsync(
                changedReview.OperationId, changedReview.ConfirmationFingerprint);
            Assert.IsNotNull(restoredReview);
            Assert.IsTrue(restoredReview.NeedsFinalConfirmation, restoredReview.Message);
            using (var db = session.CreateDbContext())
            {
                var person = await db.People.SingleAsync(item => item.Id == recordId);
                Assert.AreEqual("Ana atualizada no Google", person.FullName);
                Assert.AreEqual("nova nota remota", person.Notes);
            }
            Assert.AreEqual(0, sync.DeletedContactsCount, "Restaurar a cópia local ainda exige confirmação final.");

            var completed = await orchestrator.ConfirmRecordDeletionAsync(
                restoredReview.OperationId, restoredReview.ConfirmationFingerprint);
            Assert.IsNotNull(completed);
            Assert.IsTrue(completed.IsComplete, completed.Message);
            Assert.AreEqual(1, sync.DeletedContactsCount);
            using (var db = session.CreateDbContext())
            {
                Assert.IsFalse(await db.People.AnyAsync(person => person.Id == recordId));
                var history = await db.ChangeHistoryEntries.SingleAsync(entry =>
                    entry.RecordId == recordId && entry.ChangeKind == ChangeHistoryKind.Deleted);
                Assert.AreEqual(ChangeHistoryKind.Deleted, history.ChangeKind);
                Assert.AreEqual("Meridian → Google", history.ChangeOrigin);
            }
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public async Task GoogleContactDeletionNetworkFailureKeepsLocalRecordAndQueuesAuditOperation()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort { SimulateUnauthorized = true };
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);
            var connected = await orchestrator.ConnectAccountAsync(["contacts"]);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;
            var recordId = Guid.NewGuid();
            var remote = new RemoteContactPayload("people/contact-2", "etag-1", "Bruna", null, null, null, null, [], [], [], null);
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    Id = recordId,
                    OwnerAccountId = account.Id,
                    FullName = remote.FullName,
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow(),
                    Provenances =
                    [
                        new PersonProvenance
                        {
                            SourceKind = ContactSourceKind.GooglePeople,
                            ExternalAccountId = account.Id.ToString(),
                            ExternalRecordId = remote.ExternalRecordId,
                            RemoteETag = remote.ETag,
                            SyncState = SyncState.Synced,
                            BaseSnapshotJson = ContactAuditSnapshot.FromRemote(remote).Serialize(),
                            LastSyncedAtUtc = time.GetUtcNow()
                        }
                    ]
                });
                await db.SaveChangesAsync();
            }

            var review = await orchestrator.BeginRecordDeletionAsync(TransferRecordKind.Contact, recordId);

            Assert.IsNotNull(review);
            Assert.IsTrue(review.IsPending, review.Message);
            Assert.AreEqual(0, sync.DeletedContactsCount);
            using (var db = session.CreateDbContext())
            {
                Assert.AreEqual("Bruna", (await db.People.SingleAsync(person => person.Id == recordId)).FullName);
                Assert.IsTrue(await db.GoogleRecordDeletionOperations.AnyAsync(operation =>
                    operation.RecordId == recordId && operation.State == GoogleRecordDeletionState.PendingConnectivity));
            }
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public async Task GoogleEventAndTaskDeletionRequireFinalReviewThenRemoveLocallyAndRecordHistory()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), sync, time);
            var connected = await orchestrator.ConnectAccountAsync(
                ["https://www.googleapis.com/auth/calendar", "https://www.googleapis.com/auth/tasks"],
                enableContacts: false, enableMeridianDataBackup: false);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;
            await orchestrator.SyncSingleAccountAsync(account.Id);

            MeridianDesk.Core.Schedule.CalendarSource calendar;
            MeridianDesk.Core.Schedule.TaskListSource taskList;
            using (var db = session.CreateDbContext())
            {
                calendar = await db.CalendarSources.SingleAsync(item => item.ConnectedAccountId == account.Id);
                taskList = await db.TaskListSources.SingleAsync(item => item.ConnectedAccountId == account.Id);
            }
            var eventId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var start = time.GetUtcNow().AddDays(1);
            var remoteEvent = new RemoteEventPayload("event-delete-review", null, "etag-event-review", "Evento para excluir",
                null, null, start, start.AddHours(1), "UTC", false, null, null, false);
            var remoteTask = new RemoteTaskPayload("task-delete-review", "etag-task-review", "Tarefa para excluir",
                null, new DateOnly(2026, 12, 8), false, null);
            using (var db = session.CreateDbContext())
            {
                db.ScheduleEvents.Add(new ScheduleEvent
                {
                    Id = eventId,
                    OwnerAccountId = account.Id,
                    CalendarSourceId = calendar.Id,
                    ExternalEventId = remoteEvent.ExternalEventId,
                    RemoteETag = remoteEvent.ETag,
                    BaseSnapshotJson = EventAuditSnapshot.FromRemote(remoteEvent).Serialize(),
                    Title = remoteEvent.Title,
                    StartAtUtc = remoteEvent.StartAtUtc,
                    EndAtUtc = remoteEvent.EndAtUtc,
                    TimeZoneId = "UTC",
                    SyncState = SyncState.Synced,
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.TodoTasks.Add(new MeridianDesk.Core.Schedule.TodoTask
                {
                    Id = taskId,
                    OwnerAccountId = account.Id,
                    TaskListSourceId = taskList.Id,
                    ExternalTaskId = remoteTask.ExternalTaskId,
                    RemoteETag = remoteTask.ETag,
                    BaseSnapshotJson = TaskAuditSnapshot.FromRemote(remoteTask).Serialize(),
                    Title = remoteTask.Title,
                    DueDate = remoteTask.DueDate,
                    SyncState = SyncState.Synced,
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }
            sync.EventsByCalendar[calendar.ExternalCalendarId] = [remoteEvent];
            sync.Tasks.Add(remoteTask);

            var eventReview = await orchestrator.BeginRecordDeletionAsync(TransferRecordKind.Event, eventId);
            var taskReview = await orchestrator.BeginRecordDeletionAsync(TransferRecordKind.Task, taskId);
            Assert.IsNotNull(eventReview);
            Assert.IsNotNull(taskReview);
            Assert.IsTrue(eventReview.NeedsFinalConfirmation, eventReview.Message);
            Assert.IsTrue(taskReview.NeedsFinalConfirmation, taskReview.Message);
            Assert.AreEqual(0, sync.DeletedEventsCount);
            Assert.AreEqual(0, sync.DeletedTasksCount);

            var deletedEvent = await orchestrator.ConfirmRecordDeletionAsync(eventReview.OperationId, eventReview.ConfirmationFingerprint);
            var deletedTask = await orchestrator.ConfirmRecordDeletionAsync(taskReview.OperationId, taskReview.ConfirmationFingerprint);

            Assert.IsNotNull(deletedEvent);
            Assert.IsTrue(deletedEvent.IsComplete, deletedEvent.Message);
            Assert.IsNotNull(deletedTask);
            Assert.IsTrue(deletedTask.IsComplete, deletedTask.Message);
            Assert.AreEqual(1, sync.DeletedEventsCount);
            Assert.AreEqual((calendar.ExternalCalendarId, remoteEvent.ExternalEventId, remoteEvent.ETag),
                sync.ConditionallyDeletedEvents.Single());
            Assert.AreEqual(1, sync.DeletedTasksCount);
            using (var db = session.CreateDbContext())
            {
                Assert.IsFalse(await db.ScheduleEvents.AnyAsync(item => item.Id == eventId));
                Assert.IsFalse(await db.TodoTasks.AnyAsync(item => item.Id == taskId));
                var history = await db.ChangeHistoryEntries.Where(item => item.RecordId == eventId || item.RecordId == taskId).ToListAsync();
                Assert.HasCount(2, history);
                Assert.IsTrue(history.All(item => item.ChangeKind == ChangeHistoryKind.Deleted));
                Assert.IsTrue(history.All(item => item.ChangeOrigin == "Meridian → Google"));
            }
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public async Task GoogleContactRemovedExternallyIsDeletedLocallyAndRecordedInHistory()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);
            var connected = await orchestrator.ConnectAccountAsync(["contacts"]);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;
            var recordId = Guid.NewGuid();
            var remote = new RemoteContactPayload("people/contact-3", "etag-1", "Caio", null, null, null, null, [], [], [], "preservar histórico");
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    Id = recordId,
                    OwnerAccountId = account.Id,
                    FullName = remote.FullName,
                    Notes = remote.Notes,
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow(),
                    Provenances =
                    [
                        new PersonProvenance
                        {
                            SourceKind = ContactSourceKind.GooglePeople,
                            ExternalAccountId = account.Id.ToString(),
                            ExternalRecordId = remote.ExternalRecordId,
                            RemoteETag = remote.ETag,
                            SyncState = SyncState.Synced,
                            BaseSnapshotJson = ContactAuditSnapshot.FromRemote(remote).Serialize(),
                            LastSyncedAtUtc = time.GetUtcNow()
                        }
                    ]
                });
                await db.SaveChangesAsync();
            }
            sync.ContactsByToken["tok-1"] = [remote with { IsDeleted = true }];

            var report = await orchestrator.SyncContactsForAccountAsync(account.Id, pushPending: false, pullFromGoogle: true);

            Assert.AreEqual(1, report.ContactsPulled);
            using (var db = session.CreateDbContext())
            {
                Assert.IsFalse(await db.People.AnyAsync(person => person.Id == recordId));
                var history = await db.ChangeHistoryEntries.SingleAsync(entry => entry.RecordId == recordId);
                Assert.AreEqual(ChangeHistoryKind.Deleted, history.ChangeKind);
                Assert.AreEqual("Google (removido no Google)", history.ChangeOrigin);
            }
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public async Task GoogleCalendarAndTaskRemovalsAreAppliedLocallyAndRecordedInHistory()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), sync, time);
            var connected = await orchestrator.ConnectAccountAsync(
                ["https://www.googleapis.com/auth/calendar", "https://www.googleapis.com/auth/tasks"],
                enableContacts: false, enableMeridianDataBackup: false);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;

            await orchestrator.SyncSingleAccountAsync(account.Id);

            MeridianDesk.Core.Schedule.CalendarSource calendar;
            MeridianDesk.Core.Schedule.TaskListSource taskList;
            using (var db = session.CreateDbContext())
            {
                calendar = await db.CalendarSources.SingleAsync(item => item.ConnectedAccountId == account.Id);
                taskList = await db.TaskListSources.SingleAsync(item => item.ConnectedAccountId == account.Id);
            }
            var eventId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var remoteEvent = new RemoteEventPayload(
                "event-removed", null, "event-etag-1", "Evento removido", null, null,
                time.GetUtcNow(), time.GetUtcNow().AddHours(1), "UTC", false, null, null, true);
            using (var db = session.CreateDbContext())
            {
                db.ScheduleEvents.Add(new ScheduleEvent
                {
                    Id = eventId,
                    OwnerAccountId = account.Id,
                    CalendarSourceId = calendar.Id,
                    ExternalEventId = remoteEvent.ExternalEventId,
                    RemoteETag = "event-etag-1",
                    Title = remoteEvent.Title,
                    StartAtUtc = remoteEvent.StartAtUtc,
                    EndAtUtc = remoteEvent.EndAtUtc,
                    TimeZoneId = "UTC",
                    SyncState = MeridianDesk.Core.People.SyncState.Synced,
                    UpdatedAtUtc = time.GetUtcNow()
                });
                db.TodoTasks.Add(new MeridianDesk.Core.Schedule.TodoTask
                {
                    Id = taskId,
                    OwnerAccountId = account.Id,
                    TaskListSourceId = taskList.Id,
                    ExternalTaskId = "task-removed",
                    RemoteETag = "task-etag-1",
                    Title = "Tarefa removida",
                    SyncState = MeridianDesk.Core.People.SyncState.Synced,
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }
            sync.EventsByCalendar["primary"] = [remoteEvent];

            await orchestrator.SyncSingleAccountAsync(account.Id);

            using (var db = session.CreateDbContext())
            {
                Assert.IsFalse(await db.ScheduleEvents.AnyAsync(item => item.Id == eventId));
                Assert.IsFalse(await db.TodoTasks.AnyAsync(item => item.Id == taskId));
                var history = await db.ChangeHistoryEntries.Where(item => item.RecordId == eventId || item.RecordId == taskId)
                    .ToListAsync();
                Assert.HasCount(2, history);
                Assert.IsTrue(history.All(item => item.ChangeKind == ChangeHistoryKind.Deleted));
                Assert.IsTrue(history.All(item => item.ChangeOrigin == "Google (removido no Google)"));
            }
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public void MetaExportImporter_ParsesFacebookAndInstagramZipWithIncompatibleSections()
    {
        var tempZip = Path.Combine(Path.GetTempPath(), $"meta_export_{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var fbEntry = zip.CreateEntry("friends/friends.json");
                using (var w = new StreamWriter(fbEntry.Open()))
                {
                    w.Write("""{"friends_v2":[{"name":"Joao Mendes","timestamp":1700000000}]}""");
                }

                var igEntry = zip.CreateEntry("followers/following.json");
                using (var w = new StreamWriter(igEntry.Open()))
                {
                    w.Write("""{"relationships_following":[{"string_list_data":[{"href":"https://instagram.com/clara.lima","value":"clara.lima"}]}]}""");
                }

                var otherEntry = zip.CreateEntry("ads/other.json");
                using (var w = new StreamWriter(otherEntry.Open()))
                {
                    w.Write("""{"unknown_section":[]}""");
                }
            }

            var parsed = MetaExportImporter.ParseFile(tempZip);
            Assert.HasCount(2, parsed.Candidates);
            Assert.HasCount(1, parsed.IncompatibleSections);
            Assert.IsTrue(parsed.RecognizedFields.Contains("Nome"));
        }
        finally
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
        }
    }

    [TestMethod]
    public async Task GoogleSync_Enforces20AccountsLimit_ReferenceMergeFlow_ConflictAndRevoked()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);

            // Connect 20 accounts
            ConnectedAccount? acc1 = null;
            ConnectedAccount? acc2 = null;
            for (var i = 1; i <= 20; i++)
            {
                var conn = await orchestrator.ConnectAccountAsync(["contacts", "calendar", "tasks"]);
                Assert.IsTrue(conn.IsSuccess, conn.ErrorMessage);
                if (i == 1)
                    acc1 = conn.Value;
                if (i == 2)
                    acc2 = conn.Value;
            }

            // 21st account must be rejected
            var acc21 = await orchestrator.ConnectAccountAsync(["contacts"]);
            Assert.IsFalse(acc21.IsSuccess);

            // A single-account sync must never upload records owned by another connected account.
            Guid account2OnlyPersonId;
            await using (var db = session.CreateDbContext())
            {
                var person = new Person
                {
                    OwnerAccountId = acc2!.Id,
                    FullName = "Somente conta dois",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                db.People.Add(person);
                await db.SaveChangesAsync();
                account2OnlyPersonId = person.Id;
            }

            // Reference flow: Merge contact -> save fields & provenance -> push to Google -> verify synced
            Guid localId;
            await using (var db = session.CreateDbContext())
            {
                var p = new Person
                {
                    OwnerAccountId = acc1!.Id,
                    FullName = "Rafael Costa",
                    Notes = "Nota local",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                p.Phones.Add(new PersonPhone { RawNumber = "+5511988881111", NormalizedE164 = "+5511988881111", IsWhatsApp = true });
                db.People.Add(p);
                await db.SaveChangesAsync();
                localId = p.Id;
            }

            var accountContexts = new ContextService(session);
            await accountContexts.SetCurrentAsync(OwnerContext.ForAccount(acc1!.Id));
            var importer = new ContactImportService(session, time, accountContexts);
            var googleCandidate = new ImportedContactCandidate(
                ContactSourceKind.GooglePeople,
                acc1.Id.ToString(),
                "people/c-rafael",
                "etag-1",
                "Rafael Costa",
                "Rafa",
                7, 15, null,
                [("+5511988881111", "Celular")],
                [("rafa@example.com", "Trabalho")],
                [], [], null);

            await importer.MergeIntoExistingAsync(
                localId,
                googleCandidate,
                new ContactMergeRequest(
                    FieldMergeChoice.KeepLocal,
                    FieldMergeChoice.UseImported,
                    FieldMergeChoice.UseImported,
                    new HashSet<string> { "5511988881111" },
                    new HashSet<string> { "rafa@example.com" },
                    new HashSet<string>(),
                    new HashSet<string>(),
                    AppendImportedNotes: false,
                    QueuePushToGoogle: true));

            // A contact from account 1 cannot be merged into an account 2 record, even in Todos.
            Guid account2PersonId;
            await using (var db = session.CreateDbContext())
            {
                var otherAccountPerson = new Person
                {
                    OwnerAccountId = acc2!.Id,
                    FullName = "Privado",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                db.People.Add(otherAccountPerson);
                await db.SaveChangesAsync();
                account2PersonId = otherAccountPerson.Id;
            }
            await accountContexts.SetCurrentAsync(OwnerContext.All);
            await Assert.ThrowsAsync<InvalidOperationException>(() => importer.MergeIntoExistingAsync(
                account2PersonId,
                googleCandidate with { FullName = "Tentativa de mistura" },
                new ContactMergeRequest(
                    FieldMergeChoice.UseImported,
                    FieldMergeChoice.KeepLocal,
                    FieldMergeChoice.KeepLocal,
                    new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(),
                    AppendImportedNotes: false,
                    QueuePushToGoogle: true)));
            await using (var verifyOwnerDb = session.CreateDbContext())
            {
                Assert.AreEqual("Privado", (await verifyOwnerDb.People.SingleAsync(p => p.Id == account2PersonId)).FullName);
                Assert.IsFalse(await verifyOwnerDb.SyncOutboxItems.AnyAsync(o => o.EntityId == account2PersonId));
            }

            var report1 = await orchestrator.SyncSingleAccountAsync(acc1.Id);
            Assert.AreEqual(AccountStatus.Active, report1.Status);
            Assert.AreEqual(1, report1.OutboxProcessed);
            Assert.HasCount(1, sync.UpsertedContacts);
            Assert.AreEqual("Rafael Costa", sync.UpsertedContacts.Single().FullName);

            var report2 = await orchestrator.SyncSingleAccountAsync(acc2!.Id);
            Assert.AreEqual(2, report2.OutboxProcessed);
            Assert.HasCount(3, sync.UpsertedContacts);
            Assert.IsTrue(sync.UpsertedContacts.Any(contact => contact.FullName == "Somente conta dois"));
            Assert.IsTrue(sync.UpsertedContacts.Any(contact => contact.FullName == "Privado"));
            Assert.HasCount(1, sync.UpsertedContacts.Where(contact => contact.FullName == "Rafael Costa"));
            Assert.IsTrue(account2OnlyPersonId != localId);

            await using (var verifyDb = session.CreateDbContext())
            {
                var prov = await verifyDb.PersonProvenances.FirstAsync(pr => pr.PersonId == localId);
                Assert.AreEqual(SyncState.Synced, prov.SyncState);
                Assert.AreEqual("etag-updated-2", prov.RemoteETag);

                // Simulate simultaneous local pending edit + remote mobile change -> preserves local and flags NeedsAttention
                prov.SyncState = SyncState.Pending;
                await verifyDb.SaveChangesAsync();
            }

            Assert.StartsWith(VaultCrypto.SecretCipherPrefix, acc1.EncryptedAccessToken!);
            var acc1PlainToken = session.UnprotectSecret(acc1.EncryptedAccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose)!;
            sync.ContactsByToken[acc1PlainToken] =
            [
                new RemoteContactPayload("people/c-rafael", "etag-mobile-3", "Rafael C. Mobile", null, null, null, null, [], [], [], null)
            ];

            var reportConflict = await orchestrator.SyncSingleAccountAsync(acc1.Id);
            Assert.AreEqual(1, reportConflict.ConflictsFlagged);

            await using (var verifyDb2 = session.CreateDbContext())
            {
                var person = await verifyDb2.People.Include(p => p.Provenances).FirstAsync(p => p.Id == localId);
                Assert.AreEqual("Rafael Costa", person.FullName);
                Assert.AreEqual(SyncState.NeedsAttention, person.Provenances.Single().SyncState);
            }

            // Simulate revoked credentials
            sync.SimulateUnauthorized = true;
            var reportRevoked = await orchestrator.SyncSingleAccountAsync(acc1.Id);
            Assert.AreEqual(AccountStatus.Revoked, reportRevoked.Status);
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task GoogleRestSyncAdapter_UpsertTaskWithDueDate_FormatsIsoUtcWithoutFormatException()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"task-1","etag":"etag-1"}""", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var adapter = new GoogleRestSyncAdapter(http);

        var (id, etag) = await adapter.UpsertTaskAsync(
            "token-1",
            "@default",
            null,
            new RemoteTaskPayload("", "", "Pagar fatura", "Obs", new DateOnly(2026, 12, 2), false, null));

        Assert.AreEqual("task-1", id);
        Assert.AreEqual("etag-1", etag);
        Assert.IsNotNull(capturedBody);
        Assert.Contains("\"due\":\"2026-12-02T00:00:00.000Z\"", capturedBody);
    }

    [TestMethod]
    public async Task GoogleCalendarDeleteSendsIfMatchAndSurfacesPreconditionFailure()
    {
        HttpMethod? capturedMethod = null;
        string? capturedIfMatch = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedMethod = req.Method;
            capturedIfMatch = req.Headers.GetValues("If-Match").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        });
        using var http = new HttpClient(handler);
        var adapter = new GoogleRestSyncAdapter(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            adapter.DeleteEventIfMatchAsync("token", "calendar-1", "event-1", "\"etag-42\""));

        Assert.AreEqual(HttpMethod.Delete, capturedMethod);
        Assert.AreEqual("\"etag-42\"", capturedIfMatch);
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, error.StatusCode);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
