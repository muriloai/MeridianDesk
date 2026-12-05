using System.Text.Json;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Remote executor for Google-native contacts, events and tasks.
/// </summary>
public sealed class GoogleRecordTransferPort(
    IVaultSession vaultSession,
    IGoogleSyncPort syncPort,
    GoogleAccountAccessTokenProvider tokenProvider,
    IGooglePrivateVaultTransferPort privateVaultTransferPort) : IGoogleRecordTransferPort
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string TransferMarkerKey = "meridianTransferId";

    public async Task<GoogleTransferValidation> ReceiveAndValidateAsync(
        RecordTransferOperation operation,
        string originalRecordJson,
        string destinationRecordJson,
        bool proceedDespitePossibleDuplicate,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var source = operation.SourceAccountId is Guid sourceId
            ? await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == sourceId, cancellationToken)
            : null;
        var destination = operation.DestinationAccountId is Guid destinationId
            ? await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == destinationId, cancellationToken)
            : null;

        if (operation.SourceAccountId is not null && source is null)
            return new(false, false, false, "A conta de origem foi removida; reconecte-a para validar a transferência.");
        if (operation.DestinationAccountId is not null && destination is null)
            return new(false, false, false, "A conta de destino não está conectada.");
        if (source?.Status != null && source.Status != AccountStatus.Active)
            return new(false, false, false, "A conta de origem não está disponível para validar a transferência.");
        if (destination?.Status != null && destination.Status != AccountStatus.Active)
            return new(false, false, false, "A conta de destino não está disponível para transferir.");
        if (source is not null && destination is not null &&
            string.Equals(source.ExternalAccountId, destination.ExternalAccountId, StringComparison.Ordinal))
            return new(false, false, false, "Origem e destino apontam para a mesma identidade Google. Nenhum recurso será removido.");
        var privateKind = operation.RecordKind is TransferRecordKind.Note or TransferRecordKind.Subscription or TransferRecordKind.Finance;
        if (!privateKind && source is not null && !IsEnabled(source, operation.RecordKind))
            return new(false, false, false, "A sincronização deste serviço está desabilitada na conta de origem.");
        if (!privateKind && destination is not null && !IsEnabled(destination, operation.RecordKind))
            return new(false, false, false, "A sincronização deste serviço está desabilitada na conta de destino.");

        if (operation.RecordKind is TransferRecordKind.Note or TransferRecordKind.Subscription or TransferRecordKind.Finance)
        {
            var sourceBundle = operation.SourceBundleJson ?? "{}";
            var destinationBundle = await BuildPrivateBundleAsync(operation, destinationRecordJson, cancellationToken);
            var sourceDomainEnabled = source is not null && IsPrivateDomainEnabled(source, operation.RecordKind);
            var destinationDomainEnabled = destination is not null && IsPrivateDomainEnabled(destination, operation.RecordKind);
            if (destination is not null && !destinationDomainEnabled)
                return new(false, false, false, "A cópia deste domínio está desabilitada no destino. A conclusão online foi bloqueada; a transferência pode continuar pendente no cofre local.");
            if (source is not null && !sourceDomainEnabled &&
                !await IsPrivateSourceAbsentFromKnownRemoteSnapshotAsync(source.Id, sourceBundle, cancellationToken))
                return new(false, false, false, "A origem tem uma cópia privada conhecida, mas a sincronização deste domínio está desabilitada. Habilite-a para transferir e remover a cópia remota com segurança.");
            var sourceForArchive = sourceDomainEnabled ? source : null;
            var destinationForArchive = destinationDomainEnabled ? destination : null;
            var sourceTokenForArchive = sourceForArchive is null ? null : await GetTokenAsync(sourceForArchive, cancellationToken);
            var destinationTokenForArchive = destinationForArchive is null ? null : await GetTokenAsync(destinationForArchive, cancellationToken);
            if (sourceBundle == "{}")
                sourceBundle = destinationBundle;
            return await privateVaultTransferPort.ValidateTransferBundleAsync(
                sourceForArchive, sourceTokenForArchive, destinationForArchive, destinationTokenForArchive,
                operation, sourceBundle, destinationBundle, cancellationToken);
        }

        if (operation.RecordKind is not (TransferRecordKind.Contact or TransferRecordKind.Event or TransferRecordKind.Task))
            return new(false, false, false, "Tipo de registro não suportado por este executor.");

        var sourceToken = source is null ? null : await GetTokenAsync(source, cancellationToken);
        var destinationToken = destination is null ? null : await GetTokenAsync(destination, cancellationToken);
        if (operation.RecordKind == TransferRecordKind.Contact && destination is not null)
        {
            var person = JsonSerializer.Deserialize<Person>(destinationRecordJson, JsonOptions);
            if (person?.SocialProfiles.Count > 0)
                return new(false, false, false, "Este contato tem perfis sociais que o adaptador Google não preserva; a transferência foi bloqueada antes de qualquer alteração.");
        }
        if (operation.RecordKind == TransferRecordKind.Task && destination is not null)
        {
            var task = JsonSerializer.Deserialize<TodoTask>(destinationRecordJson, JsonOptions);
            if (task is not null)
            {
                var unsupportedFields = new List<string>();
                if (task.LocalReminderTime.HasValue)
                    unsupportedFields.Add("lembrete local");
                if (task.IsStarred)
                    unsupportedFields.Add("destaque (estrela)");
                if (task.Recurrence != TaskRecurrenceKind.None)
                    unsupportedFields.Add("recorrência");
                if (!string.IsNullOrWhiteSpace(task.SubtasksJson))
                    unsupportedFields.Add("subtarefas");
                if (unsupportedFields.Count > 0)
                    return new(false, false, false,
                        $"Transferência para o Google Tasks bloqueada: a tarefa possui campos exclusivos do Meridian ({string.Join(", ", unsupportedFields)}) que o Google Tasks não preserva. " +
                        "Alternativas: remova esses campos antes de enviar para o Google, ou mantenha a tarefa no contexto Local / cancele a transferência.");
            }
        }
        if (operation.RecordKind == TransferRecordKind.Event && operation.SourceAccountId is not null && operation.DestinationAccountId is not null)
        {
            using var calendarDb = vaultSession.CreateDbContext();
            var sourceEvent = JsonSerializer.Deserialize<ScheduleEvent>(originalRecordJson, JsonOptions);
            var sourceCalendar = sourceEvent?.CalendarSourceId is Guid sourceCalendarId
                ? await calendarDb.CalendarSources.FirstOrDefaultAsync(c => c.Id == sourceCalendarId, cancellationToken) : null;
            var destinationCalendar = operation.DestinationContainerId is Guid destinationCalendarId
                ? await calendarDb.CalendarSources.FirstOrDefaultAsync(c => c.Id == destinationCalendarId, cancellationToken) : null;
            if (sourceCalendar is not null && destinationCalendar is not null &&
                string.Equals(sourceCalendar.ExternalCalendarId, destinationCalendar.ExternalCalendarId, StringComparison.Ordinal))
                return new(false, false, false, "Origem e destino apontam para a mesma agenda compartilhada. A exclusão poderia remover também o evento visível no destino.");
        }
        if (operation.RecordKind == TransferRecordKind.Task && operation.SourceAccountId is not null && operation.DestinationAccountId is not null)
        {
            using var listDb = vaultSession.CreateDbContext();
            var sourceTask = JsonSerializer.Deserialize<TodoTask>(originalRecordJson, JsonOptions);
            var sourceList = sourceTask?.TaskListSourceId is Guid sourceListId
                ? await listDb.TaskListSources.FirstOrDefaultAsync(l => l.Id == sourceListId, cancellationToken) : null;
            var destinationList = operation.DestinationContainerId is Guid destinationListId
                ? await listDb.TaskListSources.FirstOrDefaultAsync(l => l.Id == destinationListId, cancellationToken) : null;
            if (sourceList is not null && destinationList is not null &&
                string.Equals(sourceList.ExternalTaskListId, destinationList.ExternalTaskListId, StringComparison.Ordinal))
                return new(false, false, false, "Origem e destino apontam para a mesma lista compartilhada. A exclusão poderia remover também a tarefa visível no destino.");
        }
        var sourceVersion = await ValidateSourceAsync(operation, source, sourceToken, originalRecordJson, cancellationToken);
        if (sourceVersion.Changed)
            return new(false, true, false, "A versão original mudou no Google. Resolva a sincronização de entrada na Auditoria antes de continuar.", sourceVersion.Version);
        var candidates = destination is null
            ? Array.Empty<string>()
            : await FindDestinationCandidatesAsync(operation, destination, destinationToken!, destinationRecordJson, cancellationToken);
        var markerMatch = candidates.Any(c => c.StartsWith("marker:", StringComparison.Ordinal));
        var possible = candidates.Length > 0 && !markerMatch;
        if (possible && !proceedDespitePossibleDuplicate)
            return new(true, false, true, "Há possíveis registros semelhantes no destino. Revise antes de prosseguir.", sourceVersion.Version, candidates);
        return new(true, false, false, null, sourceVersion.Version, candidates);
    }

    public async Task<GoogleTransferApplyResult> ApplyDestinationAsync(
        RecordTransferOperation operation,
        string destinationRecordJson,
        CancellationToken cancellationToken = default)
    {
        // A local owner is already durably represented by the encrypted vault row. It has no
        // remote object to create; the source deletion is still ordered after this checkpoint.
        if (operation.RecordKind is TransferRecordKind.Note or TransferRecordKind.Subscription or TransferRecordKind.Finance)
        {
            if (operation.DestinationAccountId is not Guid privateDestinationId)
                return new(null, null);
            using var privateDb = vaultSession.CreateDbContext();
            var privateDestination = await privateDb.ConnectedAccounts.FirstAsync(a => a.Id == privateDestinationId, cancellationToken);
            if (!IsPrivateDomainEnabled(privateDestination, operation.RecordKind))
                throw new InvalidOperationException("A cópia deste domínio está desabilitada no destino; não é seguro concluir online sem publicar o registro.");
            var privateToken = await GetTokenAsync(privateDestination, cancellationToken);
            var bundle = await BuildPrivateBundleAsync(operation, destinationRecordJson, cancellationToken);
            var commit = await privateVaultTransferPort.UpsertTransferBundleAsync(privateDestination, privateToken, operation, bundle, cancellationToken);
            return new(commit.CommitId, commit.CommittedAtUtc.ToString("O"));
        }
        if (operation.DestinationAccountId is null)
            return new(null, null);

        using var db = vaultSession.CreateDbContext();
        var destination = await db.ConnectedAccounts.FirstAsync(a => a.Id == operation.DestinationAccountId, cancellationToken);
        var token = await GetTokenAsync(destination, cancellationToken);
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var person = JsonSerializer.Deserialize<Person>(destinationRecordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de contato inválido.");
                    var contacts = await syncPort.FetchContactsAsync(token, null, cancellationToken);
                    var marker = operation.IdempotencyKey.ToString("N");
                    var marked = contacts.Items.FirstOrDefault(c => c.ClientData?.Any(x => x.Key == TransferMarkerKey && x.Value == marker) == true);
                    if (marked is not null)
                    {
                        var updated = await syncPort.UpsertContactAsync(token, marked.ExternalRecordId, marked.ETag, ToRemoteContact(person, marker), cancellationToken);
                        return new(updated.ExternalRecordId, updated.ETag);
                    }
                    if (operation.DestinationRemoteRecordId is not null)
                    {
                        var existing = contacts.Items.FirstOrDefault(c => c.ExternalRecordId == operation.DestinationRemoteRecordId);
                        if (existing is not null)
                        {
                            var updated = await syncPort.UpsertContactAsync(token, existing.ExternalRecordId, existing.ETag, ToRemoteContact(person, marker), cancellationToken);
                            return new(updated.ExternalRecordId, updated.ETag);
                        }
                    }
                    if (operation.DestinationApplyAttemptedAtUtc is not null)
                        throw new InvalidOperationException("O resultado da criação do contato é ambíguo. Nenhuma nova criação foi enviada; revise os candidatos na Auditoria.");

                    var payload = ToRemoteContact(person, marker);
                    var created = await syncPort.UpsertContactAsync(token, null, null, payload, cancellationToken);
                    return new(created.ExternalRecordId, created.ETag);
                }
            case TransferRecordKind.Event:
                {
                    var ev = JsonSerializer.Deserialize<ScheduleEvent>(destinationRecordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de evento inválido.");
                    if (ev.RecurringEventId is not null)
                        throw new InvalidOperationException("Eventos recorrentes não podem ser transferidos nesta versão.");
                    var calendar = await db.CalendarSources.FirstAsync(c => c.Id == operation.DestinationContainerId, cancellationToken);
                    var deterministicId = operation.IdempotencyKey.ToString("N");
                    var existingEvent = (await syncPort.FetchEventsAsync(token, calendar.ExternalCalendarId, null, cancellationToken)).Items
                        .FirstOrDefault(item => item.ExternalEventId == deterministicId);
                    var created = await syncPort.UpsertTransferEventAsync(token, calendar.ExternalCalendarId,
                        existingEvent?.ExternalEventId ?? operation.DestinationRemoteRecordId,
                        deterministicId, ToRemoteEvent(ev), cancellationToken);
                    return new(created.ExternalEventId, created.ETag);
                }
            case TransferRecordKind.Task:
                {
                    var task = JsonSerializer.Deserialize<TodoTask>(destinationRecordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de tarefa inválido.");
                    var list = await db.TaskListSources.FirstAsync(l => l.Id == operation.DestinationContainerId, cancellationToken);
                    var tasks = await syncPort.FetchTasksAsync(token, list.ExternalTaskListId, cancellationToken);
                    var markerId = operation.DestinationRemoteRecordId;
                    if (markerId is not null)
                    {
                        var existing = tasks.FirstOrDefault(t => t.ExternalTaskId == markerId);
                        if (existing is not null)
                        {
                            var updated = await syncPort.UpsertTaskAsync(token, list.ExternalTaskListId, existing.ExternalTaskId, ToRemoteTask(task), cancellationToken);
                            return new(updated.ExternalTaskId, updated.ETag);
                        }
                    }
                    if (operation.DestinationApplyAttemptedAtUtc is not null)
                        throw new InvalidOperationException("O resultado da criação da tarefa é ambíguo. Nenhuma nova criação foi enviada; revise os candidatos na Auditoria.");
                    var created = await syncPort.UpsertTaskAsync(token, list.ExternalTaskListId, null, ToRemoteTask(task), cancellationToken);
                    return new(created.ExternalTaskId, created.ETag);
                }
            default:
                throw new NotSupportedException("Tipo de registro não é nativo do Google.");
        }
    }

    public async Task DeleteOriginAsync(RecordTransferOperation operation, string originalRecordJson, CancellationToken cancellationToken = default)
    {
        if (operation.RecordKind is TransferRecordKind.Note or TransferRecordKind.Subscription or TransferRecordKind.Finance)
        {
            var sourceBundle = operation.SourceBundleJson;
            if (operation.SourceAccountId is not Guid privateSourceId || string.IsNullOrWhiteSpace(sourceBundle))
                return;
            using var privateDb = vaultSession.CreateDbContext();
            var privateSource = await privateDb.ConnectedAccounts.FirstAsync(a => a.Id == privateSourceId, cancellationToken);
            if (!IsPrivateDomainEnabled(privateSource, operation.RecordKind))
            {
                if (await IsPrivateSourceAbsentFromKnownRemoteSnapshotAsync(privateSource.Id, sourceBundle, cancellationToken))
                    return;
                throw new InvalidOperationException("A origem ainda pode conter uma cópia privada, mas a sincronização do domínio está desabilitada. A operação foi mantida pendente.");
            }
            var privateToken = await GetTokenAsync(privateSource, cancellationToken);
            await privateVaultTransferPort.DeleteTransferBundleFromSourceAsync(privateSource, privateToken, operation, sourceBundle, cancellationToken);
            return;
        }
        if (operation.SourceAccountId is not Guid sourceId)
            return;
        using var db = vaultSession.CreateDbContext();
        var source = await db.ConnectedAccounts.FirstAsync(a => a.Id == sourceId, cancellationToken);
        var token = await GetTokenAsync(source, cancellationToken);
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var person = JsonSerializer.Deserialize<Person>(originalRecordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de contato inválido.");
                    var provenance = person.Provenances.FirstOrDefault(p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == source.ExternalAccountId);
                    if (provenance is null)
                        return;
                    var current = (await syncPort.FetchContactsAsync(token, null, cancellationToken)).Items
                        .FirstOrDefault(contact => contact.ExternalRecordId == provenance.ExternalRecordId);
                    if (current is null || current.IsDeleted)
                        return;
                    if (string.IsNullOrWhiteSpace(provenance.RemoteETag) ||
                        !string.Equals(current.ETag, provenance.RemoteETag, StringComparison.Ordinal))
                        throw new InvalidOperationException("O contato de origem mudou após a validação. Sincronize a origem e resolva a divergência na Auditoria antes de retomar a transferência.");
                    if (current.HasUnmodeledFields)
                        throw new InvalidOperationException("O contato de origem contém campos que o Meridian não preserva. A origem foi mantida e a transferência precisa ser revisada.");
                    await syncPort.DeleteContactAsync(token, provenance.ExternalRecordId, cancellationToken);
                    break;
                }
            case TransferRecordKind.Event:
                {
                    var ev = JsonSerializer.Deserialize<ScheduleEvent>(originalRecordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de evento inválido.");
                    if (string.IsNullOrWhiteSpace(ev.ExternalEventId) || ev.CalendarSourceId is null)
                        return;
                    var calendar = await db.CalendarSources.FirstAsync(c => c.Id == ev.CalendarSourceId, cancellationToken);
                    var current = (await syncPort.FetchEventsAsync(token, calendar.ExternalCalendarId, null, cancellationToken)).Items
                        .FirstOrDefault(e => e.ExternalEventId == ev.ExternalEventId);
                    if (current is null)
                        return;
                    if (!string.Equals(current.ETag, ev.RemoteETag, StringComparison.Ordinal))
                        throw new InvalidOperationException("O evento de origem mudou após a validação. Sincronize e resolva o conflito na Auditoria.");
                    if (string.IsNullOrWhiteSpace(ev.RemoteETag))
                        throw new InvalidOperationException("O evento não tem versão base para exclusão condicional; a origem foi preservada.");
                    await syncPort.DeleteEventIfMatchAsync(token, calendar.ExternalCalendarId, ev.ExternalEventId, ev.RemoteETag, cancellationToken);
                    break;
                }
            case TransferRecordKind.Task:
                {
                    var task = JsonSerializer.Deserialize<TodoTask>(originalRecordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de tarefa inválido.");
                    if (string.IsNullOrWhiteSpace(task.ExternalTaskId) || task.TaskListSourceId is null)
                        return;
                    var list = await db.TaskListSources.FirstAsync(l => l.Id == task.TaskListSourceId, cancellationToken);
                    var current = (await syncPort.FetchTasksAsync(token, list.ExternalTaskListId, cancellationToken)).FirstOrDefault(t => t.ExternalTaskId == task.ExternalTaskId);
                    if (current is null)
                        return;
                    if (string.IsNullOrWhiteSpace(task.RemoteETag) || !string.Equals(current.ETag, task.RemoteETag, StringComparison.Ordinal))
                        throw new InvalidOperationException("A tarefa de origem mudou após a validação. Sincronize a origem e resolva a divergência na Auditoria antes de retomar a transferência.");
                    await syncPort.DeleteTaskAsync(token, list.ExternalTaskListId, task.ExternalTaskId, cancellationToken);
                    break;
                }
            default:
                throw new NotSupportedException("Tipo de registro não é nativo do Google.");
        }
    }

    public async Task RollbackDestinationAsync(RecordTransferOperation operation, CancellationToken cancellationToken = default)
    {
        if (operation.RecordKind is TransferRecordKind.Note or TransferRecordKind.Subscription or TransferRecordKind.Finance)
        {
            if (operation.DestinationAccountId is not Guid privateDestinationId)
                return;
            using var privateDb = vaultSession.CreateDbContext();
            var privateDestination = await privateDb.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == privateDestinationId, cancellationToken);
            if (privateDestination is null || !IsPrivateDomainEnabled(privateDestination, operation.RecordKind))
                return;
            var privateToken = await GetTokenAsync(privateDestination, cancellationToken);
            await privateVaultTransferPort.RollbackTransferBundleAsync(privateDestination, privateToken, operation, cancellationToken);
            return;
        }
        if (operation.DestinationAccountId is null || string.IsNullOrWhiteSpace(operation.DestinationRemoteRecordId))
            return;
        using var db = vaultSession.CreateDbContext();
        var destination = await db.ConnectedAccounts.FirstAsync(a => a.Id == operation.DestinationAccountId, cancellationToken);
        var token = await GetTokenAsync(destination, cancellationToken);
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Event:
                var calendar = await db.CalendarSources.FirstAsync(c => c.Id == operation.DestinationContainerId, cancellationToken);
                if (string.IsNullOrWhiteSpace(operation.DestinationRemoteVersion))
                    throw new InvalidOperationException("ETag do destino ausente; a cópia não pode ser removida com segurança.");
                await syncPort.DeleteEventIfMatchAsync(token, calendar.ExternalCalendarId, operation.DestinationRemoteRecordId,
                    operation.DestinationRemoteVersion, cancellationToken);
                break;
            case TransferRecordKind.Contact:
                {
                    var contacts = await syncPort.FetchContactsAsync(token, null, cancellationToken);
                    var current = contacts.Items.FirstOrDefault(contact => contact.ExternalRecordId == operation.DestinationRemoteRecordId);
                    if (current is null || current.IsDeleted)
                        return;
                    if (string.IsNullOrWhiteSpace(operation.DestinationRemoteVersion) ||
                        !string.Equals(current.ETag, operation.DestinationRemoteVersion, StringComparison.Ordinal))
                        throw new InvalidOperationException("O contato de destino foi alterado no Google desde a cópia. A cópia foi preservada; revise-a antes de cancelar a transferência.");
                    await syncPort.DeleteContactAsync(token, current.ExternalRecordId, cancellationToken);
                    break;
                }
            case TransferRecordKind.Task:
                {
                    using var listDb = vaultSession.CreateDbContext();
                    var list = await listDb.TaskListSources.FirstAsync(item => item.Id == operation.DestinationContainerId, cancellationToken);
                    var tasks = await syncPort.FetchTasksAsync(token, list.ExternalTaskListId, cancellationToken);
                    var current = tasks.FirstOrDefault(task => task.ExternalTaskId == operation.DestinationRemoteRecordId);
                    if (current is null)
                        return;
                    if (string.IsNullOrWhiteSpace(operation.DestinationRemoteVersion) ||
                        !string.Equals(current.ETag, operation.DestinationRemoteVersion, StringComparison.Ordinal))
                        throw new InvalidOperationException("A tarefa de destino foi alterada no Google desde a cópia. A cópia foi preservada; revise-a antes de cancelar a transferência.");
                    await syncPort.DeleteTaskAsync(token, list.ExternalTaskListId, current.ExternalTaskId, cancellationToken);
                    break;
                }
        }
    }

    private async Task<(bool Changed, string? Version)> ValidateSourceAsync(RecordTransferOperation operation, ConnectedAccount? source, string? token, string snapshot, CancellationToken ct)
    {
        if (source is null)
            return (false, null);
        string? resourceId = null;
        string? baseline = null;
        IReadOnlyList<string> currentVersions = [];
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                var person = JsonSerializer.Deserialize<Person>(snapshot, JsonOptions)!;
                var provenance = person.Provenances.FirstOrDefault(p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == source.ExternalAccountId);
                resourceId = provenance?.ExternalRecordId;
                baseline = provenance?.RemoteETag;
                if (string.IsNullOrWhiteSpace(resourceId))
                    return (false, null);
                if (string.IsNullOrWhiteSpace(baseline))
                    return (true, null);
                var contacts = await syncPort.FetchContactsAsync(token!, null, ct);
                currentVersions = contacts.Items.Where(c => c.ExternalRecordId == resourceId).Select(c => c.ETag).ToArray();
                var remote = contacts.Items.FirstOrDefault(c => c.ExternalRecordId == resourceId);
                if (remote?.HasUnmodeledFields == true)
                    return (true, remote?.ETag);
                break;
            case TransferRecordKind.Event:
                var ev = JsonSerializer.Deserialize<ScheduleEvent>(snapshot, JsonOptions)!;
                if (ev.RecurringEventId is not null)
                    return (true, ev.RemoteETag);
                if (ev.CalendarSourceId is null || ev.ExternalEventId is null)
                    return (false, null);
                if (string.IsNullOrWhiteSpace(ev.RemoteETag))
                    return (true, null);
                using (var db = vaultSession.CreateDbContext())
                {
                    var calendar = await db.CalendarSources.FirstAsync(c => c.Id == ev.CalendarSourceId, ct);
                    if (calendar.ConnectedAccountId != source.Id)
                        return (true, ev.RemoteETag);
                    var events = await syncPort.FetchEventsAsync(token!, calendar.ExternalCalendarId, null, ct);
                    var remoteEvent = events.Items.FirstOrDefault(e => e.ExternalEventId == ev.ExternalEventId);
                    if (remoteEvent is null)
                        return (true, null);
                    if (remoteEvent.HasRecurrence || remoteEvent.HasAttendees || remoteEvent.HasAttachments)
                        return (true, remoteEvent.ETag);
                    return (ev.RemoteETag is not null && remoteEvent.ETag != ev.RemoteETag, remoteEvent.ETag);
                }
            case TransferRecordKind.Task:
                var task = JsonSerializer.Deserialize<TodoTask>(snapshot, JsonOptions)!;
                if (task.ExternalTaskId is null || task.TaskListSourceId is null)
                    return (false, null);
                if (string.IsNullOrWhiteSpace(task.RemoteETag))
                    return (true, null);
                using (var db = vaultSession.CreateDbContext())
                {
                    var list = await db.TaskListSources.FirstAsync(l => l.Id == task.TaskListSourceId, ct);
                    if (list.ConnectedAccountId != source.Id)
                        return (true, task.RemoteETag);
                    var tasks = await syncPort.FetchTasksAsync(token!, list.ExternalTaskListId, ct);
                    var remoteTask = tasks.FirstOrDefault(t => t.ExternalTaskId == task.ExternalTaskId);
                    if (remoteTask is null)
                        return (true, null);
                    return (task.RemoteETag is not null && remoteTask.ETag != task.RemoteETag, remoteTask.ETag);
                }
        }
        return (baseline is not null && !currentVersions.Contains(baseline), currentVersions.FirstOrDefault());
    }

    private async Task<string[]> FindDestinationCandidatesAsync(RecordTransferOperation operation, ConnectedAccount destination, string token, string json, CancellationToken ct)
    {
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var person = JsonSerializer.Deserialize<Person>(json, JsonOptions)!;
                    var all = (await syncPort.FetchContactsAsync(token, null, ct)).Items;
                    var marked = all.Where(c => c.ClientData?.Any(x => x.Key == TransferMarkerKey && x.Value == operation.IdempotencyKey.ToString("N")) == true)
                        .Select(c => "marker:" + c.ExternalRecordId).ToArray();
                    if (marked.Length > 0)
                        return marked;
                    return all.Where(c => SameName(c.FullName, person.FullName) || c.Emails.Any(e => person.Emails.Any(p => SameEmail(p.Email, e.Email))))
                        .Select(c => c.ExternalRecordId).ToArray();
                }
            case TransferRecordKind.Event:
                {
                    var ev = JsonSerializer.Deserialize<ScheduleEvent>(json, JsonOptions)!;
                    using var db = vaultSession.CreateDbContext();
                    var calendar = await db.CalendarSources.FirstOrDefaultAsync(c => c.Id == operation.DestinationContainerId, ct);
                    if (calendar is null)
                        return [];
                    var events = await syncPort.FetchEventsAsync(token, calendar.ExternalCalendarId, null, ct);
                    return events.Items.Where(e => e.Title == ev.Title && e.StartAtUtc == ev.StartAtUtc && e.EndAtUtc == ev.EndAtUtc)
                        .Select(e => e.ExternalEventId).ToArray();
                }
            case TransferRecordKind.Task:
                {
                    var task = JsonSerializer.Deserialize<TodoTask>(json, JsonOptions)!;
                    using var db = vaultSession.CreateDbContext();
                    var list = await db.TaskListSources.FirstOrDefaultAsync(l => l.Id == operation.DestinationContainerId, ct);
                    if (list is null)
                        return [];
                    var tasks = await syncPort.FetchTasksAsync(token, list.ExternalTaskListId, ct);
                    return tasks.Where(t => t.Title == task.Title && t.DueDate == task.DueDate)
                        .Select(t => t.ExternalTaskId).ToArray();
                }
        }
        return [];
    }

    private async Task<string> GetTokenAsync(ConnectedAccount account, CancellationToken ct)
    {
        var token = await tokenProvider.GetValidAccessTokenAsync(account, ct);
        await using var db = vaultSession.CreateDbContext();
        db.ConnectedAccounts.Update(account);
        await db.SaveChangesAsync(ct);
        return token;
    }

    private async Task<string> BuildPrivateBundleAsync(RecordTransferOperation operation, string recordJson, CancellationToken ct)
    {
        using var db = vaultSession.CreateDbContext();
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        string kind;
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Subscription:
                {
                    kind = "Subscription";
                    var item = JsonSerializer.Deserialize<SubscriptionItem>(recordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de assinatura inválido.");
                    var notes = await db.SubscriptionNotes.AsNoTracking().Where(n => n.SubscriptionItemId == item.Id).ToListAsync(ct);
                    item.History = notes;
                    records[$"SubscriptionItem/{item.Id:D}"] = JsonSerializer.Serialize(item, JsonOptions);
                    foreach (var note in notes)
                        records[$"SubscriptionNote/{note.Id:D}"] = JsonSerializer.Serialize(note, JsonOptions);
                    break;
                }
            case TransferRecordKind.Note:
                {
                    kind = "Note";
                    var item = JsonSerializer.Deserialize<NoteItem>(recordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot de nota inválido.");
                    item.GroupId = operation.DestinationContainerId;
                    records[$"NoteItem/{item.Id:D}"] = JsonSerializer.Serialize(item, JsonOptions);
                    if (item.GroupId is Guid groupId)
                    {
                        var group = await db.NoteGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
                        if (group is null || group.OwnerAccountId != operation.DestinationAccountId)
                            throw new InvalidOperationException("O agrupamento de destino não pertence ao dono selecionado.");
                        records[$"NoteGroup/{group.Id:D}"] = JsonSerializer.Serialize(group, JsonOptions);
                    }
                    break;
                }
            case TransferRecordKind.Finance:
                {
                    kind = "Finance";
                    var root = JsonSerializer.Deserialize<MeridianDesk.Core.Finance.FinancialObligation>(recordJson, JsonOptions)
                        ?? throw new InvalidDataException("Snapshot financeiro inválido.");
                    if (operation.DestinationContainerId is not Guid paymentAccountId)
                        throw new InvalidOperationException("Selecione uma conta de pagamento equivalente no destino.");
                    var paymentAccount = await db.PaymentAccounts.AsNoTracking().FirstAsync(p => p.Id == paymentAccountId, ct);
                    if (paymentAccount.OwnerAccountId != operation.DestinationAccountId)
                        throw new InvalidOperationException("A conta de pagamento mapeada não pertence ao destino.");
                    var purchase = await db.Purchases.AsNoTracking().FirstAsync(p => p.Id == root.PurchaseId, ct);
                    purchase.OwnerAccountId = operation.DestinationAccountId;
                    purchase.PaymentAccountId = paymentAccount.Id;
                    var obligations = await db.FinancialObligations.AsNoTracking().Where(o => o.PurchaseId == root.PurchaseId).ToListAsync(ct);
                    var obligationIds = obligations.Select(o => o.Id).ToArray();
                    var settlements = await db.SettlementEntries.AsNoTracking()
                        .Where(s => s.FinancialObligationId.HasValue && obligationIds.Contains(s.FinancialObligationId.Value)).ToListAsync(ct);
                    foreach (var obligation in obligations)
                    {
                        obligation.OwnerAccountId = operation.DestinationAccountId;
                        obligation.PaymentAccountId = paymentAccount.Id;
                    }
                    foreach (var settlement in settlements)
                        settlement.OwnerAccountId = operation.DestinationAccountId;
                    records[$"PaymentAccount/{paymentAccount.Id:D}"] = JsonSerializer.Serialize(paymentAccount, JsonOptions);
                    records[$"Purchase/{purchase.Id:D}"] = JsonSerializer.Serialize(purchase, JsonOptions);
                    foreach (var obligation in obligations)
                        records[$"FinancialObligation/{obligation.Id:D}"] = JsonSerializer.Serialize(obligation, JsonOptions);
                    foreach (var settlement in settlements)
                        records[$"SettlementEntry/{settlement.Id:D}"] = JsonSerializer.Serialize(settlement, JsonOptions);
                    break;
                }
            default:
                throw new NotSupportedException("Este registro não pertence ao cofre privado.");
        }
        return JsonSerializer.Serialize(new PrivateTransferBundle(operation.Id.ToString("N"), kind, operation.RecordId.ToString("D"), records), JsonOptions);
    }

    private async Task<bool> IsPrivateSourceAbsentFromKnownRemoteSnapshotAsync(Guid accountId, string bundleJson, CancellationToken ct)
    {
        var bundle = JsonSerializer.Deserialize<PrivateTransferBundle>(bundleJson, JsonOptions);
        if (bundle is null || bundle.Records.Count == 0)
            return false;
        using var db = vaultSession.CreateDbContext();
        var state = await db.PrivateVaultSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(item => item.ConnectedAccountId == accountId, ct);
        if (string.IsNullOrWhiteSpace(state?.LastKnownSnapshotJson))
            return false;
        var knownRecords = JsonSerializer.Deserialize<Dictionary<string, string>>(state.LastKnownSnapshotJson, JsonOptions);
        if (knownRecords is null)
            return false;
        foreach (var key in bundle.Records.Keys)
        {
            var separator = key.IndexOf('/');
            if (separator <= 0 || !Guid.TryParse(key[(separator + 1)..], out var id))
                return false;
            var normalizedKind = key[..separator] switch
            {
                "PaymentAccount" => "payment-account",
                "Purchase" => "purchase",
                "FinancialObligation" => "obligation",
                "SettlementEntry" => "settlement",
                "SubscriptionItem" => "subscription",
                "SubscriptionNote" => "subscription-note",
                "NoteGroup" => "note-group",
                "NoteItem" => "note",
                _ => null
            };
            if (normalizedKind is null || knownRecords.ContainsKey($"{normalizedKind}/{id:D}"))
                return false;
        }
        return true;
    }

    private sealed record PrivateTransferBundle(string OperationId, string Kind, string RootRecordId, Dictionary<string, string> Records);

    private static bool IsEnabled(ConnectedAccount account, TransferRecordKind kind) => kind switch
    {
        TransferRecordKind.Contact => account.EnableContactsSync,
        TransferRecordKind.Event => account.EnableCalendarSync,
        TransferRecordKind.Task => account.EnableTasksSync,
        TransferRecordKind.Finance => account.EnableFinanceBackup,
        TransferRecordKind.Subscription => account.EnableSubscriptionsBackup,
        TransferRecordKind.Note => account.EnableNotesBackup,
        _ => false
    };

    private static bool IsPrivateDomainEnabled(ConnectedAccount account, TransferRecordKind kind) =>
        account.EnableMeridianDataBackup && IsEnabled(account, kind);

    private static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    private static bool SameEmail(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static RemoteContactPayload ToRemoteContact(Person person, string marker) => new(
        string.Empty, string.Empty, person.FullName, person.Nickname, person.BirthdayMonth, person.BirthdayDay, person.BirthdayYear,
        person.Phones.Select(p => (p.RawNumber, p.Label)).ToArray(), person.Emails.Select(e => (e.Email, e.Label)).ToArray(),
        person.Addresses.Select(a => (a.AddressText, a.Label)).ToArray(), person.Notes,
        ClientData: [(TransferMarkerKey, marker)]);

    private static RemoteEventPayload ToRemoteEvent(ScheduleEvent ev) => new(
        string.Empty, null, string.Empty, ev.Title, ev.Description, ev.Location, ev.StartAtUtc, ev.EndAtUtc,
        ev.TimeZoneId, ev.IsAllDay, ev.AllDayStartDate, ev.AllDayEndDate, ev.IsCancelled);

    private static RemoteTaskPayload ToRemoteTask(TodoTask task) => new(
        string.Empty, string.Empty, task.Title, task.Notes, task.DueDate, task.IsCompleted, task.CompletedAtUtc);
}
