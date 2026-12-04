using System.Globalization;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Import;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Today;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.App.ViewModels;

public partial class MainViewModel
{
    // --- People & Merge ---

    public async Task SaveSelectedPersonAsync()
    {
        if (SelectedPerson is null) return;

        int? bdayDay = SelectedPerson.BirthdayDay;
        int? bdayMonth = SelectedPerson.BirthdayMonth;
        int? bdayYear = SelectedPerson.BirthdayYear;
        if (!string.IsNullOrWhiteSpace(SelectedPersonBirthdayText))
        {
            var parts = SelectedPersonBirthdayText.Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is 2 or 3 &&
                int.TryParse(parts[0], out var d) &&
                int.TryParse(parts[1], out var m) &&
                d is >= 1 and <= 31 && m is >= 1 and <= 12)
            {
                bdayDay = d;
                bdayMonth = m;
                bdayYear = parts.Length == 3 && int.TryParse(parts[2], out var y) && y is >= 1900 and <= 2100 ? y : null;
            }
            else
            {
                StatusMessage = "Aniversário inválido. Use DD/MM ou DD/MM/AAAA.";
                return;
            }
        }
        else
        {
            bdayDay = null;
            bdayMonth = null;
            bdayYear = null;
        }

        var id = SelectedPerson.Id;
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, id);
        using var db = _vaultSession.CreateDbContext();
        var person = await InActiveContext(db.People)
            .Include(p => p.Provenances)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (person is null) return;
        if (person.UpdatedAtUtc != SelectedPerson.UpdatedAtUtc)
        {
            StatusMessage = "Este contato foi alterado desde que foi carregado. Atualize a tela e reaplique suas mudanças.";
            return;
        }

        person.FullName = SelectedPerson.FullName.Trim();
        person.Nickname = string.IsNullOrWhiteSpace(SelectedPerson.Nickname) ? null : SelectedPerson.Nickname.Trim();
        person.BirthdayDay = bdayDay;
        person.BirthdayMonth = bdayMonth;
        person.BirthdayYear = bdayYear;
        person.Notes = string.IsNullOrWhiteSpace(SelectedPerson.Notes) ? null : SelectedPerson.Notes;
        person.MuteBirthdays = SelectedPerson.MuteBirthdays;
        person.ExcludeFromGoogleSync = SelectedPerson.ExcludeFromGoogleSync;
        person.UpdatedAtUtc = _timeProvider.GetUtcNow();

        foreach (var prov in person.Provenances.Where(p => p.SourceKind == ContactSourceKind.GooglePeople))
        {
            if (prov.SyncState != SyncState.NeedsAttention)
            {
                prov.SyncState = SyncState.Pending;
            }
        }

        await db.SaveChangesAsync();
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == id);
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = $"Contato '{person.FullName}' atualizado.";
    }

    [RelayCommand]
    public void RequestDeletePerson(Person? person)
    {
        var target = person ?? SelectedPerson;
        if (target is null) return;
        OpenConfirmActionModal(
            "Excluir contato",
            $"Deseja excluir permanentemente o contato '{target.FullName}'?",
            [
                "Remove o contato, seus telefones, e-mails e histórico de vínculo local.",
                "Alertas de aniversário associados a este contato também serão removidos.",
                "Se estiver vinculado ao Google, será consultada a versão atual e a exclusão exigirá confirmar qualquer restauração e depois a remoção na nuvem."
            ],
            "Excluir contato",
            isDanger: true,
            () => DeletePersonAsync(target.Id));
    }

    public async Task DeletePersonAsync(Guid personId)
    {
        var remoteDeletion = await _googleSync.BeginRecordDeletionAsync(TransferRecordKind.Contact, personId);
        if (remoteDeletion is not null)
        {
            await PresentGoogleRecordDeletionReviewAsync(remoteDeletion);
            return;
        }

        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, personId);
        using var db = _vaultSession.CreateDbContext();
        var person = await InActiveContext(db.People).FirstOrDefaultAsync(p => p.Id == personId);
        if (person is null) return;

        var alerts = await InActiveContext(db.AlertItems)
            .Where(a => a.SourceKind == AlertSourceKind.Birthday && a.SourceEntityId == personId)
            .ToListAsync();
        if (alerts.Count > 0) db.AlertItems.RemoveRange(alerts);

        db.People.Remove(person);
        await db.SaveChangesAsync();
        if (SelectedPerson?.Id == personId) SelectedPerson = null;
        await LoadPeopleAsync();
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = $"Contato '{person.FullName}' excluído.";
    }

    public async Task ToggleMuteSelectedPersonAsync()
    {
        if (SelectedPerson is null) return;
        var id = SelectedPerson.Id;
        var next = !SelectedPerson.MuteBirthdays;
        await _alertEngine.MutePersonBirthdaysAsync(id, next);
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == id);
        StatusMessage = next ? "Aniversários silenciados para este contato." : "Aniversários reativados para este contato.";
    }

    [RelayCommand]
    public async Task ToggleSelectedPersonMuteBirthdaysAsync()
    {
        if (SelectedPerson is null) return;
        var id = SelectedPerson.Id;
        var next = SelectedPerson.MuteBirthdays;
        await _alertEngine.MutePersonBirthdaysAsync(id, next);
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == id);
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = next
            ? "Avisos de aniversário silenciados automaticamente."
            : "Avisos de aniversário reativados automaticamente.";
    }

    [RelayCommand]
    public async Task ToggleSelectedPersonExcludeGoogleSyncAsync()
    {
        if (SelectedPerson is null) return;
        var id = SelectedPerson.Id;
        var exclude = SelectedPerson.ExcludeFromGoogleSync;
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, id);
        using var db = _vaultSession.CreateDbContext();
        var person = await InActiveContext(db.People).FirstOrDefaultAsync(p => p.Id == id);
        if (person is null) return;

        person.ExcludeFromGoogleSync = exclude;
        person.UpdatedAtUtc = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = exclude
            ? "Contato mantido apenas no cofre local (não sincronizar com Google)."
            : "Contato liberado para sincronização com Google.";
    }

    public Result<Uri> TryGetSelectedWhatsAppUri()
    {
        if (SelectedPerson is null)
        {
            return Result<Uri>.Fail("Selecione um contato.");
        }
        var phone = SelectedPerson.Phones.FirstOrDefault(p => p.IsWhatsApp) ?? SelectedPerson.Phones.FirstOrDefault();
        if (phone is null)
        {
            return Result<Uri>.Fail("Este contato não possui telefone cadastrado.");
        }
        if (!phone.IsWhatsApp)
        {
            phone.IsWhatsApp = true;
        }
        return PhoneNormalizer.TryBuildWhatsAppUri(phone);
    }

    public async Task EvaluateMetaImportForReviewAsync(string filePath)
    {
        var parsed = MetaExportImporter.ParseFile(filePath);
        var summary = await _importService.EvaluateImportAsync(
            parsed.FormatName, parsed.RecognizedFields, parsed.IncompatibleSections, parsed.Candidates);

        PendingImportEvaluations.Clear();
        var created = 0;
        foreach (var ev in summary.Evaluations)
        {
            if (ev.Category == ImportMatchCategory.NewPerson)
            {
                await _importService.CreateNewFromCandidateAsync(ev.Candidate);
                created++;
            }
            else if (ev.Category is ImportMatchCategory.SuggestedMatch or ImportMatchCategory.RequiresReview)
            {
                PendingImportEvaluations.Add(ev);
            }
        }

        SelectedImportEvaluation = PendingImportEvaluations.FirstOrDefault();
        ImportPreviewSummaryText =
            $"{summary.FormatName}: {created} novos importados, {summary.ExistingLinkCount} já vinculados, {PendingImportEvaluations.Count} para revisão.";
        StatusMessage = ImportPreviewSummaryText;
        await LoadPeopleAsync();
    }

    [RelayCommand]
    public async Task MergeSelectedImportAsync()
    {
        if (SelectedImportEvaluation is null || SelectedImportEvaluation.MatchedPersonIds.Count == 0) return;
        var targetId = SelectedImportEvaluation.MatchedPersonIds[0];
        var cand = SelectedImportEvaluation.Candidate;

        var phoneDigits = cand.Phones
            .Select(p => PhoneNormalizer.ExtractDigits(PhoneNormalizer.Normalize(p.Number).NormalizedE164 ?? p.Number))
            .ToHashSet();
        var emails = cand.Emails.Select(e => PhoneNormalizer.NormalizeEmail(e.Email)).ToHashSet();
        var addrs = cand.Addresses.Select(a => a.Address.Trim()).ToHashSet();
        var socials = cand.SocialProfiles.Select(s => s.HandleOrUrl.Trim()).ToHashSet();

        await _importService.MergeIntoExistingAsync(
            targetId,
            cand,
            new ContactMergeRequest(
                MergeUseImportedName ? FieldMergeChoice.UseImported : FieldMergeChoice.KeepLocal,
                FieldMergeChoice.UseImported,
                MergeUseImportedBirthday ? FieldMergeChoice.UseImported : FieldMergeChoice.KeepLocal,
                phoneDigits,
                emails,
                addrs,
                socials,
                AppendImportedNotes: false,
                QueuePushToGoogle: MergeQueuePushToGoogle));

        PendingImportEvaluations.Remove(SelectedImportEvaluation);
        SelectedImportEvaluation = PendingImportEvaluations.FirstOrDefault();
        await LoadPeopleAsync();
        StatusMessage = "Contato mesclado com preservação de procedência.";
    }

    [RelayCommand]
    public async Task KeepSeparateSelectedImportAsync()
    {
        if (SelectedImportEvaluation is null) return;
        await _importService.KeepSeparateAsync(SelectedImportEvaluation.Candidate);
        PendingImportEvaluations.Remove(SelectedImportEvaluation);
        SelectedImportEvaluation = PendingImportEvaluations.FirstOrDefault();
        await LoadPeopleAsync();
        StatusMessage = "Mantido como pessoa distinta.";
    }

    // --- Schedule & Tasks ---

    public async Task AddEventAsync(string title, DateOnly date, TimeOnly startTime, bool isAllDay)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        var tz = Settings.ResolveTimeZone();
        var startLocal = date.ToDateTime(isAllDay ? TimeOnly.MinValue : startTime);
        var startUtc = new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)).ToUniversalTime();
        var endUtc = isAllDay ? startUtc.AddDays(1) : startUtc.AddHours(1);

        using var db = _vaultSession.CreateDbContext();
        var ownerId = await ResolveNewRecordOwnerAsync();
        var defaultCalendar = await db.CalendarSources.AsNoTracking()
            .Where(c => c.ConnectedAccountId == ownerId && !c.IsReadOnly)
            .OrderByDescending(c => c.IsDefault)
            .ThenByDescending(c => c.IsPrimary)
            .FirstOrDefaultAsync();
        db.ScheduleEvents.Add(new ScheduleEvent
        {
            OwnerAccountId = ownerId,
            CalendarSourceId = defaultCalendar?.Id,
            SyncState = ownerId is null ? SyncState.Synced : SyncState.Pending,
            Title = title.Trim(),
            StartAtUtc = startUtc,
            EndAtUtc = endUtc,
            TimeZoneId = tz.Id,
            IsAllDay = isAllDay,
            AllDayStartDate = isAllDay ? date : null,
            AllDayEndDate = isAllDay ? date.AddDays(1) : null,
            UpdatedAtUtc = _timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        StatusMessage = "Evento salvo.";
    }

    [RelayCommand]
    public async Task ToggleTaskCompletedAsync(Guid taskId)
    {
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, taskId);
        using var db = _vaultSession.CreateDbContext();
        var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is null) return;

        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        if (!task.IsCompleted)
        {
            var nextDate = FocusTaskCompletion.Complete(task, now, today);
            await db.SaveChangesAsync();
            await LoadScheduleAsync();
            if (SelectedTask?.Id == taskId) SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
            await RefreshDashboardIndicatorsAsync();
            await RefreshSyncAuditIndicatorsAsync();
            StatusMessage = nextDate is DateOnly date
                ? $"Ocorrência concluída. Próxima agendada para {date:dd/MM/yyyy}."
                : "Tarefa concluída.";
            return;
        }

        task.IsCompleted = false;
        task.CompletedAtUtc = null;
        if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
        {
            task.SyncState = SyncState.Pending;
        }
        task.UpdatedAtUtc = now;
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        if (SelectedTask?.Id == taskId)
        {
            SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
        }
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = "Tarefa reaberta.";
    }

    [RelayCommand]
    public async Task ToggleTaskStarredAsync(Guid taskId)
    {
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, taskId);
        using var db = _vaultSession.CreateDbContext();
        var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is null) return;

        task.IsStarred = !task.IsStarred;
        task.UpdatedAtUtc = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        if (SelectedTask?.Id == taskId)
        {
            SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
        }
        StatusMessage = task.IsStarred ? "Tarefa destacada com estrela." : "Destaque removido da tarefa.";
    }

    [RelayCommand]
    public async Task SaveSelectedTaskAsync()
    {
        if (SelectedTask is null) return;
        if (string.IsNullOrWhiteSpace(SelectedTask.Title))
        {
            StatusMessage = "Informe o título da tarefa.";
            return;
        }

        DateOnly? parsedDueDate = null;
        if (!string.IsNullOrWhiteSpace(SelectedTaskDueDateText))
        {
            if (DateOnly.TryParseExact(SelectedTaskDueDateText.Trim(), ["dd/MM/yyyy", "dd/MM", "yyyy-MM-dd"],
                DomainPrimitives.PtBrCulture, DateTimeStyles.None, out var d))
            {
                parsedDueDate = d;
            }
            else
            {
                StatusMessage = "Data inválida. Use DD/MM/AAAA.";
                return;
            }
        }

        var id = SelectedTask.Id;
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, id);
        using var db = _vaultSession.CreateDbContext();
        var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == id);
        if (task is null) return;
        if (task.UpdatedAtUtc != SelectedTask.UpdatedAtUtc)
        {
            StatusMessage = "Esta tarefa foi alterada desde que foi carregada. Atualize a tela e reaplique suas mudanças.";
            return;
        }

        task.Title = SelectedTask.Title.Trim();
        task.DueDate = parsedDueDate;
        task.Notes = SelectedTask.Notes;
        if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
        {
            task.SyncState = SyncState.Pending;
        }
        task.UpdatedAtUtc = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync();

        _selectedTaskBaseline = string.Empty;
        await LoadScheduleAsync();
        SelectedTask = TasksList.FirstOrDefault(t => t.Id == id);
        ResetInlineDirtyBaselines();
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = "Tarefa atualizada.";
    }

    [RelayCommand]
    public void CloseSelectedTask() => SelectedTask = null;

    [RelayCommand]
    public void RequestDeleteEvent(ScheduleEvent? ev)
    {
        if (ev is null) return;
        OpenConfirmActionModal(
            "Excluir compromisso",
            $"Deseja excluir o compromisso '{ev.Title}'?",
            [
                "Um compromisso vinculado ao Google será consultado antes de qualquer remoção.",
                "Se houver diferenças locais, primeiro será mostrada a versão que voltará a valer; a exclusão no Google terá uma confirmação separada."
            ],
            "Excluir compromisso",
            isDanger: true,
            () => DeleteEventAsync(ev.Id));
    }

    public async Task DeleteEventAsync(Guid eventId)
    {
        var remoteDeletion = await _googleSync.BeginRecordDeletionAsync(TransferRecordKind.Event, eventId);
        if (remoteDeletion is not null)
        {
            await PresentGoogleRecordDeletionReviewAsync(remoteDeletion);
            return;
        }

        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Event, eventId);
        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var ev = await InActiveContext(db.ScheduleEvents).FirstOrDefaultAsync(e => e.Id == eventId);
        if (ev is null) return;

        var alerts = await InActiveContext(db.AlertItems)
            .Where(a => a.SourceKind == AlertSourceKind.Event && a.SourceEntityId == eventId)
            .ToListAsync();
        if (alerts.Count > 0) db.AlertItems.RemoveRange(alerts);

        db.ScheduleEvents.Remove(ev);
        await db.SaveChangesAsync();
        if (SelectedEvent?.Id == eventId) SelectedEvent = null;
        await LoadScheduleAsync();
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = $"Compromisso '{ev.Title}' excluído.";
    }

    [RelayCommand]
    public void RequestDeleteTask(TodoTask? task)
    {
        var target = task ?? SelectedTask;
        if (target is null) return;
        OpenConfirmActionModal(
            "Excluir tarefa",
            $"Deseja excluir a tarefa '{target.Title}'?",
            [
                "Remove permanentemente a tarefa e suas subtarefas locais.",
                "Alertas pendentes vinculados a esta tarefa serão removidos.",
                "Se estiver vinculada ao Google, a versão atual será conferida e a exclusão local aguardará a confirmação remota."
            ],
            "Excluir tarefa",
            isDanger: true,
            () => DeleteTaskAsync(target.Id));
    }

    public async Task DeleteTaskAsync(Guid taskId)
    {
        var remoteDeletion = await _googleSync.BeginRecordDeletionAsync(TransferRecordKind.Task, taskId);
        if (remoteDeletion is not null)
        {
            await PresentGoogleRecordDeletionReviewAsync(remoteDeletion);
            return;
        }

        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, taskId);
        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is null) return;

        var alerts = await InActiveContext(db.AlertItems)
            .Where(a => a.SourceKind == AlertSourceKind.Task && a.SourceEntityId == taskId)
            .ToListAsync();
        if (alerts.Count > 0) db.AlertItems.RemoveRange(alerts);

        db.TodoTasks.Remove(task);
        await db.SaveChangesAsync();
        if (SelectedTask?.Id == taskId) SelectedTask = null;
        await LoadScheduleAsync();
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = $"Tarefa '{task.Title}' excluída.";
    }

    private async Task PresentGoogleRecordDeletionReviewAsync(GoogleRecordDeletionReview? review)
    {
        if (review is null) return;
        await RefreshSyncAuditIndicatorsAsync();
        if (review.IsComplete)
        {
            switch (review.RecordKind)
            {
                case TransferRecordKind.Contact:
                    if (SelectedPerson?.Id == review.RecordId) SelectedPerson = null;
                    await LoadPeopleAsync();
                    await RefreshDashboardIndicatorsAsync();
                    break;
                case TransferRecordKind.Event:
                case TransferRecordKind.Task:
                    if (SelectedEvent?.Id == review.RecordId) SelectedEvent = null;
                    if (SelectedTask?.Id == review.RecordId) SelectedTask = null;
                    await LoadScheduleAsync();
                    await RefreshDashboardIndicatorsAsync();
                    break;
            }
            StatusMessage = review.Message;
            return;
        }

        if (review.IsPending)
        {
            if (review.OperationId == Guid.Empty)
            {
                OpenNoticeModal("Exclusão aguardando a transferência", review.Message,
                    ["O registro continua preservado. Depois de resolver a transferência, solicite a exclusão novamente."]);
            }
            else
            {
                OpenNoticeModal("Exclusão pendente na Auditoria", review.Message,
                [
                    "O registro continua no cofre até o resultado no Google ser confirmado.",
                    "Abra Auditoria para consultar a origem e retomar ou cancelar a solicitação."
                ]);
            }
            StatusMessage = review.Message;
            return;
        }

        if (review.NeedsRestoreConfirmation)
        {
            var diffLines = review.Differences.Select(diff =>
                $"{diff.FieldName}: local atual = {diff.LocalValue}; versão do Google = {diff.RemoteValue ?? "(indisponível)"}");
            var diffList = diffLines.ToList();
            OpenConfirmActionModal(
                "Restaurar antes de excluir?",
                $"'{review.Title}' mudou localmente ou no Google desde a última cópia. Confirme a versão mais recente do Google antes de apagar o registro.",
                diffList.Concat(["Se aceitar, o estado local será atualizado para a versão exibida. O registro anterior ficará copiável no Histórico por um mês."]),
                "Restaurar versão do Google",
                isDanger: true,
                async () =>
                {
                    var next = await _googleSync.AcceptRemoteVersionForDeletionAsync(review.OperationId, review.ConfirmationFingerprint);
                    await PresentGoogleRecordDeletionReviewAsync(next);
                },
                copyDiffText: diffList.Count > 0 ? string.Join(Environment.NewLine, diffList) : null);
            return;
        }

        if (review.NeedsFinalConfirmation)
        {
            OpenConfirmActionModal(
                "Excluir também no Google?",
                $"A versão atual de '{review.Title}' foi consultada novamente. Esta confirmação apaga o registro da conta Google e, após confirmação remota, remove a cópia do Meridian.",
                [
                    "A sincronização fará uma última conferência imediatamente antes da exclusão.",
                    "Se a rede falhar ou o Google apresentar uma versão diferente, a solicitação ficará na Auditoria e pedirá nova revisão.",
                    "O registro anterior ficará no Histórico por um mês."
                ],
                "Excluir definitivamente",
                isDanger: true,
                async () =>
                {
                    var next = await _googleSync.ConfirmRecordDeletionAsync(review.OperationId, review.ConfirmationFingerprint);
                    await PresentGoogleRecordDeletionReviewAsync(next);
                });
        }
    }

    [RelayCommand]
    public async Task ResumeGoogleRecordDeletionAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target?.DeletionOperationId is not Guid operationId) return;
        var review = await _googleSync.RefreshRecordDeletionAsync(operationId);
        await PresentGoogleRecordDeletionReviewAsync(review);
    }

    [RelayCommand]
    public void CopySelectedGoogleDeletionLocalData()
    {
        if (SelectedSyncAuditEntry is not { IsRecordDeletion: true } entry) return;
        var changedFields = entry.FieldDiffs.Where(diff => diff.IsChangedLocal).ToList();
        if (changedFields.Count == 0)
        {
            StatusMessage = "Não há campos locais alterados para copiar.";
            return;
        }

        var text = string.Join(Environment.NewLine, changedFields.Select(diff => $"{diff.FieldName}: {diff.LocalValue}"));
        try
        {
            Clipboard.SetText(text);
            StatusMessage = "Dados locais que seriam substituídos foram copiados para a área de transferência.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Não foi possível copiar os dados: {ex.Message}";
        }
    }

    [RelayCommand]
    public void RequestCancelGoogleRecordDeletion(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target?.DeletionOperationId is not Guid operationId) return;
        OpenConfirmActionModal(
            "Cancelar solicitação de exclusão?",
            $"'{target.Title}' continuará no Meridian e nenhuma nova tentativa de exclusão será enviada.",
            ["Se o Google já confirmou a exclusão, a consulta de estado será necessária antes de cancelar."],
            "Cancelar solicitação",
            isDanger: true,
            async () =>
            {
                try
                {
                    await _googleSync.CancelRecordDeletionAsync(operationId);
                    await LoadSyncAuditAsync();
                    StatusMessage = "Solicitação cancelada. O registro local foi preservado.";
                }
                catch (InvalidOperationException ex)
                {
                    StatusMessage = ex.Message;
                }
            });
    }

    [RelayCommand]
    public async Task SyncGoogleNowAsync()
    {
        if (IsSyncingGoogle)
        {
            return;
        }

        try
        {
            IsSyncingGoogle = true;
            var currentOwner = ActiveOwnerContext;
            if (currentOwner.Kind == OwnerContextKind.Local)
            {
                StatusMessage = "O contexto Local não envia dados para o Google.";
                return;
            }
            var preCheck = await BuildActiveAuditOverviewAsync();
            if (!preCheck.HasConnectedAccounts)
            {
                StatusMessage = "Nenhuma conta Google conectada.";
                return;
            }

            if (preCheck.IsSyncBlocked)
            {
                await RefreshSyncAuditIndicatorsAsync(preCheck);
                var conflictTitles = preCheck.Entries
                    .Where(e => e.IsConflict)
                    .Take(4)
                    .Select(e => $"{e.DomainLabel}: {e.Title} ({e.Subtitle})")
                    .ToList();
                conflictTitles.Add("Suas edições locais permanecem seguras até você escolher qual versão prevalece.");

                StatusMessage = preCheck.BlockReason;
                OpenConfirmActionModal(
                    "Sincronização bloqueada por conflitos",
                    $"Existem {preCheck.TotalConflicts} conflito(s) pendente(s) impedindo a sincronização com o Google.",
                    conflictTitles,
                    "Resolver na Auditoria",
                    isDanger: false,
                    async () =>
                    {
                        SyncAuditStateFilter = "Conflicts";
                        await NavigateAsync(AppSection.SyncAudit);
                    });
                return;
            }

            var reports = currentOwner.Kind == OwnerContextKind.Account && currentOwner.AccountId.HasValue
                ? new[] { await _googleSync.SyncSingleAccountAsync(currentOwner.AccountId.Value) }
                : await _googleSync.SyncAllAccountsAsync();
            await RefreshCurrentSectionAsync();
            var postOverview = await BuildActiveAuditOverviewAsync();
            await RefreshSyncAuditIndicatorsAsync(postOverview);

            var totalConflicts = Math.Max(reports.Sum(r => r.ConflictsFlagged), postOverview.TotalConflicts);
            if (reports.Any(r => r.BlockedByConflicts) || totalConflicts > 0)
            {
                var conflictDetails = postOverview.Entries
                    .Where(e => e.IsConflict)
                    .Take(4)
                    .Select(e => $"{e.DomainLabel}: {e.Title} — {e.Subtitle}")
                    .ToList();
                conflictDetails.Add("O envio das alterações locais foi barrado automaticamente para evitar perda de dados.");

                StatusMessage = $"Sincronização barrada: {totalConflicts} conflito(s) detectado(s) com versões mais novas na nuvem Google.";
                OpenConfirmActionModal(
                    "Conflito detectado ao buscar dados do Google",
                    $"Foram encontrados {totalConflicts} registro(s) alterados simultaneamente aqui e na nuvem Google.",
                    conflictDetails,
                    "Abrir Auditoria de Conflitos",
                    isDanger: false,
                    async () =>
                    {
                        SyncAuditStateFilter = "Conflicts";
                        await NavigateAsync(AppSection.SyncAudit);
                    });
                return;
            }

            var firstErr = reports.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorMessage));
            if (firstErr is not null)
            {
                StatusMessage = $"Falha em {firstErr.Email}: {firstErr.ErrorMessage}";
                return;
            }

            var pushedTotal = reports.Sum(r => r.OutboxProcessed);
            var pulledTotal = reports.Sum(r => r.ContactsPulled + r.EventsPulled + r.TasksPulled);
            StatusMessage = $"Sincronização concluída: {pushedTotal} item(ns) enviado(s), {pulledTotal} verificado(s) em {reports.Count} conta(s).";
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    // --- Finance ---

    public void UpdatePurchasePreview(
        long totalCents,
        DateOnly purchaseDate,
        Guid accountId,
        PurchaseModality modality,
        int installments)
    {
        var acc = PaymentAccounts.FirstOrDefault(a => a.Id == accountId);
        if (acc is null || totalCents <= 0)
        {
            PurchasePreviewText = string.Empty;
            return;
        }

        var dummy = new Purchase
        {
            Description = "Prévia",
            TotalAmountCents = totalCents,
            PurchaseDate = purchaseDate,
            PaymentAccountId = accountId,
            Modality = modality,
            InstallmentCount = Math.Max(1, installments)
        };
        var obs = BillingCycleCalculator.BuildObligationsForPurchase(dummy, acc);
        if (obs.Count == 0)
        {
            PurchasePreviewText = string.Empty;
            return;
        }

        var first = obs[0];
        var last = obs[^1];
        PurchasePreviewText = modality == PurchaseModality.Installments
            ? $"1ª parcela: {DomainPrimitives.FormatBrl(first.AmountCents)} em {first.DueDate:dd/MM/yyyy} | Última: {DomainPrimitives.FormatBrl(last.AmountCents)} em {last.DueDate:dd/MM/yyyy}"
            : $"Primeira cobrança: {DomainPrimitives.FormatBrl(first.AmountCents)} em {first.DueDate:dd/MM/yyyy}";
    }

    public async Task AddPaymentAccountAsync(
        string name,
        PaymentAccountKind kind,
        int dueDay,
        ClosingRuleKind closingRule,
        int closingValue,
        ClosingDayPurchaseRule closingDayBehavior)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var acc = new PaymentAccount
        {
            OwnerAccountId = await ResolveNewRecordOwnerAsync(),
            Name = name.Trim(),
            Kind = kind,
            DueDayOfMonth = Math.Clamp(dueDay, 1, 31),
            ClosingRuleKind = closingRule,
            ClosingDayOrOffset = Math.Clamp(closingValue, 1, 31),
            ClosingDayBehavior = closingDayBehavior
        };

        using var db = _vaultSession.CreateDbContext();
        db.PaymentAccounts.Add(acc);
        await db.SaveChangesAsync();

        var cycles = BillingCycleCalculator.PreviewNextCycles(acc, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime), 3);
        CyclePreviewText = "Próximos ciclos: " + string.Join(" | ", cycles.Select(c => $"fecha {c.ClosingDate:dd/MM}, vence {c.DueDate:dd/MM}"));

        await LoadFinanceAsync();
        StatusMessage = $"Conta '{acc.Name}' cadastrada.";
    }

    public async Task AddPurchaseAsync(
        string description,
        long totalCents,
        DateOnly purchaseDate,
        string? vendorName,
        Guid accountId,
        PurchaseModality modality,
        int installments = 1,
        DateOnly? explicitDueDate = null)
    {
        if (string.IsNullOrWhiteSpace(description) || totalCents <= 0) return;
        await _financeService.CreatePurchaseAsync(
            description, totalCents, purchaseDate, vendorName, accountId, modality, installments,
            explicitSingleDueDate: explicitDueDate);
        await LoadFinanceAsync();
        StatusMessage = "Compra registrada.";
    }

    public async Task SetInitialBalanceAsync(long amountCents, DateOnly asOfDate)
    {
        using var db = _vaultSession.CreateDbContext();
        db.BalanceSnapshots.Add(new BalanceSnapshot
        {
            OwnerAccountId = await ResolveNewRecordOwnerAsync(),
            AsOfDate = asOfDate,
            AmountCents = amountCents,
            CreatedAtUtc = _timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await LoadFinanceAsync();
        StatusMessage = "Saldo inicial registrado.";
    }

    public async Task AddExpectedIncomeAsync(string description, long amountCents, DateOnly expectedDate)
    {
        if (string.IsNullOrWhiteSpace(description) || amountCents <= 0) return;
        using var db = _vaultSession.CreateDbContext();
        db.ExpectedIncomes.Add(new ExpectedIncome
        {
            OwnerAccountId = await ResolveNewRecordOwnerAsync(),
            Description = description.Trim(),
            AmountCents = amountCents,
            ExpectedDate = expectedDate
        });
        await db.SaveChangesAsync();
        await LoadFinanceAsync();
        StatusMessage = "Recebimento prometido salvo.";
    }

    [RelayCommand]
    public async Task SettleObligationFullAsync(Guid obligationId)
    {
        using var db = _vaultSession.CreateDbContext();
        var ob = await InActiveContext(db.FinancialObligations).AsNoTracking().FirstOrDefaultAsync(o => o.Id == obligationId);
        if (ob is null || ob.RemainingCents <= 0) return;

        var res = await _financeService.SettleObligationAsync(
            obligationId, ob.RemainingCents, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime));
        StatusMessage = res.IsSuccess ? "Baixa registrada." : res.ErrorMessage;
        await LoadFinanceAsync();
    }

    [RelayCommand]
    public async Task ToggleIncludeExpectedIncomesAsync()
    {
        IncludeExpectedIncomes = !IncludeExpectedIncomes;
        await LoadFinanceAsync();
    }

    // --- Subscriptions & Notes ---

    public async Task AddSubscriptionAsync(
        string serviceName,
        string paidBy,
        bool isPaidBySelf,
        long amountCents,
        DateOnly nextRenewal,
        RecurrenceUnit periodUnit = RecurrenceUnit.Months,
        int periodInterval = 1)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return;
        await _subscriptionService.CreateSubscriptionAsync(
            serviceName, paidBy, isPaidBySelf, amountCents, nextRenewal, periodUnit, periodInterval,
            ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null);
        await LoadSubscriptionsAsync();
        StatusMessage = "Assinatura salva.";
    }

    public async Task AddNoteGroupAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        await _notesService.CreateGroupAsync(name, ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null);
        await LoadNotesAsync();
        StatusMessage = "Grupo criado.";
    }

    public async Task AddNoteAsync(string title, string body, Guid? groupId)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        var note = await _notesService.CreateNoteAsync(title, body, groupId,
            ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null);
        await LoadNotesAsync();
        SelectedNote = NotesList.FirstOrDefault(n => n.Id == note.Id);
        StatusMessage = "Nota criada.";
    }

    [RelayCommand]
    public async Task SaveSelectedNoteAsync()
    {
        if (SelectedNote is null) return;
        var note = SelectedNote;
        var id = note.Id;
        try
        {
            await _notesService.UpdateNoteAsync(note.Id, note.Title, note.Body, note.UpdatedAtUtc);
        }
        catch (InvalidOperationException ex)
        {
            StatusMessage = ex.Message;
            return;
        }
        _selectedNoteBaseline = string.Empty;
        await LoadNotesAsync();
        SelectedNote = NotesList.FirstOrDefault(n => n.Id == id);
        ResetInlineDirtyBaselines();
        StatusMessage = "Nota salva automaticamente.";
    }

    [RelayCommand]
    public async Task MoveNoteUpAsync(Guid noteId)
    {
        var idx = -1;
        NoteItem? target = null;
        for (var i = 0; i < NotesList.Count; i++)
        {
            if (NotesList[i].Id == noteId)
            {
                idx = i;
                target = NotesList[i];
                break;
            }
        }
        if (target is null || idx <= 0) return;

        await _notesService.MoveAndReorderNoteAsync(noteId, target.GroupId, idx - 1);
        await LoadNotesAsync();
    }

    [RelayCommand]
    public async Task MoveNoteDownAsync(Guid noteId)
    {
        var idx = -1;
        NoteItem? target = null;
        for (var i = 0; i < NotesList.Count; i++)
        {
            if (NotesList[i].Id == noteId)
            {
                idx = i;
                target = NotesList[i];
                break;
            }
        }
        if (target is null || idx < 0 || idx >= NotesList.Count - 1) return;

        await _notesService.MoveAndReorderNoteAsync(noteId, target.GroupId, idx + 1);
        await LoadNotesAsync();
    }

    public async Task MoveSelectedNoteToGroupAsync(Guid? groupId)
    {
        if (SelectedNote is null) return;
        var noteId = SelectedNote.Id;
        await _notesService.MoveAndReorderNoteAsync(noteId, groupId, 0);
        await LoadNotesAsync();
        SelectedNote = NotesList.FirstOrDefault(n => n.Id == noteId);
        IsNoteGroupManagerExpanded = false;
        StatusMessage = groupId.HasValue ? "Nota movida para o grupo selecionado." : "Nota removida do grupo (Sem grupo).";
    }

    [RelayCommand]
    public void RequestMoveSelectedNoteToGroup()
    {
        if (SelectedNote is null) return;
        if (SelectedNoteEditorGroup is null)
        {
            StatusMessage = "Selecione um grupo antes de mover a nota.";
            return;
        }

        var targetGroup = SelectedNoteEditorGroup;
        var noteTitle = SelectedNote.Title;
        OpenConfirmActionModal(
            "Alterar grupo da nota",
            $"Mover a nota '{noteTitle}' para o grupo '{targetGroup.Name}'?",
            [
                $"A nota passará a ser exibida na aba '{targetGroup.Name}' e agrupada sob este grupo.",
                "Você poderá reverter ou mover para outro grupo a qualquer momento."
            ],
            "Confirmar mudança",
            isDanger: false,
            () => MoveSelectedNoteToGroupAsync(targetGroup.Id));
    }

    [RelayCommand]
    public void RequestClearSelectedNoteGroup()
    {
        if (SelectedNote is null || !SelectedNote.GroupId.HasValue) return;
        var noteTitle = SelectedNote.Title;
        OpenConfirmActionModal(
            "Remover nota do grupo",
            $"Remover a nota '{noteTitle}' do grupo atual?",
            [
                "A nota continuará salva e visível na aba 'Todas' sob a categoria 'Gerais'.",
                "Nenhuma nota ou conteúdo será apagado."
            ],
            "Remover do grupo",
            isDanger: false,
            () => MoveSelectedNoteToGroupAsync(null));
    }

    [RelayCommand]
    public void RequestDeleteNote(NoteItem? note)
    {
        var target = note ?? SelectedNote;
        if (target is null) return;
        OpenConfirmActionModal(
            "Excluir nota",
            $"Deseja excluir permanentemente a nota '{target.Title}'?",
            [
                "O título e todo o conteúdo desta nota serão apagados do cofre local.",
                "Esta operação não pode ser desfeita."
            ],
            "Excluir nota",
            isDanger: true,
            () => DeleteNoteAsync(target.Id));
    }

    public async Task DeleteNoteAsync(Guid noteId)
    {
        var res = await _notesService.DeleteNoteAsync(noteId);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return;
        }
        if (SelectedNote?.Id == noteId) SelectedNote = null;
        await LoadNotesAsync();
        StatusMessage = "Nota excluída.";
    }

    [RelayCommand]
    public async Task RequestDeleteSelectedNoteGroupAsync()
    {
        if (!SelectedNoteGroupFilterId.HasValue)
        {
            StatusMessage = "Selecione a aba de um grupo específico para excluí-lo.";
            return;
        }

        var group = NoteGroups.FirstOrDefault(g => g.Id == SelectedNoteGroupFilterId.Value);
        if (group is null) return;

        using var db = _vaultSession.CreateDbContext();
        var noteCount = await InActiveContext(db.Notes).CountAsync(n => n.GroupId == group.Id && n.OwnerAccountId == group.OwnerAccountId);
        if (noteCount > 0)
        {
            OpenNoticeModal(
                "Grupo não pode ser excluído",
                $"O grupo '{group.Name}' ainda possui {noteCount} nota(s) dentro dele.",
                [
                    "Apenas grupos vazios podem ser excluídos para evitar perda acidental de anotações.",
                    "Mova as notas para outro grupo (ou para 'Sem grupo') ou exclua-as antes de apagar este grupo."
                ]);
            StatusMessage = $"O grupo '{group.Name}' possui {noteCount} nota(s) e não pode ser excluído.";
            return;
        }

        OpenConfirmActionModal(
            "Excluir grupo de notas",
            $"Deseja excluir o grupo vazio '{group.Name}'?",
            [
                "O grupo está vazio e será removido permanentemente da lista de abas."
            ],
            "Excluir grupo",
            isDanger: true,
            () => DeleteNoteGroupAsync(group.Id));
    }

    public async Task DeleteNoteGroupAsync(Guid groupId)
    {
        var res = await _notesService.DeleteGroupAsync(groupId);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return;
        }

        if (SelectedNoteGroupFilterId == groupId)
        {
            SelectedNoteGroupFilterId = null;
        }
        await LoadNotesAsync();
        StatusMessage = "Grupo de notas excluído.";
    }

    [RelayCommand]
    public void RequestDeleteObligation(FinancialObligation? ob)
    {
        if (ob is null) return;
        OpenConfirmActionModal(
            "Excluir lançamento financeiro",
            $"Deseja excluir '{ob.Description}' ({DomainPrimitives.FormatBrl(ob.AmountCents)})?",
            [
                "Remove este lançamento e eventuais baixas associadas da projeção do mês.",
                "Se for a última parcela da compra, a compra de origem também será removida.",
                "Alertas financeiros ligados a este vencimento serão limpos."
            ],
            "Excluir lançamento",
            isDanger: true,
            () => DeleteObligationAsync(ob.Id));
    }

    public async Task DeleteObligationAsync(Guid obligationId)
    {
        var res = await _financeService.DeleteObligationAsync(obligationId);
        StatusMessage = res.IsSuccess ? "Lançamento financeiro excluído." : res.ErrorMessage;
        await LoadFinanceAsync();
        await RefreshDashboardIndicatorsAsync();
    }

    [RelayCommand]
    public void RequestDeletePaymentAccount(PaymentAccount? acc)
    {
        if (acc is null) return;
        OpenConfirmActionModal(
            "Excluir conta ou cartão",
            $"Deseja excluir '{acc.Name}'?",
            [
                "Contas ou cartões que possuam compras/obrigações vinculadas não podem ser excluídos."
            ],
            "Excluir conta",
            isDanger: true,
            () => DeletePaymentAccountAsync(acc.Id));
    }

    public async Task DeletePaymentAccountAsync(Guid accountId)
    {
        var res = await _financeService.DeletePaymentAccountAsync(accountId);
        StatusMessage = res.IsSuccess ? "Conta/cartão excluído." : res.ErrorMessage;
        await LoadFinanceAsync();
    }

    [RelayCommand]
    public void RequestDeleteSubscription(SubscriptionItem? sub)
    {
        if (sub is null) return;
        OpenConfirmActionModal(
            "Excluir assinatura",
            $"Deseja excluir a assinatura '{sub.ServiceName}'?",
            [
                "Remove a assinatura, seu histórico de observações e alertas de renovação associados."
            ],
            "Excluir assinatura",
            isDanger: true,
            () => DeleteSubscriptionAsync(sub.Id));
    }

    public async Task DeleteSubscriptionAsync(Guid subscriptionId)
    {
        var res = await _subscriptionService.DeleteSubscriptionAsync(subscriptionId);
        if (SelectedSubscription?.Id == subscriptionId) SelectedSubscription = null;
        StatusMessage = res.IsSuccess ? "Assinatura excluída." : res.ErrorMessage;
        await LoadSubscriptionsAsync();
        await RefreshDashboardIndicatorsAsync();
    }

    // --- Alerts & Settings ---

    [RelayCommand]
    public async Task OpenTodayItemAsync(TodayAttentionItem? item)
    {
        if (item is null) return;
        await OpenAlertOriginAsync(new AlertItem
        {
            SourceKind = item.SourceKind,
            SourceEntityId = item.SourceEntityId,
            SecondaryAccountId = item.SecondaryAccountId,
            OccurrenceDate = item.Date
        });
    }

    [RelayCommand]
    public async Task OpenTodayBirthdayAsync(TodayBirthdayCard? card)
    {
        if (card is null) return;
        await NavigateAsync(AppSection.People);
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == card.PersonId);
    }

    [RelayCommand]
    public async Task OpenTodayBirthdaysShortcutAsync()
    {
        var first = TodayBirthdays.FirstOrDefault();
        await NavigateAsync(AppSection.People);
        if (first is not null && TodayBirthdays.Count == 1)
        {
            SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == first.PersonId);
        }
    }

    [RelayCommand]
    public async Task RemoveAlertAsync(Guid alertId)
    {
        var res = await _alertEngine.RemoveAlertAsync(alertId, "Removido manualmente pelo usuário.");
        StatusMessage = res.IsSuccess ? "Pendência removida." : res.ErrorMessage;
        await LoadAlertsAsync();
    }

    [RelayCommand]
    public async Task UnmutePersonAsync(Guid personId)
    {
        await _alertEngine.MutePersonBirthdaysAsync(personId, false);
        await LoadSettingsAsync();
        StatusMessage = "Aniversários reativados.";
    }

    public void StageGoogleOAuthDraft(string? clientId, string? clientSecret, bool fromJson = false)
    {
        _pendingGoogleOAuthClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        _pendingGoogleOAuthClientSecret = string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim();
        HasPendingGoogleOAuthDraft = _pendingGoogleOAuthClientId is not null || _pendingGoogleOAuthClientSecret is not null;
        IsGoogleOAuthDraftFromJson = fromJson && HasPendingGoogleOAuthDraft;
        RefreshGoogleOAuthStatus();
    }

    [RelayCommand]
    public void DiscardPendingGoogleOAuthDraft()
    {
        var hadDraft = HasPendingGoogleOAuthDraft || _pendingGoogleOAuthClientId is not null || _pendingGoogleOAuthClientSecret is not null;
        _pendingGoogleOAuthClientId = null;
        _pendingGoogleOAuthClientSecret = null;
        HasPendingGoogleOAuthDraft = false;
        IsGoogleOAuthDraftFromJson = false;
        RefreshGoogleOAuthStatus();
        if (hadDraft)
        {
            GoogleOAuthDraftCleared?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RequestDiscardOAuthDraftOnClose(Action continueCloseAction)
    {
        OpenConfirmActionModal(
            "Descartar credencial não conectada?",
            "Existem dados de credencial OAuth preenchidos que ainda não foram conectados a uma conta Google.",
            [
                "A credencial só é salva automaticamente após concluir 'Conectar Google' com sucesso.",
                "Ao sair agora, os dados preenchidos e não conectados serão descartados."
            ],
            "Descartar e sair",
            isDanger: true,
            () =>
            {
                DiscardPendingGoogleOAuthDraft();
                continueCloseAction();
                return Task.CompletedTask;
            });
    }

    [RelayCommand]
    public void RequestRemoveGoogleOAuthCredential()
    {
        if (ConnectedAccounts.Count > 0)
        {
            OpenNoticeModal(
                "Contas Google conectadas",
                "Remova as contas Google vinculadas antes de apagar as credenciais OAuth.",
                [
                    "A remoção de cada conta revisa e apaga somente a cópia local pertencente àquela conta.",
                    "Depois que não houver contas vinculadas, as credenciais OAuth poderão ser removidas deste cofre."
                ]);
            return;
        }
        if (!HasSavedGoogleOAuthCredentials) return;

        var bullets = new List<string>
        {
            "Remove permanentemente o Client ID e o Client Secret criptografados no cofre."
        };
        bullets.Add("Para vincular novas contas Google depois, basta preencher ou importar uma nova credencial e conectar.");

        OpenConfirmActionModal(
            "Remover credencial OAuth",
            "Deseja remover a credencial OAuth do aplicativo salva neste cofre?",
            bullets,
            "Remover credencial",
            isDanger: true,
            RemoveGoogleOAuthCredentialAsync);
    }

    public async Task RemoveGoogleOAuthCredentialAsync()
    {
        await _googleSync.RemoveOAuthCredentialsAsync();
        DiscardPendingGoogleOAuthDraft();
        await LoadSettingsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = "Credencial OAuth removida do cofre.";
    }

    public async Task ImportGoogleOAuthJsonAsync(string filePath)
    {
        var json = await System.IO.File.ReadAllTextAsync(filePath);
        if (!MeridianDesk.Infrastructure.Google.GoogleOAuthDesktopAdapter.TryParseClientSecretsJson(json, out var clientId, out var clientSecret))
        {
            StatusMessage = "Arquivo JSON OAuth inválido. Use o JSON baixado do Google Cloud Console (Desktop App).";
            return;
        }

        GoogleOAuthDraftCleared?.Invoke(this, EventArgs.Empty);
        StageGoogleOAuthDraft(clientId, clientSecret, fromJson: true);
        StatusMessage = "Credencial JSON carregada e oculta. Clique em 'Conectar Google' para validar e salvar automaticamente.";
    }

    [RelayCommand]
    public async Task ConnectGoogleAccountAsync()
    {
        if (!ConnectGoogleScopeContacts && !ConnectGoogleScopeCalendar && !ConnectGoogleScopeTasks)
        {
            StatusMessage = "Selecione ao menos um serviço (Contatos, Agenda ou Tarefas) antes de conectar.";
            return;
        }

        if (HasPendingGoogleOAuthDraft && string.IsNullOrWhiteSpace(_pendingGoogleOAuthClientId))
        {
            IsGoogleOAuthPanelExpanded = true;
            StatusMessage = HasSavedGoogleOAuthCredentials
                ? "Para substituir a credencial atual, informe também o novo Client ID (ou importe o arquivo JSON completo)."
                : "Informe o Client ID OAuth (ou importe o arquivo JSON) antes de conectar.";
            return;
        }

        var pendingCredentials = !string.IsNullOrWhiteSpace(_pendingGoogleOAuthClientId)
            ? new MeridianDesk.Core.Ports.GoogleOAuthClientCredentials(_pendingGoogleOAuthClientId, _pendingGoogleOAuthClientSecret)
            : null;

        try
        {
            var scopes = new List<string> { "openid", "email", "profile" };
            if (ConnectGoogleScopeContacts) scopes.Add("https://www.googleapis.com/auth/contacts");
            if (ConnectGoogleScopeCalendar) scopes.Add("https://www.googleapis.com/auth/calendar");
            if (ConnectGoogleScopeTasks) scopes.Add("https://www.googleapis.com/auth/tasks");

            var res = await _googleSync.ConnectAccountAsync(
                scopes,
                enableContacts: ConnectGoogleScopeContacts,
                enableCalendar: ConnectGoogleScopeCalendar,
                enableTasks: ConnectGoogleScopeTasks,
                pendingCredentials: pendingCredentials,
                enableMeridianDataBackup: ConnectGoogleEnableMeridianDataBackup,
                oauthProfileId: pendingCredentials is null ? SelectedOAuthProfile?.Id : null);

            if (!res.IsSuccess)
            {
                if (!IsGoogleOAuthConfigured && !HasPendingGoogleOAuthDraft)
                {
                    IsGoogleOAuthPanelExpanded = true;
                }
                StatusMessage = res.ErrorMessage;
                return;
            }

            var savedNewCred = pendingCredentials is not null;
            DiscardPendingGoogleOAuthDraft();
            IsGoogleOAuthPanelExpanded = false;
            await LoadSettingsAsync();
            if (savedNewCred)
            {
                HasSavedGoogleOAuthCredentials = true;
                RefreshGoogleOAuthStatus();
            }
            await RefreshSyncAuditIndicatorsAsync();
            StatusMessage = savedNewCred
                ? $"Conta Google '{res.Value!.Email}' conectada e credencial salva com segurança."
                : $"Conta Google '{res.Value!.Email}' conectada.";
        }
        catch (Exception ex)
        {
            if (!IsGoogleOAuthConfigured && !HasPendingGoogleOAuthDraft)
            {
                IsGoogleOAuthPanelExpanded = true;
            }
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    public async Task SetGoogleContactsAccountAsync(ConnectedAccount? account)
    {
        if (account is null) return;
        await ToggleAccountContactsSyncAsync(account);
    }

    [RelayCommand]
    public async Task ToggleAccountContactsSyncAsync(ConnectedAccount? account)
    {
        if (account is null) return;
        var enabled = !account.EnableContactsSync;
        if (!enabled)
        {
            RequestDisableGoogleService(account, "Contatos", () => SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Contact, enabled: false));
            return;
        }
        await SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Contact, enabled: true);
    }

    [RelayCommand]
    public async Task ToggleAccountCalendarSyncAsync(ConnectedAccount? account)
    {
        if (account is null) return;
        var enabled = !account.EnableCalendarSync;
        if (!enabled)
        {
            RequestDisableGoogleService(account, "Agenda", () => SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Event, enabled: false));
            return;
        }
        await SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Event, enabled: true);
    }

    [RelayCommand]
    public async Task ToggleAccountTasksSyncAsync(ConnectedAccount? account)
    {
        if (account is null) return;
        var enabled = !account.EnableTasksSync;
        if (!enabled)
        {
            RequestDisableGoogleService(account, "Tarefas", () => SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Task, enabled: false));
            return;
        }
        await SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Task, enabled: true);
    }

    private void RequestDisableGoogleService(ConnectedAccount account, string service, Func<Task> onConfirm) =>
        OpenConfirmActionModal(
            $"Desativar {service}",
            $"Desativar a sincronização de {service} para {account.Email}?",
            [
                "Os dados locais deste serviço serão preservados.",
                "Esta conta deixará de receber dados novos e de enviar alterações até o serviço ser reativado.",
                "Registros pendentes poderão permanecer somente neste cofre; a Auditoria indicará que a sincronização está desabilitada."
            ],
            $"Desativar {service}",
            isDanger: true,
            onConfirm);

    private async Task SetAccountSyncServiceAsync(ConnectedAccount account, SyncAuditDomainKind domain, bool enabled)
    {
        await using var accountOperation = await _accountOperationCoordinator.AcquireAsync([account.Id]);
        using (var db = _vaultSession.CreateDbContext())
        {
            var target = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == account.Id);
            if (target is null) return;
            switch (domain)
            {
                case SyncAuditDomainKind.Contact: target.EnableContactsSync = enabled; break;
                case SyncAuditDomainKind.Event: target.EnableCalendarSync = enabled; break;
                case SyncAuditDomainKind.Task: target.EnableTasksSync = enabled; break;
                default: throw new ArgumentOutOfRangeException(nameof(domain));
            }
            await db.SaveChangesAsync();
        }

        await LoadSettingsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        var updated = ConnectedAccounts.FirstOrDefault(item => item.Id == account.Id) ?? account;
        var (service, scope) = domain switch
        {
            SyncAuditDomainKind.Contact => ("Contatos", "contacts"),
            SyncAuditDomainKind.Event => ("Agenda", "calendar"),
            SyncAuditDomainKind.Task => ("Tarefas", "tasks"),
            _ => throw new ArgumentOutOfRangeException(nameof(domain))
        };
        var needsReauth = enabled && !string.IsNullOrWhiteSpace(updated.GrantedScopes) &&
                          !updated.GrantedScopes.Contains(scope, StringComparison.OrdinalIgnoreCase);
        StatusMessage = needsReauth
            ? $"{service} marcado para '{updated.Email}'. Clique em 'Conectar Google' com {service} selecionado para autorizar o escopo no navegador."
            : enabled
                ? $"Serviço {service} habilitado para '{updated.Email}'."
                : $"Serviço {service} desativado para '{updated.Email}'.";
    }

    [RelayCommand]
    public async Task GoToPendingMetaReviewAsync()
    {
        await NavigateAsync(AppSection.People);
    }

    // --- Sincronização e Auditoria (3-Way Base vs Local vs Google Cloud) ---

    public async Task RefreshSyncAuditIndicatorsAsync(SyncAuditOverview? precomputed = null)
    {
        if (IsLocked || !_vaultSession.IsVaultOpened) return;
        var overview = precomputed ?? await BuildActiveAuditOverviewAsync();
        ApplyOverviewCounters(overview);
        if (CurrentSection == AppSection.SyncAudit)
        {
            PopulateSyncAuditCollections(overview);
        }
    }

    public async Task LoadSyncAuditAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened) return;
        ShowChangeHistoryTab = false;
        ShowTransferOperationsTab = false;
        var overview = await BuildActiveAuditOverviewAsync();
        ApplyOverviewCounters(overview);
        PopulateSyncAuditCollections(overview);
    }

    private Task<SyncAuditOverview> BuildActiveAuditOverviewAsync() => ActiveOwnerContext.Kind switch
    {
        OwnerContextKind.Local => Task.FromResult(new SyncAuditOverview(0, 0, 0, false, false, null, "Contexto Local: sincronização Google desativada.", [], [])),
        OwnerContextKind.Account when ActiveOwnerContext.AccountId.HasValue => _googleSync.BuildAuditOverviewAsync(ActiveOwnerContext.AccountId.Value),
        _ => _googleSync.BuildAuditOverviewAsync()
    };

    private void ApplyOverviewCounters(SyncAuditOverview overview)
    {
        SyncAuditReadyCount = overview.TotalReadyToPush;
        SyncAuditConflictCount = overview.TotalConflicts;
        SyncAuditSyncedCount = overview.TotalSynced;
        HasSyncConflicts = overview.IsSyncBlocked;
        HasGoogleAccountsConnected = overview.HasConnectedAccounts;
        SyncBlockReason = overview.BlockReason;
        SyncLastGlobalSummary = overview.LastGlobalSyncSummary;

        SyncAuditBadge = overview.TotalConflicts > 0
            ? $"! {overview.TotalConflicts}"
            : overview.TotalReadyToPush > 0
                ? overview.TotalReadyToPush.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

        UpdateDomainBadgesFromEntries(overview.Entries);
    }

    private void UpdateDomainBadgesFromEntries(IReadOnlyList<SyncAuditEntry> entries)
    {
        static string FormatDomainBadge(IEnumerable<SyncAuditEntry> items)
        {
            var list = items.ToList();
            var conflicts = list.Count(e => e.IsConflict);
            if (conflicts > 0) return $"! {conflicts}";
            var ready = list.Count(e => e.IsReadyToPush);
            return ready > 0 ? ready.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }

        SyncAuditContactsBadgeCount = FormatDomainBadge(entries.Where(e => e.Domain == SyncAuditDomainKind.Contact));
        SyncAuditEventsBadgeCount = FormatDomainBadge(entries.Where(e => e.Domain == SyncAuditDomainKind.Event));
        SyncAuditTasksBadgeCount = FormatDomainBadge(entries.Where(e => e.Domain == SyncAuditDomainKind.Task));
        UpdateActiveDomainCounters(entries);
    }

    private void UpdateActiveDomainCounters(IEnumerable<SyncAuditEntry>? source = null)
    {
        var entries = (source ?? SyncAuditEntries).ToList();
        IEnumerable<SyncAuditEntry> scoped = SyncAuditDomainFilter switch
        {
            "Contact" => entries.Where(e => e.Domain == SyncAuditDomainKind.Contact),
            "Event" => entries.Where(e => e.Domain == SyncAuditDomainKind.Event),
            "Task" => entries.Where(e => e.Domain == SyncAuditDomainKind.Task),
            _ => entries
        };

        var list = scoped.ToList();
        ActiveDomainConflictCount = list.Count(e => e.IsConflict);
        ActiveDomainReadyCount = list.Count(e => e.IsReadyToPush);
        ActiveDomainActionableCount = ActiveDomainConflictCount + ActiveDomainReadyCount;
        ActiveDomainSyncedCount = list.Count(e => e.State == SyncAuditItemState.Synced);
        ActiveDomainAllCount = list.Count;
        ActiveDomainHasConflicts = ActiveDomainConflictCount > 0;

        var domainTitle = SyncAuditDomainFilter switch
        {
            "Event" => "Agenda",
            "Task" => "Tarefas",
            _ => "Contatos"
        };
        ActiveDomainSyncButtonLabel = ActiveDomainConflictCount > 0
            ? $"Sincronizar {domainTitle} ({ActiveDomainConflictCount} conflito(s))"
            : ActiveDomainReadyCount > 0
                ? $"Sincronizar {domainTitle} ({ActiveDomainReadyCount})"
                : $"Sincronizar {domainTitle}";
    }

    private void PopulateSyncAuditCollections(SyncAuditOverview overview)
    {
        var prevSelectedId = SelectedSyncAuditEntry?.EntityId;
        var prevSelectedDomain = SelectedSyncAuditEntry?.Domain;

        SyncModuleSummaries.Clear();
        foreach (var row in overview.ModuleRows)
        {
            SyncModuleSummaries.Add(row);
        }

        SyncAuditEntries.Clear();
        foreach (var entry in overview.Entries)
        {
            SyncAuditEntries.Add(entry);
        }

        RebuildFilteredSyncAuditEntries();

        if (prevSelectedId.HasValue && prevSelectedDomain.HasValue)
        {
            SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault(
                e => e.EntityId == prevSelectedId.Value && e.Domain == prevSelectedDomain.Value);
        }

        SelectedSyncAuditEntry ??= FilteredSyncAuditEntries.FirstOrDefault(e => e.IsConflict)
                                   ?? FilteredSyncAuditEntries.FirstOrDefault(e => e.IsReadyToPush);
    }

    private void RebuildFilteredSyncAuditEntries()
    {
        UpdateActiveDomainCounters();

        IEnumerable<SyncAuditEntry> query = SyncAuditEntries;

        query = SyncAuditStateFilter switch
        {
            "Conflicts" => query.Where(e => e.IsConflict),
            "Ready" => query.Where(e => e.IsReadyToPush),
            "Synced" => query.Where(e => e.State == SyncAuditItemState.Synced),
            "All" => query,
            _ => query.Where(e => e.IsConflict || e.IsReadyToPush) // "Actionable"
        };

        query = SyncAuditDomainFilter switch
        {
            "Contact" => query.Where(e => e.Domain == SyncAuditDomainKind.Contact),
            "Event" => query.Where(e => e.Domain == SyncAuditDomainKind.Event),
            "Task" => query.Where(e => e.Domain == SyncAuditDomainKind.Task),
            _ => query
        };

        FilteredSyncAuditEntries.Clear();
        foreach (var item in query)
        {
            FilteredSyncAuditEntries.Add(item);
        }
    }

    [RelayCommand]
    public void SetSyncAuditStateFilter(string mode)
    {
        SyncAuditStateFilter = string.IsNullOrWhiteSpace(mode) ? "Actionable" : mode;
        RebuildFilteredSyncAuditEntries();
        SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
    }

    [RelayCommand]
    public void SetSyncAuditDomainFilter(string domain)
    {
        SyncAuditDomainFilter = string.IsNullOrWhiteSpace(domain) ? "Contact" : domain;
        RebuildFilteredSyncAuditEntries();
        SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault(e => e.IsConflict)
                                   ?? FilteredSyncAuditEntries.FirstOrDefault(e => e.IsReadyToPush)
                                   ?? FilteredSyncAuditEntries.FirstOrDefault();
    }

    [RelayCommand]
    public async Task SyncActiveAuditDomainAsync()
    {
        if (IsSyncingGoogle) return;

        var domain = SyncAuditDomainFilter switch
        {
            "Event" => SyncAuditDomainKind.Event,
            "Task" => SyncAuditDomainKind.Task,
            _ => SyncAuditDomainKind.Contact
        };
        var domainLabel = domain switch
        {
            SyncAuditDomainKind.Event => "Agenda",
            SyncAuditDomainKind.Task => "Tarefas",
            _ => "Contatos"
        };

        try
        {
            IsSyncingGoogle = true;
            var preCheck = await BuildActiveAuditOverviewAsync();
            if (!preCheck.HasConnectedAccounts)
            {
                StatusMessage = "Nenhuma conta Google conectada.";
                return;
            }

            var domainConflicts = preCheck.Entries.Where(e => e.Domain == domain && e.IsConflict).ToList();
            if (domainConflicts.Count > 0)
            {
                await RefreshSyncAuditIndicatorsAsync(preCheck);
                SyncAuditStateFilter = "Conflicts";
                RebuildFilteredSyncAuditEntries();
                SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
                StatusMessage = $"{domainLabel} bloqueada: resolva os {domainConflicts.Count} conflito(s) de {domainLabel} antes de sincronizar este módulo.";
                return;
            }

            var currentOwner = ActiveOwnerContext;
            if (currentOwner.Kind == OwnerContextKind.Local)
            {
                StatusMessage = "O contexto Local não envia dados para o Google.";
                return;
            }
            var reports = currentOwner.Kind == OwnerContextKind.Account && currentOwner.AccountId.HasValue
                ? new[] { await _googleSync.SyncDomainForAccountAsync(currentOwner.AccountId.Value, domain) }
                : await _googleSync.SyncDomainAsync(domain);
            await RefreshCurrentSectionAsync();
            var postOverview = await BuildActiveAuditOverviewAsync();
            await RefreshSyncAuditIndicatorsAsync(postOverview);

            var postDomainConflicts = postOverview.Entries.Count(e => e.Domain == domain && e.IsConflict);
            if (reports.Any(r => r.BlockedByConflicts) || postDomainConflicts > 0)
            {
                SyncAuditStateFilter = "Conflicts";
                RebuildFilteredSyncAuditEntries();
                SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
                StatusMessage = $"{domainLabel} bloqueada por {postDomainConflicts} conflito(s) detectado(s) na nuvem Google.";
                return;
            }

            var err = reports.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorMessage));
            if (err is not null)
            {
                StatusMessage = $"Erro ao sincronizar {domainLabel} ({err.Email}): {err.ErrorMessage}";
                return;
            }

            var pushed = reports.Sum(r => r.OutboxProcessed);
            var pulled = reports.Sum(r => r.ContactsPulled + r.EventsPulled + r.TasksPulled);
            StatusMessage = $"{domainLabel} sincronizada: {pushed} enviado(s), {pulled} verificado(s).";
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    [RelayCommand]
    public async Task CheckGoogleCloudUpdatesAsync()
    {
        if (IsSyncingGoogle) return;
        if (ActiveOwnerContext.Kind == OwnerContextKind.Local)
        {
            StatusMessage = "O contexto Local não consulta nem sincroniza dados Google.";
            return;
        }
        try
        {
            IsSyncingGoogle = true;
            var reports = ActiveOwnerContext.Kind == OwnerContextKind.Account && ActiveOwnerContext.AccountId.HasValue
                ? new[] { await _googleSync.CheckAccountCloudUpdatesOnlyAsync(ActiveOwnerContext.AccountId.Value) }
                : await _googleSync.CheckCloudUpdatesOnlyAsync();
            await LoadSyncAuditAsync();

            if (reports.Count == 0)
            {
                StatusMessage = "Nenhuma conta Google conectada.";
                return;
            }

            var conflicts = SyncAuditConflictCount;
            var pulled = reports.Sum(r => r.ContactsPulled + r.EventsPulled + r.TasksPulled);
            if (conflicts > 0)
            {
                SyncAuditStateFilter = "Conflicts";
                RebuildFilteredSyncAuditEntries();
                SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
                StatusMessage = $"Verificação concluída: {conflicts} conflito(s) bloqueando sincronização.";
            }
            else
            {
                var err = reports.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorMessage));
                StatusMessage = err is not null
                    ? $"Erro ao verificar {err.Email}: {err.ErrorMessage}"
                    : $"Nuvem verificada: {pulled} item(ns) lido(s), nenhum conflito detectado.";
            }
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    [RelayCommand]
    public async Task PushSelectedAuditItemAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || IsSyncingGoogle) return;

        try
        {
            IsSyncingGoogle = true;
            var res = await _googleSync.PushSingleAuditEntryAsync(target);
            await LoadSyncAuditAsync();
            StatusMessage = res.IsSuccess
                ? $"'{target.Title}' enviado e sincronizado com {target.AccountEmail}."
                : res.ErrorMessage;
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    [RelayCommand]
    public void RequestRevertAuditItem(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.CanRevertToGoogleBase) return;

        OpenConfirmActionModal(
            "Descartar alterações locais",
            $"Reverter '{target.Title}' exatamente para o dado original vindo do Google?",
            [
                "Suas edições locais ainda não enviadas neste item serão descartadas.",
                "O registro voltará ao estado original da última sincronização com o Google."
            ],
            "Reverter para original",
            isDanger: true,
            async () =>
            {
                var res = await _googleSync.RevertLocalChangesToBaseAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
                await LoadSyncAuditAsync();
                StatusMessage = res.IsSuccess
                    ? $"'{target.Title}' revertido para a versão original do Google."
                    : res.ErrorMessage;
            });
    }

    [RelayCommand]
    public async Task KeepAuditContactLocalOnlyAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || target.Domain != SyncAuditDomainKind.Contact) return;

        var res = await _googleSync.SetContactExcludeFromGoogleAsync(target.EntityId, exclude: true);
        await LoadSyncAuditAsync();
        StatusMessage = res.IsSuccess
            ? $"Contato '{target.Title}' marcado para permanecer apenas no cofre local."
            : res.ErrorMessage;
    }

    [RelayCommand]
    public async Task ResolveConflictKeepLocalAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.IsConflict) return;

        var res = await _googleSync.ResolveConflictKeepLocalAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
        await LoadSyncAuditAsync();
        StatusMessage = res.IsSuccess
            ? $"Conflito resolvido em '{target.Title}': sua versão local foi mantida e está pronta para envio."
            : res.ErrorMessage;
    }

    [RelayCommand]
    public async Task ResolveConflictUseGoogleAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.IsConflict) return;

        var res = await _googleSync.ResolveConflictUseRemoteAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
        await LoadSyncAuditAsync();
        StatusMessage = res.IsSuccess
            ? $"Conflito resolvido em '{target.Title}': versão da nuvem Google aplicada localmente."
            : res.ErrorMessage;
    }

    [RelayCommand]
    public async Task ResolveConflictMergeAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.IsConflict) return;

        var res = await _googleSync.ResolveConflictMergeAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
        await LoadSyncAuditAsync();
        StatusMessage = res.IsSuccess
            ? $"Conflito mesclado em '{target.Title}': dados combinados e prontos para envio à nuvem."
            : res.ErrorMessage;
    }

    [RelayCommand]
    public async Task OpenAuditItemOriginAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null) return;

        switch (target.Domain)
        {
            case SyncAuditDomainKind.Contact:
                await NavigateAsync(AppSection.People);
                SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == target.EntityId);
                break;
            case SyncAuditDomainKind.Event:
                ShowTasksTabInSchedule = false;
                await NavigateAsync(AppSection.Schedule);
                SelectedEvent = EventsList.FirstOrDefault(e => e.Id == target.EntityId);
                if (SelectedEvent is not null)
                {
                    OpenEditEventModal(SelectedEvent);
                }
                break;
            case SyncAuditDomainKind.Task:
                ShowTasksTabInSchedule = true;
                await NavigateAsync(AppSection.Schedule);
                SelectedTask = TasksList.FirstOrDefault(t => t.Id == target.EntityId);
                break;
        }
    }

    [RelayCommand]
    public async Task RequestDisconnectGoogleAccountAsync(ConnectedAccount? account)
    {
        if (account is null) return;
        if (_accountRemovalService is null)
        {
            StatusMessage = "A remoção segura da conta não está disponível nesta sessão.";
            return;
        }
        var report = await _accountRemovalService.PreviewAsync(account.Id);
        if (report is not null) PresentGoogleAccountRemovalReview(report);
    }

    public async Task DisconnectGoogleAccountAsync(Guid accountId)
    {
        if (_accountRemovalService is null)
        {
            StatusMessage = "A remoção segura da conta não está disponível nesta sessão.";
            return;
        }
        var report = await _accountRemovalService.PreviewAsync(accountId);
        if (report is not null) PresentGoogleAccountRemovalReview(report);
    }

    private void PresentGoogleAccountRemovalReview(GoogleAccountRemovalReport report)
    {
        var impact = new List<string>
        {
            $"Remove do cofre local os dados pertencentes a {report.Email}: {report.OwnedContacts} contatos, {report.OwnedEvents} eventos, {report.OwnedTasks} tarefas e {report.MeridianOnlyRecords} registros Meridian.",
            "Nenhum dado nativo ou Meridian será apagado ou alterado na conta Google.",
            "Outras contas e os registros Locais serão preservados."
        };
        if (report.PendingCount > 0)
            impact.Insert(0,
                $"{report.PendingCount} itens pendentes serão descartados: contatos {report.PendingContacts}, eventos {report.PendingEvents}, tarefas {report.PendingTasks}, dados Meridian {report.PendingPrivateRecords}, segmentos de tempo {report.PendingFocusTimeSegments}, transferências {report.PendingTransfers}, fila Google {report.PendingOutboxItems}, exclusões pendentes {report.PendingRecordDeletions}.");
        OpenConfirmActionModal(
            "Remover conta Google",
            $"Remover '{report.Email}' e os dados desta conta do cofre Meridian?",
            impact,
            report.PendingCount > 0 ? "Remover e descartar pendências" : "Remover conta",
            isDanger: true,
            async () => await ConfirmGoogleAccountRemovalAsync(report));
    }

    private async Task ConfirmGoogleAccountRemovalAsync(GoogleAccountRemovalReport approvedReport)
    {
        if (_accountRemovalService is null) return;
        var result = await _accountRemovalService.RemoveLocallyAsync(
            approvedReport.AccountId,
            discardPending: approvedReport.PendingCount > 0,
            approvedReport: approvedReport);
        if (!result.Removed)
        {
            if (result.NeedsDiscardConfirmation && result.Report is not null)
            {
                PresentGoogleAccountRemovalReview(result.Report);
                StatusMessage = result.Message ?? "O impacto da remoção mudou. Revise a nova confirmação.";
            }
            else
            {
                StatusMessage = result.Message ?? "A conta não foi removida.";
            }
            return;
        }
        await LoadSettingsAsync();
        await RefreshOwnerContextsAsync();
        StatusMessage = result.Message ?? "Conta e dados locais removidos.";
    }

    [RelayCommand]
    public async Task RenameGoogleAccountAsync(ConnectedAccount? account)
    {
        if (account is null) return;
        using var db = _vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == account.Id);
        if (current is null) return;
        current.UserLabel = string.IsNullOrWhiteSpace(account.UserLabel) ? null : account.UserLabel.Trim();
        await db.SaveChangesAsync();
        await RefreshOwnerContextsAsync();
        StatusMessage = "Nome de exibição da conta atualizado.";
    }

    [RelayCommand]
    public Task ToggleAccountMeridianBackupAsync(ConnectedAccount? account)
    {
        if (account is null) return Task.CompletedTask;
        var next = !account.EnableMeridianDataBackup;
        var subtitle = next
            ? $"Ativar cópia criptografada dos dados Meridian pertencentes a {account.Email} na nuvem?"
            : $"Desativar a cópia criptografada deixará os registros Meridian de {account.Email} somente neste cofre.";
        var bullets = next
            ? new[]
            {
                "Os dados dos domínios privados habilitados passam a ser protegidos e publicados no Drive appDataFolder na próxima sincronização.",
                "Contatos, Agenda e Tarefas nativos do Google continuam independentes."
            }
            : new[]
            {
                "Os registros existentes neste cofre permanecem preservados localmente.",
                "A cópia remota existente no Google Drive não será apagada.",
                "Novas edições privadas desta conta não serão enviadas até reativação."
            };
        OpenConfirmActionModal(
            "Backup Meridian na nuvem",
            subtitle,
            bullets,
            next ? "Ativar backup Meridian" : "Desativar backup Meridian",
            isDanger: !next,
            async () =>
            {
                using var db = _vaultSession.CreateDbContext();
                var current = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == account.Id);
                if (current is null) return;
                current.EnableMeridianDataBackup = next;
                await db.SaveChangesAsync();
                await LoadSettingsAsync();
                StatusMessage = next ? "Backup Meridian habilitado; envie os dados na próxima sincronização." : "Backup Meridian desabilitado.";
            });
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task ToggleAccountFinanceBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "financeiro", x => x.EnableFinanceBackup, (x, value) => x.EnableFinanceBackup = value);

    [RelayCommand]
    public Task ToggleAccountSubscriptionsBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "assinaturas", x => x.EnableSubscriptionsBackup, (x, value) => x.EnableSubscriptionsBackup = value);

    [RelayCommand]
    public Task ToggleAccountNotesBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "notas", x => x.EnableNotesBackup, (x, value) => x.EnableNotesBackup = value);

    [RelayCommand]
    public Task ToggleAccountFocusTimeBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "tempo do Dock", x => x.EnableFocusTimeBackup, (x, value) => x.EnableFocusTimeBackup = value);

    private async Task ToggleAccountPrivateDomainAsync(
        ConnectedAccount? account,
        string domainLabel,
        Func<ConnectedAccount, bool> isEnabled,
        Action<ConnectedAccount, bool> setEnabled)
    {
        if (account is null) return;
        using var db = _vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.FirstOrDefaultAsync(x => x.Id == account.Id);
        if (current is null) return;
        var next = !isEnabled(current);
        var count = domainLabel switch
        {
            "financeiro" => await db.FinancialObligations.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.ExpectedIncomes.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.PaymentAccounts.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.Purchases.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.BalanceSnapshots.CountAsync(x => x.OwnerAccountId == current.Id),
            "assinaturas" => await db.Subscriptions.CountAsync(x => x.OwnerAccountId == current.Id),
            "notas" => await db.Notes.CountAsync(x => x.OwnerAccountId == current.Id) + await db.NoteGroups.CountAsync(x => x.OwnerAccountId == current.Id),
            _ => await db.FocusTimeSegments.CountAsync(x => x.OwnerAccountId == current.Id)
        };
        var master = current.EnableMeridianDataBackup ? "A cópia Meridian geral está ativada." : "A cópia Meridian geral está desativada; esta opção não a reativa.";
        var subtitle = next
            ? $"Ativar a cópia criptografada de {domainLabel} para {current.Email}?"
            : $"Desativar a cópia criptografada de {domainLabel} para {current.Email}?";
        var bullets = next
            ? new[] { $"{count} registro(s) deste domínio poderão entrar na próxima sincronização.", master }
            : new[]
            {
                $"{count} registro(s) passarão a existir somente neste cofre e deixarão de ser baixados/publicados neste domínio.",
                "A cópia remota atual não será apagada.",
                master
            };
        OpenConfirmActionModal(
            $"Cópia Meridian: {domainLabel}",
            subtitle,
            bullets,
            next ? $"Ativar {domainLabel}" : $"Desativar {domainLabel}",
            isDanger: !next,
            async () =>
            {
                using var saveDb = _vaultSession.CreateDbContext();
                var tracked = await saveDb.ConnectedAccounts.FirstOrDefaultAsync(x => x.Id == current.Id);
                if (tracked is null) return;
                setEnabled(tracked, next);
                await saveDb.SaveChangesAsync();
                await LoadSettingsAsync();
                StatusMessage = next ? $"Cópia de {domainLabel} habilitada para a próxima sincronização." : $"Cópia de {domainLabel} desabilitada. Os registros permanecem no cofre local.";
            });
    }

    [RelayCommand]
    public async Task OpenGoogleContactsManagerAsync()
    {
        await RefreshGoogleContactsAvailabilityAsync();
        if (!IsGoogleContactsSyncAvailable)
        {
            OpenNoticeModal(
                "Conta Google para Contatos não definida",
                "Conecte uma conta Google em Configurações e marque-a como conta para Contatos.",
                [
                    "Acesse Configurações > Contas Google.",
                    "Conecte sua conta e clique em 'Usar para Contatos'.",
                    "Depois disso, esta tela será habilitada para importar e enviar contatos."
                ]);
            return;
        }

        IsManagingGoogleContacts = true;
        GoogleContactsFilterMode = "All";
        await LoadGoogleContactSyncItemsAsync();
    }

    [RelayCommand]
    public async Task CloseGoogleContactsManagerAsync()
    {
        IsManagingGoogleContacts = false;
        await LoadPeopleAsync();
    }

    [RelayCommand]
    public void SetGoogleContactsFilter(string mode)
    {
        GoogleContactsFilterMode = mode;
        RebuildFilteredGoogleContactSyncItems();
    }

    public async Task LoadGoogleContactSyncItemsAsync()
    {
        if (!Settings.GoogleContactsAccountId.HasValue)
        {
            GoogleContactSyncItems.Clear();
            FilteredGoogleContactSyncItems.Clear();
            return;
        }

        var accIdStr = Settings.GoogleContactsAccountId.Value.ToString();
        using var db = _vaultSession.CreateDbContext();
        var people = ApplyTemporaryOwnerFilter(await InActiveContext(db.People)
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Provenances)
            .AsNoTracking()
            .OrderBy(p => p.FullName)
            .ToListAsync());

        GoogleContactSyncItems.Clear();
        var synced = 0;
        var unsynced = 0;
        var conflicts = 0;

        foreach (var p in people)
        {
            var prov = p.Provenances.FirstOrDefault(pr =>
                pr.SourceKind == ContactSourceKind.GooglePeople &&
                pr.ExternalAccountId == accIdStr);

            GoogleContactSyncStatus status;
            string statusLabel;
            string originLabel;
            string detailText;
            bool canSync;

            if (prov is null)
            {
                status = GoogleContactSyncStatus.UnsyncedNew;
                statusLabel = "Não sincronizado (Novo local)";
                originLabel = "Somente local";
                detailText = "Pronto para ser criado no Google Contatos.";
                canSync = true;
                unsynced++;
            }
            else if (prov.SyncState == SyncState.NeedsAttention)
            {
                status = GoogleContactSyncStatus.Conflict;
                statusLabel = "Conflito";
                originLabel = "Google";
                detailText = prov.ConflictSummary ?? "Alterado localmente e no Google.";
                canSync = true;
                conflicts++;
            }
            else if (prov.SyncState == SyncState.Pending)
            {
                status = GoogleContactSyncStatus.UnsyncedModified;
                statusLabel = "Não sincronizado (Alterado)";
                originLabel = "Google";
                detailText = "Contato alterado localmente desde a última sincronização.";
                canSync = true;
                unsynced++;
            }
            else
            {
                status = GoogleContactSyncStatus.Synced;
                statusLabel = "Sincronizado";
                originLabel = "Google";
                detailText = $"Sincronizado em {prov.LastSyncedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm}.";
                canSync = false;
                synced++;
            }

            var phonePart = p.Phones.FirstOrDefault() is { } ph
                ? PhoneNormalizer.FormatBrDisplay(ph.NormalizedE164 ?? ph.RawNumber, ph.Label)
                : null;
            var emailPart = p.Emails.FirstOrDefault()?.Email;
            var summary = string.Join(" · ", new[] { phonePart, emailPart }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (string.IsNullOrWhiteSpace(summary)) summary = "Sem telefone ou e-mail";

            GoogleContactSyncItems.Add(new GoogleContactSyncItem(
                p.Id, p.FullName, summary, status, statusLabel, originLabel, detailText, canSync));
        }

        GoogleContactsTotalCount = GoogleContactSyncItems.Count;
        GoogleContactsSyncedCount = synced;
        GoogleContactsUnsyncedCount = unsynced;
        GoogleContactsConflictCount = conflicts;
        RebuildFilteredGoogleContactSyncItems();
    }

    private void RebuildFilteredGoogleContactSyncItems()
    {
        IEnumerable<GoogleContactSyncItem> q = GoogleContactSyncItems;
        q = GoogleContactsFilterMode switch
        {
            "Unsynced" => q.Where(i => i.Status is GoogleContactSyncStatus.UnsyncedNew or GoogleContactSyncStatus.UnsyncedModified),
            "Synced" => q.Where(i => i.Status == GoogleContactSyncStatus.Synced),
            "Conflicts" => q.Where(i => i.Status == GoogleContactSyncStatus.Conflict),
            _ => q
        };

        FilteredGoogleContactSyncItems.Clear();
        foreach (var item in q) FilteredGoogleContactSyncItems.Add(item);
    }

    [RelayCommand]
    public void RequestPullGoogleContacts()
    {
        if (!Settings.GoogleContactsAccountId.HasValue) return;
        var email = GoogleContactsAccountEmail;
        OpenConfirmActionModal(
            "Importar e atualizar do Google",
            $"Buscar contatos da conta '{email}'?",
            [
                "Novos contatos do Google serão trazidos para o cofre e marcados como Sincronizados.",
                "Contatos importados sem alterações locais serão atualizados automaticamente.",
                "Contatos modificados localmente terão suas edições preservadas em caso de conflito."
            ],
            "Importar do Google",
            isDanger: false,
            () => ExecutePullGoogleContactsAsync());
    }

    public async Task ExecutePullGoogleContactsAsync()
    {
        if (!Settings.GoogleContactsAccountId.HasValue || IsSyncingGoogle) return;
        IsSyncingGoogle = true;
        try
        {
            var report = await _googleSync.SyncContactsForAccountAsync(
                Settings.GoogleContactsAccountId.Value,
                specificPersonIds: null,
                pushPending: false,
                pullFromGoogle: true);

            await LoadGoogleContactSyncItemsAsync();
            await LoadPeopleAsync();
            StatusMessage = report.ErrorMessage is not null
                ? report.ErrorMessage
                : $"Importação concluída: {report.ContactsPulled} contato(s) verificado(s), {report.ConflictsFlagged} conflito(s).";
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    [RelayCommand]
    public void RequestSyncAllPendingContacts()
    {
        if (!Settings.GoogleContactsAccountId.HasValue) return;
        var pending = GoogleContactSyncItems
            .Where(i => i.Status is GoogleContactSyncStatus.UnsyncedNew or GoogleContactSyncStatus.UnsyncedModified)
            .ToList();

        if (pending.Count == 0)
        {
            OpenNoticeModal(
                "Nenhum contato pendente",
                "Todos os contatos já estão sincronizados com o Google.",
                ["Crie um novo contato local ou edite um contato existente para enviá-lo."]);
            return;
        }

        var newCount = pending.Count(i => i.Status == GoogleContactSyncStatus.UnsyncedNew);
        var modCount = pending.Count(i => i.Status == GoogleContactSyncStatus.UnsyncedModified);
        OpenConfirmActionModal(
            "Sincronizar contatos pendentes",
            $"Enviar {pending.Count} contato(s) pendente(s) para '{GoogleContactsAccountEmail}'?",
            [
                $"Criará {newCount} novo(s) contato(s) local(is) diretamente na sua conta Google.",
                $"Atualizará {modCount} contato(s) já vinculado(s) que sofreram alterações locais.",
                "Contatos já marcados como Sincronizados não serão reenviados.",
                "Após o envio, os contatos passarão para o estado Sincronizado."
            ],
            $"Sincronizar ({pending.Count})",
            isDanger: false,
            () => ExecutePushContactsAsync(null));
    }

    [RelayCommand]
    public void RequestSyncSingleContact(GoogleContactSyncItem? item)
    {
        if (item is null || !Settings.GoogleContactsAccountId.HasValue) return;
        var actionDetail = item.Status == GoogleContactSyncStatus.UnsyncedNew
            ? "Este contato ainda não existe no Google e será criado na sua agenda Google."
            : "As alterações feitas localmente neste contato serão enviadas e sobrescreverão os campos correspondentes no Google.";

        OpenConfirmActionModal(
            "Sincronizar contato com o Google",
            $"Enviar '{item.FullName}' para '{GoogleContactsAccountEmail}'?",
            [
                actionDetail,
                "Inclui nome, apelido, telefones, e-mails, aniversário e observações compatíveis com o Google Contatos.",
                "Após concluir, o contato ficará marcado como Sincronizado."
            ],
            "Sincronizar contato",
            isDanger: false,
            () => ExecutePushContactsAsync([item.PersonId]));
    }

    public async Task ExecutePushContactsAsync(IReadOnlyCollection<Guid>? specificPersonIds)
    {
        if (!Settings.GoogleContactsAccountId.HasValue || IsSyncingGoogle) return;
        IsSyncingGoogle = true;
        try
        {
            var report = await _googleSync.SyncContactsForAccountAsync(
                Settings.GoogleContactsAccountId.Value,
                specificPersonIds: specificPersonIds,
                pushPending: true,
                pullFromGoogle: false);

            await LoadGoogleContactSyncItemsAsync();
            await LoadPeopleAsync();
            StatusMessage = report.ErrorMessage is not null
                ? report.ErrorMessage
                : $"Sincronização concluída: {report.OutboxProcessed} contato(s) enviado(s) para o Google.";
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    public async Task AdjustObligationDueDateAsync(Guid obligationId, DateOnly newDueDate)
    {
        var res = await _financeService.AdjustObligationDatesAsync(obligationId, newDueDate);
        StatusMessage = res.IsSuccess ? $"Vencimento ajustado para {newDueDate:dd/MM/yyyy}." : res.ErrorMessage;
        await LoadFinanceAsync();
    }

    public async Task<Result> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        var res = await _vaultSession.ChangePasswordAsync(currentPassword, newPassword);
        StatusMessage = res.IsSuccess ? "Senha do cofre atualizada." : res.ErrorMessage;
        return res;
    }

    public async Task<Result> RestoreBackupIntoCurrentFolderAsync(string backupZipPath)
    {
        var res = await _vaultSession.RestoreBackupAsync(backupZipPath, _vaultSession.Paths);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return res;
        }

        VaultExists = _vaultSession.Paths.VaultExists();
        StatusMessage = "Backup restaurado. Informe a senha do cofre para desbloquear.";
        return Result.Ok();
    }

    public Result ChangeVaultDirectory(string newDirectory)
    {
        if (_vaultSession.IsVaultOpened)
        {
            return Result.Fail("Feche ou bloqueie o cofre antes de alterar a pasta.");
        }

        if (!VaultPaths.CanWriteToDirectory(newDirectory))
        {
            StatusMessage = "Sem permissão de escrita na pasta escolhida.";
            return Result.Fail(StatusMessage);
        }

        var updated = VaultPaths.CreateDefault(newDirectory);
        _vaultSession.UpdatePaths(updated);
        VaultDirectoryDisplay = updated.DataDirectory;
        VaultExists = updated.VaultExists();
        StatusMessage = "Pasta do cofre atualizada.";
        return Result.Ok();
    }

    [RelayCommand]
    public async Task SettleAccountGroupFullAsync(AccountGroupSummary group)
    {
        var ids = group.Obligations.Where(o => !o.IsSettled).Select(o => o.Id).ToList();
        if (ids.Count == 0 || group.TotalRemainingCents <= 0) return;

        var res = await _financeService.SettleInvoiceBatchAsync(
            ids,
            group.TotalRemainingCents,
            DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime),
            $"Pagamento fatura {group.AccountName}");
        StatusMessage = res.IsSuccess ? $"Fatura '{group.AccountName}' quitada." : res.ErrorMessage;
        await LoadFinanceAsync();
    }

    public static bool TryParseBrlToCents(string input, out long cents)
    {
        cents = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var clean = input.Replace("R$", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(clean)) return false;

        if (clean.Contains(','))
        {
            if (decimal.TryParse(clean, NumberStyles.Number, DomainPrimitives.PtBrCulture, out var ptVal))
            {
                cents = (long)Math.Round(ptVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        var dotIndex = clean.LastIndexOf('.');
        if (dotIndex >= 0)
        {
            var digitsAfterDot = clean.Length - dotIndex - 1;
            var culture = digitsAfterDot is 1 or 2 ? CultureInfo.InvariantCulture : DomainPrimitives.PtBrCulture;
            if (decimal.TryParse(clean, NumberStyles.Number, culture, out var dotVal))
            {
                cents = (long)Math.Round(dotVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        if (decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var intVal))
        {
            cents = (long)Math.Round(intVal * 100m, MidpointRounding.AwayFromZero);
            return true;
        }
        return false;
    }
}
