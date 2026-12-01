using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Finance;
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
        using var db = _vaultSession.CreateDbContext();
        var person = await db.People.FirstOrDefaultAsync(p => p.Id == SelectedPerson.Id);
        if (person is null) return;

        person.FullName = SelectedPerson.FullName.Trim();
        person.Nickname = SelectedPerson.Nickname;
        person.BirthdayDay = SelectedPerson.BirthdayDay;
        person.BirthdayMonth = SelectedPerson.BirthdayMonth;
        person.BirthdayYear = SelectedPerson.BirthdayYear;
        person.Notes = SelectedPerson.Notes;
        person.MuteBirthdays = SelectedPerson.MuteBirthdays;
        person.UpdatedAtUtc = _timeProvider.GetUtcNow();

        await db.SaveChangesAsync();
        await LoadPeopleAsync();
        StatusMessage = $"Contato '{person.FullName}' atualizado.";
    }

    public async Task ToggleMuteSelectedPersonAsync()
    {
        if (SelectedPerson is null) return;
        var next = !SelectedPerson.MuteBirthdays;
        await _alertEngine.MutePersonBirthdaysAsync(SelectedPerson.Id, next);
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == SelectedPerson.Id);
        StatusMessage = next ? "Aniversários silenciados para este contato." : "Aniversários reativados para este contato.";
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
        db.ScheduleEvents.Add(new ScheduleEvent
        {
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
        using var db = _vaultSession.CreateDbContext();
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is null) return;

        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        if (!task.IsCompleted && task.Recurrence != TaskRecurrenceKind.None)
        {
            var nextDate = TodoTaskHelper.ComputeNextOccurrenceDate(task.DueDate ?? today, task.Recurrence);
            task.DueDate = nextDate;
            task.IsCompleted = false;
            task.CompletedAtUtc = now;
            var subtasks = TodoTaskHelper.ParseSubtasks(task.SubtasksJson);
            if (subtasks.Count > 0)
            {
                task.SubtasksJson = TodoTaskHelper.SerializeSubtasks(subtasks.Select(s => s with { IsDone = false }));
            }
            task.UpdatedAtUtc = now;
            await db.SaveChangesAsync();
            await LoadScheduleAsync();
            if (SelectedTask?.Id == taskId) SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
            await RefreshDashboardIndicatorsAsync();
            StatusMessage = $"Ocorrência concluída. Próxima agendada para {nextDate:dd/MM/yyyy}.";
            return;
        }

        task.IsCompleted = !task.IsCompleted;
        task.CompletedAtUtc = task.IsCompleted ? now : null;
        task.UpdatedAtUtc = now;
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        if (SelectedTask?.Id == taskId)
        {
            SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
        }
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = task.IsCompleted ? "Tarefa concluída." : "Tarefa reaberta.";
    }

    [RelayCommand]
    public async Task ToggleTaskStarredAsync(Guid taskId)
    {
        using var db = _vaultSession.CreateDbContext();
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId);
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
        using var db = _vaultSession.CreateDbContext();
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == id);
        if (task is null) return;

        task.Title = SelectedTask.Title.Trim();
        task.DueDate = parsedDueDate;
        task.Notes = SelectedTask.Notes;
        task.UpdatedAtUtc = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync();

        await LoadScheduleAsync();
        SelectedTask = TasksList.FirstOrDefault(t => t.Id == id);
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        StatusMessage = "Tarefa atualizada.";
    }

    [RelayCommand]
    public void CloseSelectedTask() => SelectedTask = null;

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
            var reports = await _googleSync.SyncAllAccountsAsync();
            await RefreshCurrentSectionAsync();
            StatusMessage = reports.Count == 0
                ? "Nenhuma conta Google conectada."
                : $"Sincronização concluída para {reports.Count} conta(s).";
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
        var ob = await db.FinancialObligations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == obligationId);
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

    public async Task AddSubscriptionAsync(string serviceName, string paidBy, bool isPaidBySelf, long amountCents, DateOnly nextRenewal)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return;
        await _subscriptionService.CreateSubscriptionAsync(
            serviceName, paidBy, isPaidBySelf, amountCents, nextRenewal, RecurrenceUnit.Months, 1);
        await LoadSubscriptionsAsync();
        StatusMessage = "Assinatura salva.";
    }

    public async Task AddNoteGroupAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        await _notesService.CreateGroupAsync(name);
        await LoadNotesAsync();
        StatusMessage = "Grupo criado.";
    }

    public async Task AddNoteAsync(string title, string body, Guid? groupId)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        var note = await _notesService.CreateNoteAsync(title, body, groupId);
        await LoadNotesAsync();
        SelectedNote = NotesList.FirstOrDefault(n => n.Id == note.Id);
        StatusMessage = "Nota criada.";
    }

    public async Task SaveSelectedNoteAsync()
    {
        if (SelectedNote is null) return;
        await _notesService.UpdateNoteAsync(SelectedNote.Id, SelectedNote.Title, SelectedNote.Body);
        await LoadNotesAsync();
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
        await _notesService.MoveAndReorderNoteAsync(SelectedNote.Id, groupId, 0);
        await LoadNotesAsync();
        StatusMessage = "Nota movida para o grupo selecionado.";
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

    [RelayCommand]
    public async Task SaveGoogleOAuthCredentialsAsync()
    {
        await SaveSettingsAsync(Settings);
        StatusMessage = IsGoogleOAuthConfigured
            ? "Credencial OAuth Google salva no cofre."
            : "Credencial OAuth limpa.";
    }

    public async Task ImportGoogleOAuthJsonAsync(string filePath)
    {
        var json = await System.IO.File.ReadAllTextAsync(filePath);
        if (!MeridianDesk.Infrastructure.Google.GoogleOAuthDesktopAdapter.TryParseClientSecretsJson(json, out var clientId, out var clientSecret))
        {
            StatusMessage = "Arquivo JSON OAuth inválido. Use o JSON baixado do Google Cloud Console (Desktop App).";
            return;
        }

        Settings.GoogleOAuthClientId = clientId;
        Settings.GoogleOAuthClientSecret = clientSecret;
        await SaveSettingsAsync(Settings);
        OnPropertyChanged(nameof(Settings));
        StatusMessage = "Credencial OAuth importada e salva no cofre.";
    }

    [RelayCommand]
    public async Task ConnectGoogleAccountAsync()
    {
        try
        {
            var res = await _googleSync.ConnectAccountAsync(
                [
                    "openid",
                    "email",
                    "profile",
                    "https://www.googleapis.com/auth/contacts",
                    "https://www.googleapis.com/auth/calendar",
                    "https://www.googleapis.com/auth/tasks"
                ]);

            if (!res.IsSuccess)
            {
                if (!IsGoogleOAuthConfigured)
                {
                    IsGoogleOAuthPanelExpanded = true;
                }
                StatusMessage = res.ErrorMessage;
                return;
            }

            await LoadSettingsAsync();
            StatusMessage = $"Conta Google '{res.Value!.Email}' conectada.";
        }
        catch (Exception ex)
        {
            if (!IsGoogleOAuthConfigured)
            {
                IsGoogleOAuthPanelExpanded = true;
            }
            StatusMessage = ex.Message;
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
        if (decimal.TryParse(clean, NumberStyles.Number, DomainPrimitives.PtBrCulture, out var val) ||
            decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out val))
        {
            cents = (long)Math.Round(val * 100m, MidpointRounding.AwayFromZero);
            return true;
        }
        return false;
    }
}
