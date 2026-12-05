using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public sealed partial class GoogleSyncOrchestrator
{
    private async Task<bool> ApplyRemoteContactDeletionAsync(
        MeridianDeskDbContext db, ConnectedAccount account,
        IReadOnlyList<RecordTransferOperation> knownTransfers, RemoteContactPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var provenance = await db.PersonProvenances.FirstOrDefaultAsync(item => item.SourceKind == ContactSourceKind.GooglePeople &&
            item.ExternalAccountId == account.Id.ToString() && item.ExternalRecordId == remote.ExternalRecordId, cancellationToken);
        if (provenance is null)
            return false;
        var transfer = knownTransfers.FirstOrDefault(item => item.RecordKind == TransferRecordKind.Contact &&
            item.RecordId == provenance.PersonId && item.SourceAccountId == account.Id &&
            item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled);
        transfer ??= await db.RecordTransferOperations.FirstOrDefaultAsync(item => item.RecordKind == TransferRecordKind.Contact &&
            item.RecordId == provenance.PersonId && item.SourceAccountId == account.Id &&
            item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled, cancellationToken);
        var person = await db.People.Include(item => item.Phones).Include(item => item.Emails).Include(item => item.Addresses)
            .Include(item => item.SocialProfiles).Include(item => item.Provenances)
            .FirstOrDefaultAsync(item => item.Id == provenance.PersonId, cancellationToken);
        if (person is null)
            return false;
        if (transfer is not null)
        {
            transfer.State = TransferOperationState.Conflict;
            transfer.RemoteSourceSnapshotJson = JsonSerializer.Serialize(remote);
            transfer.LastError = "A origem Google foi removida durante a transferência. Resolva esta operação na Auditoria; o registro local foi preservado.";
            transfer.UpdatedAtUtc = now;
            provenance.SyncState = SyncState.NeedsAttention;
            provenance.ConflictSummary = transfer.LastError;
            return true;
        }

        var pendingDeletion = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item =>
            item.RecordKind == TransferRecordKind.Contact && item.RecordId == person.Id &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
        await RecordGoogleOriginDeletionAsync(db, account.Id, TransferRecordKind.Contact, person.Id, JsonSerializer.Serialize(person),
            pendingDeletion, now, cancellationToken);
        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Birthday && item.SourceEntityId == person.Id).ToListAsync(cancellationToken);
        db.AlertItems.RemoveRange(alerts);
        db.People.Remove(person);
        return false;
    }

    private async Task<bool> ApplyRemoteEventDeletionAsync(
        MeridianDeskDbContext db, ConnectedAccount account, CalendarSource calendar,
        IReadOnlyList<RecordTransferOperation> transfers, RemoteEventPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var transfer = transfers.FirstOrDefault(operation => operation.RecordKind == TransferRecordKind.Event &&
            operation.SourceAccountId == account.Id && IsActiveTransfer(operation.State) &&
            TryDeserializeTransferSnapshot<ScheduleEvent>(operation.SnapshotJson) is { } sourceSnapshot &&
            sourceSnapshot.CalendarSourceId == calendar.Id && sourceSnapshot.ExternalEventId == remote.ExternalEventId);
        var ev = transfer is null
            ? await db.ScheduleEvents.FirstOrDefaultAsync(item => item.CalendarSourceId == calendar.Id &&
                item.ExternalEventId == remote.ExternalEventId, cancellationToken)
            : await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == transfer.RecordId, cancellationToken);
        if (ev is null)
            return false;
        transfer ??= transfers.FirstOrDefault(item => item.RecordKind == TransferRecordKind.Event && item.RecordId == ev.Id &&
            item.SourceAccountId == account.Id && IsActiveTransfer(item.State));
        if (transfer is not null)
        {
            transfer.State = TransferOperationState.Conflict;
            transfer.RemoteSourceSnapshotJson = JsonSerializer.Serialize(remote);
            transfer.LastError = "A origem Google foi removida durante a transferência. Resolva esta operação na Auditoria; o registro local foi preservado.";
            transfer.UpdatedAtUtc = now;
            ev.SyncState = SyncState.NeedsAttention;
            ev.ConflictSummary = transfer.LastError;
            return true;
        }
        var pendingDeletion = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item =>
            item.RecordKind == TransferRecordKind.Event && item.RecordId == ev.Id &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
        await RecordGoogleOriginDeletionAsync(db, account.Id, TransferRecordKind.Event, ev.Id, JsonSerializer.Serialize(ev),
            pendingDeletion, now, cancellationToken);
        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Event && item.SourceEntityId == ev.Id).ToListAsync(cancellationToken);
        db.AlertItems.RemoveRange(alerts);
        db.ScheduleEvents.Remove(ev);
        return false;
    }

    private async Task<bool> ApplyRemoteTaskDeletionAsync(
        MeridianDeskDbContext db, ConnectedAccount account, TaskListSource list,
        IReadOnlyList<RecordTransferOperation> transfers, TodoTask task, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var transfer = transfers.FirstOrDefault(item => item.RecordKind == TransferRecordKind.Task && item.RecordId == task.Id &&
            item.SourceAccountId == account.Id && item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled);
        if (transfer is not null)
        {
            transfer.State = TransferOperationState.Conflict;
            transfer.RemoteSourceSnapshotJson = "{\"deleted\":true}";
            transfer.LastError = "A origem Google foi removida durante a transferência. Resolva esta operação na Auditoria; o registro local foi preservado.";
            transfer.UpdatedAtUtc = now;
            task.SyncState = SyncState.NeedsAttention;
            task.ConflictSummary = transfer.LastError;
            return true;
        }
        var pendingDeletion = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item =>
            item.RecordKind == TransferRecordKind.Task && item.RecordId == task.Id &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
        await RecordGoogleOriginDeletionAsync(db, account.Id, TransferRecordKind.Task, task.Id, JsonSerializer.Serialize(task),
            pendingDeletion, now, cancellationToken);
        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Task && item.SourceEntityId == task.Id).ToListAsync(cancellationToken);
        db.AlertItems.RemoveRange(alerts);
        db.TodoTasks.Remove(task);
        return false;
    }

    private static T? TryDeserializeTransferSnapshot<T>(string snapshotJson) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(snapshotJson, TransferSnapshotJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RecordGoogleOriginDeletionAsync(
        MeridianDeskDbContext db, Guid accountId, TransferRecordKind kind, Guid recordId, string snapshot,
        GoogleRecordDeletionOperation? operation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        db.ChangeHistoryEntries.Add(new ChangeHistoryEntry
        {
            OwnerAccountId = accountId,
            RecordKind = kind,
            RecordId = recordId,
            ChangeKind = ChangeHistoryKind.Deleted,
            ChangeOrigin = operation is null ? "Google (removido no Google)" : "Google (solicitação confirmada pela sincronização)",
            SnapshotJson = snapshot,
            OccurredAtUtc = now,
            ExpiresAtUtc = now.AddMonths(1)
        });
        if (operation is not null)
        {
            operation.State = GoogleRecordDeletionState.Completed;
            operation.CompletedAtUtc = now;
            operation.UpdatedAtUtc = now;
            operation.LastError = null;
        }
        var pendingOutbox = await db.SyncOutboxItems.Where(item => item.EntityId == recordId && item.ConnectedAccountId == accountId &&
            (item.OperationKind == OutboxOperationKind.DeleteEvent || item.OperationKind == OutboxOperationKind.DeleteTask)).ToListAsync(cancellationToken);
        db.SyncOutboxItems.RemoveRange(pendingOutbox);
    }

    private static async Task<bool> ReconcileRemoteContactAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        RemoteContactPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accIdStr = account.Id.ToString();
        var prov = await db.PersonProvenances.FirstOrDefaultAsync(
            p => p.SourceKind == ContactSourceKind.GooglePeople &&
                 p.ExternalAccountId == accIdStr &&
                 p.ExternalRecordId == remote.ExternalRecordId,
            cancellationToken);

        var remoteSnap = ContactAuditSnapshot.FromRemote(remote);

        if (prov is null)
        {
            var newPerson = new Person
            {
                OwnerAccountId = account.Id,
                FullName = string.IsNullOrWhiteSpace(remote.FullName) ? "Sem nome" : remote.FullName,
                Nickname = remote.Nickname,
                BirthdayMonth = remote.BirthdayMonth,
                BirthdayDay = remote.BirthdayDay,
                BirthdayYear = remote.BirthdayYear,
                Notes = remote.Notes,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            foreach (var (num, label) in remote.Phones)
            {
                var (norm, fix) = PhoneNormalizer.Normalize(num);
                newPerson.Phones.Add(new PersonPhone
                {
                    PersonId = newPerson.Id,
                    RawNumber = num,
                    NormalizedE164 = norm,
                    Label = label,
                    IsWhatsApp = string.Equals(label, "Celular", StringComparison.OrdinalIgnoreCase),
                    NeedsRegionCorrection = fix
                });
            }
            foreach (var (email, label) in remote.Emails)
            {
                newPerson.Emails.Add(new PersonEmail
                {
                    PersonId = newPerson.Id,
                    Email = email,
                    NormalizedEmail = PhoneNormalizer.NormalizeEmail(email),
                    Label = label
                });
            }
            foreach (var (addr, label) in remote.Addresses)
            {
                newPerson.Addresses.Add(new PersonAddress { PersonId = newPerson.Id, AddressText = addr, Label = label });
            }
            newPerson.Provenances.Add(new PersonProvenance
            {
                PersonId = newPerson.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = accIdStr,
                ExternalRecordId = remote.ExternalRecordId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                SyncState = SyncState.Synced,
                LastSyncedAtUtc = now
            });
            db.People.Add(newPerson);
            return false;
        }

        var person = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .FirstAsync(p => p.Id == prov.PersonId, cancellationToken);

        // Simultaneous local edit + remote cloud change (Git-style 3-way conflict)
        if (prov.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = ContactAuditSnapshot.FromPerson(person);
            var diffs = ContactAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                prov.RemoteETag = remote.ETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictSnapshotJson = null;
                prov.RemoteConflictETag = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Synced;
                prov.LastSyncedAtUtc = now;
                return false;
            }

            prov.SyncState = SyncState.NeedsAttention;
            prov.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            prov.RemoteConflictETag = remote.ETag;
            prov.ConflictSummary = $"Alteração simultânea no Google ({remote.FullName}). Edição local preservada.";
            return true;
        }

        if (prov.SyncState == SyncState.Synced && !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyContactSnapshotToPerson(person, remoteSnap, now);
            prov.RemoteETag = remote.ETag;
            prov.BaseSnapshotJson = remoteSnap.Serialize();
            prov.LastSyncedAtUtc = now;
        }
        else if (prov.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(prov.BaseSnapshotJson))
        {
            prov.BaseSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize();
        }

        return false;
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredContactPullAsync(
        MeridianDeskDbContext db, ConnectedAccount account,
        IReadOnlyList<RecordTransferOperation> operations, RemoteContactPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var candidates = operations.Where(o => o.RecordKind == TransferRecordKind.Contact && o.SourceAccountId == account.Id && IsActiveTransfer(o.State)).ToList();
        if (candidates.Count == 0)
            return (false, false);
        var provenance = await db.PersonProvenances.FirstOrDefaultAsync(p => p.SourceKind == ContactSourceKind.GooglePeople &&
            p.ExternalAccountId == account.Id.ToString() && p.ExternalRecordId == remote.ExternalRecordId, cancellationToken);
        var operation = provenance is null ? null : candidates.FirstOrDefault(o => o.RecordId == provenance.PersonId);
        if (operation is null)
            return (false, false);
        return await FlagTransferSourceChangeAsync(db, operation, provenance!.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredEventPullAsync(
        MeridianDeskDbContext db, ConnectedAccount account, CalendarSource calendar,
        IReadOnlyList<RecordTransferOperation> operations, RemoteEventPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var operation = operations.FirstOrDefault(candidate => candidate.RecordKind == TransferRecordKind.Event &&
            candidate.SourceAccountId == account.Id && IsActiveTransfer(candidate.State) &&
            TryDeserializeTransferSnapshot<ScheduleEvent>(candidate.SnapshotJson) is { } sourceSnapshot &&
            sourceSnapshot.CalendarSourceId == calendar.Id && sourceSnapshot.ExternalEventId == remote.ExternalEventId);
        if (operation is null)
            return (false, false);
        var sourceSnapshotForVersion = TryDeserializeTransferSnapshot<ScheduleEvent>(operation.SnapshotJson);
        return await FlagTransferSourceChangeAsync(db, operation, sourceSnapshotForVersion?.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredTaskPullAsync(
        MeridianDeskDbContext db, ConnectedAccount account, TaskListSource list,
        IReadOnlyList<RecordTransferOperation> operations, RemoteTaskPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var operation = operations.FirstOrDefault(candidate => candidate.RecordKind == TransferRecordKind.Task &&
            candidate.SourceAccountId == account.Id && IsActiveTransfer(candidate.State) &&
            TryDeserializeTransferSnapshot<TodoTask>(candidate.SnapshotJson) is { } sourceSnapshot &&
            sourceSnapshot.TaskListSourceId == list.Id && sourceSnapshot.ExternalTaskId == remote.ExternalTaskId);
        if (operation is null)
            return (false, false);
        var sourceSnapshotForVersion = TryDeserializeTransferSnapshot<TodoTask>(operation.SnapshotJson);
        return await FlagTransferSourceChangeAsync(db, operation, sourceSnapshotForVersion?.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static bool IsActiveTransfer(TransferOperationState state) =>
        state is TransferOperationState.Deferred or TransferOperationState.Validating or TransferOperationState.ReadyToApply or TransferOperationState.DestinationApplied or TransferOperationState.Conflict;

    private static async Task<(bool Handled, bool Conflict)> FlagTransferSourceChangeAsync(
        MeridianDeskDbContext db, RecordTransferOperation operation, string? baselineVersion, string remoteVersion,
        string remoteSnapshotJson, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expectedVersion = operation.SourceRemoteVersion ?? baselineVersion;
        var changed = !string.IsNullOrWhiteSpace(expectedVersion) &&
            !string.Equals(expectedVersion, remoteVersion, StringComparison.Ordinal);
        if (changed)
        {
            operation.State = TransferOperationState.Conflict;
            operation.RemoteSourceSnapshotJson = remoteSnapshotJson;
            operation.LastError = "A origem Google mudou durante a transferência. O pull foi retido; audite a origem antes de continuar.";
            operation.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        // While transfer owns the source identity, never reconcile the same remote item into
        // the local draft. A changed ETag remains available in the journal for audit.
        return (true, changed);
    }

    private static async Task<bool> ReconcileRemoteEventAsync(
        MeridianDeskDbContext db,
        CalendarSource cal,
        RemoteEventPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ev = await db.ScheduleEvents.FirstOrDefaultAsync(
            e => e.CalendarSourceId == cal.Id && e.ExternalEventId == remote.ExternalEventId,
            cancellationToken);

        var remoteSnap = EventAuditSnapshot.FromRemote(remote);

        if (ev is null)
        {
            db.ScheduleEvents.Add(new ScheduleEvent
            {
                OwnerAccountId = cal.ConnectedAccountId,
                CalendarSourceId = cal.Id,
                ExternalEventId = remote.ExternalEventId,
                RecurringEventId = remote.RecurringEventId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                Title = remote.Title,
                Description = remote.Description,
                Location = remote.Location,
                StartAtUtc = remote.StartAtUtc,
                EndAtUtc = remote.EndAtUtc,
                TimeZoneId = remote.TimeZoneId,
                IsAllDay = remote.IsAllDay,
                AllDayStartDate = remote.AllDayStartDate,
                AllDayEndDate = remote.AllDayEndDate,
                IsCancelled = remote.IsCancelled,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (ev.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = EventAuditSnapshot.FromEntity(ev);
            var diffs = EventAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                ev.RemoteETag = remote.ETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictSnapshotJson = null;
                ev.RemoteConflictETag = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Synced;
                return false;
            }

            ev.SyncState = SyncState.NeedsAttention;
            ev.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            ev.RemoteConflictETag = remote.ETag;
            ev.ConflictSummary = "Compromisso alterado localmente e no Google Calendar. Edição local preservada.";
            return true;
        }

        if (ev.SyncState == SyncState.Synced && !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyEventSnapshot(ev, remoteSnap, now);
            ev.RemoteETag = remote.ETag;
            ev.BaseSnapshotJson = remoteSnap.Serialize();
        }
        else if (ev.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(ev.BaseSnapshotJson))
        {
            ev.BaseSnapshotJson = EventAuditSnapshot.FromEntity(ev).Serialize();
        }

        return false;
    }

    private static async Task<bool> ReconcileRemoteTaskAsync(
        MeridianDeskDbContext db,
        TaskListSource list,
        RemoteTaskPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(
            t => t.TaskListSourceId == list.Id && t.ExternalTaskId == remote.ExternalTaskId,
            cancellationToken);

        var remoteSnap = TaskAuditSnapshot.FromRemote(remote);

        if (task is null)
        {
            db.TodoTasks.Add(new TodoTask
            {
                OwnerAccountId = list.ConnectedAccountId,
                TaskListSourceId = list.Id,
                ExternalTaskId = remote.ExternalTaskId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                ListName = list.Name,
                Title = remote.Title,
                Notes = remote.Notes,
                DueDate = remote.DueDate,
                IsCompleted = remote.IsCompleted,
                CompletedAtUtc = remote.CompletedAtUtc,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (task.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = TaskAuditSnapshot.FromEntity(task);
            var diffs = TaskAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                task.RemoteETag = remote.ETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictSnapshotJson = null;
                task.RemoteConflictETag = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Synced;
                return false;
            }

            task.SyncState = SyncState.NeedsAttention;
            task.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            task.RemoteConflictETag = remote.ETag;
            task.ConflictSummary = "Tarefa alterada localmente e no Google Tasks. Edição local preservada.";
            return true;
        }

        if (task.SyncState == SyncState.Synced && !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyTaskSnapshot(task, remoteSnap, now);
            task.RemoteETag = remote.ETag;
            task.BaseSnapshotJson = remoteSnap.Serialize();
        }
        else if (task.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(task.BaseSnapshotJson))
        {
            task.BaseSnapshotJson = TaskAuditSnapshot.FromEntity(task).Serialize();
        }

        return false;
    }

    private static void ApplyContactSnapshotToPerson(Person person, ContactAuditSnapshot snap, DateTimeOffset now)
    {
        person.FullName = string.IsNullOrWhiteSpace(snap.FullName) ? person.FullName : snap.FullName;
        person.Nickname = snap.Nickname;
        person.BirthdayMonth = snap.BirthdayMonth;
        person.BirthdayDay = snap.BirthdayDay;
        person.BirthdayYear = snap.BirthdayYear;
        person.Notes = snap.Notes;

        person.Phones.Clear();
        foreach (var p in snap.Phones)
        {
            var (norm, fix) = PhoneNormalizer.Normalize(p.Value);
            person.Phones.Add(new PersonPhone
            {
                PersonId = person.Id,
                RawNumber = p.Value,
                NormalizedE164 = norm,
                Label = p.Label,
                IsWhatsApp = string.Equals(p.Label, "Celular", StringComparison.OrdinalIgnoreCase),
                NeedsRegionCorrection = fix
            });
        }

        person.Emails.Clear();
        foreach (var e in snap.Emails)
        {
            person.Emails.Add(new PersonEmail
            {
                PersonId = person.Id,
                Email = e.Value,
                NormalizedEmail = PhoneNormalizer.NormalizeEmail(e.Value),
                Label = e.Label
            });
        }

        person.Addresses.Clear();
        foreach (var a in snap.Addresses)
        {
            person.Addresses.Add(new PersonAddress
            {
                PersonId = person.Id,
                AddressText = a.Value,
                Label = a.Label
            });
        }

        person.UpdatedAtUtc = now;
    }

    private static void ApplyEventSnapshot(ScheduleEvent ev, EventAuditSnapshot snap, DateTimeOffset now)
    {
        ev.Title = snap.Title;
        ev.Description = snap.Description;
        ev.Location = snap.Location;
        ev.StartAtUtc = snap.StartAtUtc;
        ev.EndAtUtc = snap.EndAtUtc;
        ev.TimeZoneId = snap.TimeZoneId;
        ev.IsAllDay = snap.IsAllDay;
        ev.AllDayStartDate = snap.AllDayStartDate;
        ev.AllDayEndDate = snap.AllDayEndDate;
        ev.IsCancelled = snap.IsCancelled;
        ev.UpdatedAtUtc = now;
    }

    private static void ApplyTaskSnapshot(TodoTask task, TaskAuditSnapshot snap, DateTimeOffset now)
    {
        task.Title = snap.Title;
        task.Notes = snap.Notes;
        task.DueDate = snap.DueDate;
        task.IsCompleted = snap.IsCompleted;
        task.CompletedAtUtc = snap.IsCompleted ? (task.CompletedAtUtc ?? now) : null;
        task.UpdatedAtUtc = now;
    }

    private static string? TryExtractTitleFromDeleteJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Title", out var t))
            {
                return t.GetString();
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }
}
