using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.App.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] private ActiveModalKind _activeModal = ActiveModalKind.None;
    [ObservableProperty] private bool _isModalOpen;
    [ObservableProperty] private string _modalTitle = string.Empty;
    [ObservableProperty] private string _modalErrorMessage = string.Empty;
    [ObservableProperty] private string _modalPrimaryActionText = "Salvar";

    // --- Modal: Confirmação de remoção de alerta ---
    private Guid? _modalRemoveAlertId;
    [ObservableProperty] private string _modalRemoveAlertTitle = string.Empty;
    [ObservableProperty] private string _modalRemoveAlertSubtitle = string.Empty;
    [ObservableProperty] private string _modalRemoveAlertReason = string.Empty;

    // --- Modal: Confirmação genérica de ação / aviso ---
    private Func<Task>? _confirmActionCallback;
    [ObservableProperty] private string _confirmActionTitle = string.Empty;
    [ObservableProperty] private string _confirmActionSubtitle = string.Empty;
    [ObservableProperty] private bool _confirmActionIsDanger;
    [ObservableProperty] private bool _confirmActionIsInfoOnly;
    public ObservableCollection<string> ConfirmActionBulletPoints { get; } = [];

    // --- Modal: Pessoa ---
    private Guid? _modalPersonEditId;
    [ObservableProperty] private string _modalPersonFullName = string.Empty;
    [ObservableProperty] private string _modalPersonNickname = string.Empty;
    [ObservableProperty] private string _modalPersonEmail = string.Empty;
    [ObservableProperty] private string _modalPersonBirthday = string.Empty;
    [ObservableProperty] private string _modalPersonNotes = string.Empty;
    [ObservableProperty] private bool _modalPersonMuteBirthdays;
    public IReadOnlyList<string> PhoneTypeOptions { get; } = ["Celular", "Fixo", "Trabalho", "Outro"];
    public ObservableCollection<PersonPhoneDraft> ModalPersonPhones { get; } = [];

    // --- Modal: Tarefa (estilo Google Tasks: lista, estrela, prazo opcional, hora, recorrência e subtarefas) ---
    private Guid? _modalTaskEditId;
    [ObservableProperty] private string _modalTaskTitle = string.Empty;
    [ObservableProperty] private string _modalTaskListName = "Minhas tarefas";
    [ObservableProperty] private string _modalTaskDueDate = string.Empty;
    [ObservableProperty] private string _modalTaskReminderTime = string.Empty;
    [ObservableProperty] private bool _modalTaskIsStarred;
    [ObservableProperty] private TaskRecurrenceKind _modalTaskRecurrence = TaskRecurrenceKind.None;
    [ObservableProperty] private string _modalNewSubtaskTitle = string.Empty;
    [ObservableProperty] private string _modalTaskNotes = string.Empty;
    [ObservableProperty] private bool _modalTaskIsCompleted;
    public ObservableCollection<TodoSubtaskDraft> ModalTaskSubtasks { get; } = [];

    public IReadOnlyList<TaskRecurrenceOption> TaskRecurrenceOptions { get; } =
    [
        new(TaskRecurrenceKind.None, "Não repete"),
        new(TaskRecurrenceKind.Daily, "Diária"),
        new(TaskRecurrenceKind.Weekly, "Semanal"),
        new(TaskRecurrenceKind.Monthly, "Mensal"),
        new(TaskRecurrenceKind.Yearly, "Anual")
    ];

    // --- Modal: Evento ---
    private Guid? _modalEventEditId;
    [ObservableProperty] private string _modalEventTitle = string.Empty;
    [ObservableProperty] private string _modalEventDate = string.Empty;
    [ObservableProperty] private string _modalEventStartTime = "09:00";
    [ObservableProperty] private bool _modalEventIsAllDay;
    [ObservableProperty] private string _modalEventLocation = string.Empty;
    [ObservableProperty] private string _modalEventDescription = string.Empty;

    // --- Modal: Compra ---
    [ObservableProperty] private string _modalPurchaseDesc = string.Empty;
    [ObservableProperty] private string _modalPurchaseVendor = string.Empty;
    [ObservableProperty] private string _modalPurchaseAmount = string.Empty;
    [ObservableProperty] private PaymentAccount? _modalPurchaseAccount;
    [ObservableProperty] private string _modalPurchaseInstallments = "1";
    [ObservableProperty] private string _modalPurchaseDate = string.Empty;
    [ObservableProperty] private string _modalPurchasePreviewText = string.Empty;

    // --- Modal: Conta / Cartão ---
    [ObservableProperty] private string _modalAccountName = string.Empty;
    [ObservableProperty] private PaymentAccountKind _modalAccountKind = PaymentAccountKind.CreditCard;
    [ObservableProperty] private string _modalAccountDueDay = "10";
    [ObservableProperty] private string _modalAccountClosingOffset = "7";
    [ObservableProperty] private string _modalAccountPreviewText = string.Empty;

    // --- Modal: Saldo / Entrada Esperada ---
    [ObservableProperty] private bool _modalBalanceIsExpectedIncome;
    [ObservableProperty] private string _modalBalanceDesc = string.Empty;
    [ObservableProperty] private string _modalBalanceAmount = string.Empty;
    [ObservableProperty] private string _modalBalanceDate = string.Empty;

    // --- Modal: Assinatura (com inteligência Pago por mim -> Quem paga) ---
    private Guid? _modalSubEditId;
    [ObservableProperty] private string _modalSubService = string.Empty;
    [ObservableProperty] private string _modalSubAmount = string.Empty;
    [ObservableProperty] private bool _modalSubIsPaidBySelf = true;
    [ObservableProperty] private string _modalSubPaidBy = "Eu";
    [ObservableProperty] private bool _isModalSubPaidByEditable;
    [ObservableProperty] private string _modalSubNextRenewal = string.Empty;

    // --- Modal: Grupo de Notas / Nota ---
    [ObservableProperty] private string _modalNoteGroupName = string.Empty;
    [ObservableProperty] private string _modalNoteTitle = string.Empty;
    [ObservableProperty] private NoteGroup? _modalNoteGroup;
    [ObservableProperty] private string _modalNoteBody = string.Empty;

    public IReadOnlyList<PaymentAccountKind> PaymentAccountKinds { get; } =
    [
        PaymentAccountKind.CreditCard,
        PaymentAccountKind.CompanyDirect,
        PaymentAccountKind.StandaloneAccount
    ];

    partial void OnModalSubIsPaidBySelfChanged(bool value)
    {
        if (value)
        {
            ModalSubPaidBy = "Eu";
            IsModalSubPaidByEditable = false;
        }
        else
        {
            if (string.Equals(ModalSubPaidBy.Trim(), "Eu", StringComparison.OrdinalIgnoreCase))
            {
                ModalSubPaidBy = string.Empty;
            }
            IsModalSubPaidByEditable = true;
        }
    }

    partial void OnModalPurchaseAmountChanged(string value) => RefreshModalPurchasePreview();
    partial void OnModalPurchaseAccountChanged(PaymentAccount? value) => RefreshModalPurchasePreview();
    partial void OnModalPurchaseInstallmentsChanged(string value) => RefreshModalPurchasePreview();
    partial void OnModalPurchaseDateChanged(string value) => RefreshModalPurchasePreview();

    partial void OnModalAccountDueDayChanged(string value) => RefreshModalAccountPreview();
    partial void OnModalAccountClosingOffsetChanged(string value) => RefreshModalAccountPreview();
    partial void OnModalAccountKindChanged(PaymentAccountKind value) => RefreshModalAccountPreview();

    private void RefreshModalPurchasePreview()
    {
        if (ActiveModal != ActiveModalKind.PurchaseForm ||
            ModalPurchaseAccount is null ||
            !TryParseBrlToCents(ModalPurchaseAmount, out var cents) ||
            cents <= 0)
        {
            ModalPurchasePreviewText = string.Empty;
            return;
        }

        var date = TryParsePtBrDate(ModalPurchaseDate, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        _ = int.TryParse(ModalPurchaseInstallments, out var inst);
        var count = Math.Clamp(inst <= 0 ? 1 : inst, 1, 60);
        var modality = count > 1 ? PurchaseModality.Installments : PurchaseModality.CashOrSingle;

        var dummy = new Purchase
        {
            Description = "Prévia",
            TotalAmountCents = cents,
            PurchaseDate = date,
            PaymentAccountId = ModalPurchaseAccount.Id,
            Modality = modality,
            InstallmentCount = count
        };
        var obs = BillingCycleCalculator.BuildObligationsForPurchase(dummy, ModalPurchaseAccount);
        if (obs.Count == 0)
        {
            ModalPurchasePreviewText = string.Empty;
            return;
        }

        var first = obs[0];
        var last = obs[^1];
        ModalPurchasePreviewText = modality == PurchaseModality.Installments
            ? $"{count}x de {DomainPrimitives.FormatBrl(first.AmountCents)} · 1ª vence {first.DueDate:dd/MM/yyyy} · última vence {last.DueDate:dd/MM/yyyy}"
            : $"Cobrança única de {DomainPrimitives.FormatBrl(first.AmountCents)} em {first.DueDate:dd/MM/yyyy}";
    }

    private void RefreshModalAccountPreview()
    {
        if (ActiveModal != ActiveModalKind.AccountForm)
        {
            ModalAccountPreviewText = string.Empty;
            return;
        }

        _ = int.TryParse(ModalAccountDueDay, out var due);
        _ = int.TryParse(ModalAccountClosingOffset, out var offset);
        var acc = new PaymentAccount
        {
            Name = "Prévia",
            Kind = ModalAccountKind,
            DueDayOfMonth = Math.Clamp(due <= 0 ? 10 : due, 1, 31),
            ClosingRuleKind = ClosingRuleKind.DaysBeforeDueDate,
            ClosingDayOrOffset = Math.Clamp(offset <= 0 ? 7 : offset, 1, 31),
            ClosingDayBehavior = ClosingDayPurchaseRule.NextCycle
        };
        var cycles = BillingCycleCalculator.PreviewNextCycles(acc, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime), 3);
        ModalAccountPreviewText = "Próximos ciclos: " + string.Join("  |  ", cycles.Select(c => $"fecha {c.ClosingDate:dd/MM}, vence {c.DueDate:dd/MM}"));
    }

    private void OpenModal(ActiveModalKind kind, string title, string primaryActionText = "Salvar")
    {
        ModalErrorMessage = string.Empty;
        ActiveModal = kind;
        ModalTitle = title;
        ModalPrimaryActionText = primaryActionText;
        IsModalOpen = true;
    }

    [RelayCommand]
    public void CloseModal()
    {
        IsModalOpen = false;
        ActiveModal = ActiveModalKind.None;
        ModalErrorMessage = string.Empty;
        ModalPrimaryActionText = "Salvar";
    }

    [RelayCommand]
    public void OpenConfirmRemoveAlertModal(MeridianDesk.Core.Alerts.AlertItem? alert)
    {
        if (alert is null) return;
        _modalRemoveAlertId = alert.Id;
        ModalRemoveAlertTitle = alert.Title;
        ModalRemoveAlertSubtitle = alert.Subtitle ?? $"Data: {alert.OccurrenceDate:dd/MM/yyyy}";
        ModalRemoveAlertReason = string.Empty;
        OpenModal(ActiveModalKind.ConfirmRemoveAlert, "Confirmar remoção de alerta", "Confirmar remoção");
    }

    public void OpenConfirmActionModal(
        string title,
        string subtitle,
        IEnumerable<string> bulletPoints,
        string primaryActionText,
        bool isDanger,
        Func<Task> onConfirm)
    {
        _confirmActionCallback = onConfirm;
        ConfirmActionTitle = title;
        ConfirmActionSubtitle = subtitle;
        ConfirmActionIsDanger = isDanger;
        ConfirmActionIsInfoOnly = false;
        ConfirmActionBulletPoints.Clear();
        foreach (var b in bulletPoints)
        {
            if (!string.IsNullOrWhiteSpace(b)) ConfirmActionBulletPoints.Add(b);
        }
        OpenModal(ActiveModalKind.ConfirmAction, title, primaryActionText);
    }

    public void OpenNoticeModal(string title, string subtitle, IEnumerable<string>? bulletPoints = null)
    {
        _confirmActionCallback = null;
        ConfirmActionTitle = title;
        ConfirmActionSubtitle = subtitle;
        ConfirmActionIsDanger = false;
        ConfirmActionIsInfoOnly = true;
        ConfirmActionBulletPoints.Clear();
        if (bulletPoints is not null)
        {
            foreach (var b in bulletPoints)
            {
                if (!string.IsNullOrWhiteSpace(b)) ConfirmActionBulletPoints.Add(b);
            }
        }
        OpenModal(ActiveModalKind.ConfirmAction, title, "Entendi");
    }

    [RelayCommand]
    public void OpenNewPersonModal()
    {
        _modalPersonEditId = null;
        ModalPersonFullName = string.Empty;
        ModalPersonNickname = string.Empty;
        ModalPersonPhones.Clear();
        ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
        ModalPersonEmail = string.Empty;
        ModalPersonBirthday = string.Empty;
        ModalPersonNotes = string.Empty;
        ModalPersonMuteBirthdays = false;
        OpenModal(ActiveModalKind.PersonForm, "Novo contato");
    }

    [RelayCommand]
    public void OpenEditPersonModal(Person? person)
    {
        if (person is null) return;
        _modalPersonEditId = person.Id;
        ModalPersonFullName = person.FullName;
        ModalPersonNickname = person.Nickname ?? string.Empty;
        ModalPersonPhones.Clear();
        foreach (var phone in person.Phones)
        {
            ModalPersonPhones.Add(new PersonPhoneDraft
            {
                Label = string.IsNullOrWhiteSpace(phone.Label) ? "Celular" : phone.Label,
                Number = PhoneNormalizer.FormatBrDisplay(phone.RawNumber, phone.Label),
                IsWhatsApp = phone.IsWhatsApp
            });
        }
        if (ModalPersonPhones.Count == 0)
        {
            ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
        }

        ModalPersonEmail = person.Emails.FirstOrDefault()?.Email ?? string.Empty;
        ModalPersonBirthday = person.BirthdayDay.HasValue && person.BirthdayMonth.HasValue
            ? person.BirthdayYear.HasValue
                ? $"{person.BirthdayDay.Value:D2}/{person.BirthdayMonth.Value:D2}/{person.BirthdayYear.Value:D4}"
                : $"{person.BirthdayDay.Value:D2}/{person.BirthdayMonth.Value:D2}"
            : string.Empty;
        ModalPersonNotes = person.Notes ?? string.Empty;
        ModalPersonMuteBirthdays = person.MuteBirthdays;
        OpenModal(ActiveModalKind.PersonForm, "Editar contato");
    }

    [RelayCommand]
    public void AddModalPersonPhone()
    {
        ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
    }

    [RelayCommand]
    public void RemoveModalPersonPhone(PersonPhoneDraft? item)
    {
        if (item is null) return;
        ModalPersonPhones.Remove(item);
        if (ModalPersonPhones.Count == 0)
        {
            ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
        }
    }

    [RelayCommand]
    public void OpenNewTaskModal()
    {
        _modalTaskEditId = null;
        ModalTaskTitle = string.Empty;
        ModalTaskListName = string.Equals(SelectedTaskListFilter, "Todas", StringComparison.OrdinalIgnoreCase)
            ? "Minhas tarefas"
            : SelectedTaskListFilter;
        ModalTaskDueDate = string.Empty;
        ModalTaskReminderTime = string.Empty;
        ModalTaskIsStarred = false;
        ModalTaskRecurrence = TaskRecurrenceKind.None;
        ModalNewSubtaskTitle = string.Empty;
        ModalTaskNotes = string.Empty;
        ModalTaskIsCompleted = false;
        ModalTaskSubtasks.Clear();
        OpenModal(ActiveModalKind.TaskForm, "Nova tarefa");
    }

    [RelayCommand]
    public void OpenEditTaskModal(TodoTask? task)
    {
        if (task is null) return;
        _modalTaskEditId = task.Id;
        ModalTaskTitle = task.Title;
        ModalTaskListName = string.IsNullOrWhiteSpace(task.ListName) ? "Minhas tarefas" : task.ListName;
        ModalTaskDueDate = task.DueDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty;
        ModalTaskReminderTime = task.LocalReminderTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;
        ModalTaskIsStarred = task.IsStarred;
        ModalTaskRecurrence = task.Recurrence;
        ModalNewSubtaskTitle = string.Empty;
        ModalTaskNotes = task.Notes ?? string.Empty;
        ModalTaskIsCompleted = task.IsCompleted;
        ModalTaskSubtasks.Clear();
        foreach (var sub in TodoTaskHelper.ParseSubtasks(task.SubtasksJson))
        {
            ModalTaskSubtasks.Add(new TodoSubtaskDraft { Title = sub.Title, IsDone = sub.IsDone });
        }
        OpenModal(ActiveModalKind.TaskForm, "Editar tarefa");
    }

    [RelayCommand]
    public void SetModalTaskDuePreset(string preset)
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        ModalTaskDueDate = preset switch
        {
            "Today" => today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            "Tomorrow" => today.AddDays(1).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            "NextWeek" => today.AddDays(7).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            _ => string.Empty
        };
    }

    [RelayCommand]
    public void AddModalTaskSubtask()
    {
        if (string.IsNullOrWhiteSpace(ModalNewSubtaskTitle))
        {
            return;
        }

        ModalTaskSubtasks.Add(new TodoSubtaskDraft { Title = ModalNewSubtaskTitle.Trim(), IsDone = false });
        ModalNewSubtaskTitle = string.Empty;
    }

    [RelayCommand]
    public void RemoveModalTaskSubtask(TodoSubtaskDraft? item)
    {
        if (item is not null)
        {
            ModalTaskSubtasks.Remove(item);
        }
    }

    [RelayCommand]
    public void OpenNewEventModal(DateOnly? initialDate = null)
    {
        _modalEventEditId = null;
        var targetDate = initialDate ?? (SelectedCalendarDate == default
            ? DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime)
            : SelectedCalendarDate);
        ModalEventTitle = string.Empty;
        ModalEventDate = targetDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        ModalEventStartTime = "09:00";
        ModalEventIsAllDay = false;
        ModalEventLocation = string.Empty;
        ModalEventDescription = string.Empty;
        OpenModal(ActiveModalKind.EventForm, "Novo evento");
    }

    [RelayCommand]
    public void OpenEditEventModal(ScheduleEvent? ev)
    {
        if (ev is null) return;
        _modalEventEditId = ev.Id;
        ModalEventTitle = ev.Title;
        if (ev.IsAllDay && ev.AllDayStartDate.HasValue)
        {
            ModalEventDate = ev.AllDayStartDate.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            ModalEventStartTime = "09:00";
        }
        else
        {
            var localStart = ev.StartAtUtc.ToLocalTime();
            ModalEventDate = localStart.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            ModalEventStartTime = localStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        ModalEventIsAllDay = ev.IsAllDay;
        ModalEventLocation = ev.Location ?? string.Empty;
        ModalEventDescription = ev.Description ?? string.Empty;
        OpenModal(ActiveModalKind.EventForm, "Editar evento");
    }

    [RelayCommand]
    public async Task OpenNewPurchaseModalAsync()
    {
        if (PaymentAccounts.Count == 0 && !IsLocked && _vaultSession.IsVaultOpened)
        {
            await LoadFinanceAsync();
        }
        ModalPurchaseDesc = string.Empty;
        ModalPurchaseVendor = string.Empty;
        ModalPurchaseAmount = string.Empty;
        ModalPurchaseAccount = PaymentAccounts.FirstOrDefault();
        ModalPurchaseInstallments = "1";
        ModalPurchaseDate = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        ModalPurchasePreviewText = string.Empty;
        OpenModal(ActiveModalKind.PurchaseForm, "Registrar compra");
        RefreshModalPurchasePreview();
    }

    [RelayCommand]
    public void OpenNewAccountModal()
    {
        ModalAccountName = string.Empty;
        ModalAccountKind = PaymentAccountKind.CreditCard;
        ModalAccountDueDay = "10";
        ModalAccountClosingOffset = "7";
        OpenModal(ActiveModalKind.AccountForm, "Nova conta ou cartão");
        RefreshModalAccountPreview();
    }

    [RelayCommand]
    public void OpenBalanceIncomeModal(bool asIncome = false)
    {
        ModalBalanceModeToggle(asIncome);
        OpenModal(ActiveModalKind.BalanceIncomeForm, asIncome ? "Adicionar entrada esperada" : "Atualizar saldo ou entrada");
    }

    [RelayCommand]
    public void SetModalBalanceMode(string mode)
    {
        ModalBalanceModeToggle(string.Equals(mode, "Income", StringComparison.OrdinalIgnoreCase));
    }

    private void ModalBalanceModeToggle(bool isIncome)
    {
        ModalBalanceIsExpectedIncome = isIncome;
        ModalBalanceDesc = string.Empty;
        ModalBalanceAmount = string.Empty;
        ModalBalanceDate = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    public void OpenNewSubscriptionModal()
    {
        _modalSubEditId = null;
        ModalSubService = string.Empty;
        ModalSubAmount = string.Empty;
        ModalSubIsPaidBySelf = true;
        ModalSubPaidBy = "Eu";
        IsModalSubPaidByEditable = false;
        ModalSubNextRenewal = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime.AddMonths(1)).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        OpenModal(ActiveModalKind.SubscriptionForm, "Nova assinatura");
    }

    [RelayCommand]
    public void OpenEditSubscriptionModal(SubscriptionItem? sub)
    {
        if (sub is null) return;
        _modalSubEditId = sub.Id;
        ModalSubService = sub.ServiceName;
        ModalSubAmount = (sub.InformativeAmountCents / 100m).ToString("N2", DomainPrimitives.PtBrCulture);
        ModalSubIsPaidBySelf = sub.IsPaidBySelf;
        ModalSubPaidBy = sub.IsPaidBySelf ? "Eu" : sub.PaidBy;
        IsModalSubPaidByEditable = !sub.IsPaidBySelf;
        ModalSubNextRenewal = sub.NextRenewalDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        OpenModal(ActiveModalKind.SubscriptionForm, "Editar assinatura");
    }

    [RelayCommand]
    public void OpenNewNoteGroupModal()
    {
        ModalNoteGroupName = string.Empty;
        OpenModal(ActiveModalKind.NoteGroupForm, "Novo grupo de notas");
    }

    [RelayCommand]
    public async Task OpenNewNoteModalAsync()
    {
        if (NoteGroups.Count == 0 && !IsLocked && _vaultSession.IsVaultOpened)
        {
            await LoadNotesAsync();
        }
        ModalNoteTitle = string.Empty;
        ModalNoteGroup = SelectedNoteGroupFilterId.HasValue
            ? NoteGroups.FirstOrDefault(g => g.Id == SelectedNoteGroupFilterId.Value)
            : null;
        ModalNoteBody = string.Empty;
        OpenModal(ActiveModalKind.NoteForm, "Nova nota");
    }

    [RelayCommand]
    public async Task SaveActiveModalAsync()
    {
        ModalErrorMessage = string.Empty;

        switch (ActiveModal)
        {
            case ActiveModalKind.PersonForm:
                await SavePersonModalAsync();
                break;
            case ActiveModalKind.TaskForm:
                await SaveTaskModalAsync();
                break;
            case ActiveModalKind.EventForm:
                await SaveEventModalAsync();
                break;
            case ActiveModalKind.PurchaseForm:
                await SavePurchaseModalAsync();
                break;
            case ActiveModalKind.AccountForm:
                await SaveAccountModalAsync();
                break;
            case ActiveModalKind.BalanceIncomeForm:
                await SaveBalanceIncomeModalAsync();
                break;
            case ActiveModalKind.SubscriptionForm:
                await SaveSubscriptionModalAsync();
                break;
            case ActiveModalKind.NoteGroupForm:
                await SaveNoteGroupModalAsync();
                break;
            case ActiveModalKind.NoteForm:
                await SaveNoteModalAsync();
                break;
            case ActiveModalKind.ConfirmRemoveAlert:
                await ConfirmRemoveAlertModalAsync();
                break;
            case ActiveModalKind.ConfirmAction:
                await ConfirmGenericActionModalAsync();
                break;
        }
    }

    private async Task ConfirmGenericActionModalAsync()
    {
        var callback = _confirmActionCallback;
        _confirmActionCallback = null;
        CloseModal();
        if (callback is not null)
        {
            await callback();
        }
    }

    private async Task ConfirmRemoveAlertModalAsync()
    {
        if (!_modalRemoveAlertId.HasValue)
        {
            CloseModal();
            return;
        }

        var reason = string.IsNullOrWhiteSpace(ModalRemoveAlertReason)
            ? "Removido manualmente pelo usuário"
            : ModalRemoveAlertReason.Trim();
        var res = await _alertEngine.RemoveAlertAsync(_modalRemoveAlertId.Value, reason);
        if (!res.IsSuccess)
        {
            ModalErrorMessage = res.ErrorMessage ?? "Não foi possível remover o alerta.";
            return;
        }

        await LoadAlertsAsync();
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = $"Alerta '{ModalRemoveAlertTitle}' removido. Você pode restaurá-lo pelo Histórico.";
        CloseModal();
    }

    private async Task SavePersonModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalPersonFullName))
        {
            ModalErrorMessage = "Informe o nome do contato.";
            return;
        }

        int? bdayDay = null;
        int? bdayMonth = null;
        int? bdayYear = null;
        if (!string.IsNullOrWhiteSpace(ModalPersonBirthday))
        {
            var parts = ModalPersonBirthday.Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is 2 or 3 &&
                int.TryParse(parts[0], out var d) &&
                int.TryParse(parts[1], out var m) &&
                d is >= 1 and <= 31 && m is >= 1 and <= 12)
            {
                bdayDay = d;
                bdayMonth = m;
                if (parts.Length == 3 && int.TryParse(parts[2], out var y) && y is >= 1900 and <= 2100)
                {
                    bdayYear = y;
                }
            }
            else
            {
                ModalErrorMessage = "Aniversário inválido. Use DD/MM ou DD/MM/AAAA.";
                return;
            }
        }

        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        Person person;
        var isEdit = _modalPersonEditId.HasValue;
        if (isEdit)
        {
            person = await db.People
                .Include(p => p.Phones)
                .Include(p => p.Emails)
                .Include(p => p.Provenances)
                .FirstOrDefaultAsync(p => p.Id == _modalPersonEditId!.Value)
                ?? new Person { CreatedAtUtc = now };
            if (person.Id == Guid.Empty) db.People.Add(person);
        }
        else
        {
            person = new Person { CreatedAtUtc = now };
            db.People.Add(person);
        }

        person.FullName = ModalPersonFullName.Trim();
        person.Nickname = string.IsNullOrWhiteSpace(ModalPersonNickname) ? null : ModalPersonNickname.Trim();
        person.BirthdayDay = bdayDay;
        person.BirthdayMonth = bdayMonth;
        person.BirthdayYear = bdayYear;
        person.Notes = string.IsNullOrWhiteSpace(ModalPersonNotes) ? null : ModalPersonNotes;
        person.MuteBirthdays = ModalPersonMuteBirthdays;
        person.UpdatedAtUtc = now;

        person.Phones.Clear();
        foreach (var draft in ModalPersonPhones)
        {
            if (string.IsNullOrWhiteSpace(draft.Number)) continue;
            var (norm, fix) = PhoneNormalizer.Normalize(draft.Number);
            person.Phones.Add(new PersonPhone
            {
                PersonId = person.Id,
                RawNumber = draft.Number.Trim(),
                NormalizedE164 = norm,
                Label = string.IsNullOrWhiteSpace(draft.Label) ? "Celular" : draft.Label.Trim(),
                IsWhatsApp = draft.IsWhatsApp,
                NeedsRegionCorrection = fix
            });
        }

        if (!string.IsNullOrWhiteSpace(ModalPersonEmail))
        {
            var emailClean = ModalPersonEmail.Trim();
            var existingEmail = person.Emails.FirstOrDefault();
            if (existingEmail is null)
            {
                person.Emails.Add(new PersonEmail
                {
                    PersonId = person.Id,
                    Email = emailClean,
                    NormalizedEmail = PhoneNormalizer.NormalizeEmail(emailClean)
                });
            }
            else
            {
                existingEmail.Email = emailClean;
                existingEmail.NormalizedEmail = PhoneNormalizer.NormalizeEmail(emailClean);
            }
        }
        else if (isEdit)
        {
            person.Emails.Clear();
        }

        if (isEdit)
        {
            foreach (var prov in person.Provenances.Where(p => p.SourceKind == ContactSourceKind.GooglePeople))
            {
                prov.SyncState = SyncState.Pending;
            }
        }

        await db.SaveChangesAsync();
        var savedId = person.Id;
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == savedId);
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = $"Contato '{person.FullName}' salvo.";
        CloseModal();
    }

    private async Task SaveTaskModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalTaskTitle))
        {
            ModalErrorMessage = "Informe o título da tarefa.";
            return;
        }

        DateOnly? dueDate = null;
        if (!string.IsNullOrWhiteSpace(ModalTaskDueDate))
        {
            if (TryParsePtBrDate(ModalTaskDueDate, out var d))
            {
                dueDate = d;
            }
            else
            {
                ModalErrorMessage = "Data inválida. Use DD/MM/AAAA ou deixe em branco para sem prazo.";
                return;
            }
        }

        TimeOnly? reminderTime = null;
        if (!string.IsNullOrWhiteSpace(ModalTaskReminderTime))
        {
            if (TimeOnly.TryParseExact(ModalTaskReminderTime.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var tm))
            {
                reminderTime = tm;
            }
            else
            {
                ModalErrorMessage = "Horário inválido. Use HH:mm (ex.: 14:30).";
                return;
            }
        }

        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        TodoTask task;
        if (_modalTaskEditId.HasValue)
        {
            task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == _modalTaskEditId.Value)
                ?? new TodoTask();
            if (task.Id == Guid.Empty) db.TodoTasks.Add(task);
        }
        else
        {
            task = new TodoTask();
            db.TodoTasks.Add(task);
        }

        task.Title = ModalTaskTitle.Trim();
        task.ListName = string.IsNullOrWhiteSpace(ModalTaskListName) ? "Minhas tarefas" : ModalTaskListName.Trim();
        task.DueDate = dueDate;
        task.LocalReminderTime = reminderTime;
        task.IsStarred = ModalTaskIsStarred;
        task.Recurrence = ModalTaskRecurrence;
        task.SubtasksJson = TodoTaskHelper.SerializeSubtasks(
            ModalTaskSubtasks.Select(s => new TodoTaskSubtask(s.Title, s.IsDone)));
        task.Notes = string.IsNullOrWhiteSpace(ModalTaskNotes) ? null : ModalTaskNotes;
        task.IsCompleted = ModalTaskIsCompleted;
        task.CompletedAtUtc = ModalTaskIsCompleted ? (task.CompletedAtUtc ?? now) : null;
        task.UpdatedAtUtc = now;

        await db.SaveChangesAsync();
        var savedId = task.Id;
        await LoadScheduleAsync();
        SelectedTask = TasksList.FirstOrDefault(t => t.Id == savedId);
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = "Tarefa salva.";
        CloseModal();
    }

    private async Task SaveEventModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalEventTitle))
        {
            ModalErrorMessage = "Informe o título do evento.";
            return;
        }

        if (!TryParsePtBrDate(ModalEventDate, out var date))
        {
            ModalErrorMessage = "Data inválida. Use DD/MM/AAAA.";
            return;
        }

        TimeOnly startTime = new(9, 0);
        if (!ModalEventIsAllDay && !TimeOnly.TryParseExact(ModalEventStartTime.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out startTime))
        {
            ModalErrorMessage = "Horário inválido. Use HH:mm (ex: 14:30).";
            return;
        }

        var tz = Settings.ResolveTimeZone();
        var startLocal = date.ToDateTime(ModalEventIsAllDay ? TimeOnly.MinValue : startTime);
        var startUtc = new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)).ToUniversalTime();
        var endUtc = ModalEventIsAllDay ? startUtc.AddDays(1) : startUtc.AddHours(1);

        using var db = _vaultSession.CreateDbContext();
        ScheduleEvent ev;
        if (_modalEventEditId.HasValue)
        {
            ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == _modalEventEditId.Value) ?? new ScheduleEvent();
            if (ev.Id == Guid.Empty) db.ScheduleEvents.Add(ev);
        }
        else
        {
            ev = new ScheduleEvent();
            db.ScheduleEvents.Add(ev);
        }

        ev.Title = ModalEventTitle.Trim();
        ev.StartAtUtc = startUtc;
        ev.EndAtUtc = endUtc;
        ev.TimeZoneId = tz.Id;
        ev.IsAllDay = ModalEventIsAllDay;
        ev.AllDayStartDate = ModalEventIsAllDay ? date : null;
        ev.AllDayEndDate = ModalEventIsAllDay ? date.AddDays(1) : null;
        ev.Location = string.IsNullOrWhiteSpace(ModalEventLocation) ? null : ModalEventLocation.Trim();
        ev.Description = string.IsNullOrWhiteSpace(ModalEventDescription) ? null : ModalEventDescription.Trim();
        ev.UpdatedAtUtc = _timeProvider.GetUtcNow();

        await db.SaveChangesAsync();
        SelectedCalendarDate = date;
        CalendarDisplayYear = date.Year;
        CalendarDisplayMonth = date.Month;
        await LoadScheduleAsync();
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = "Evento salvo.";
        CloseModal();
    }

    private async Task SavePurchaseModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalPurchaseDesc))
        {
            ModalErrorMessage = "Informe a descrição da compra.";
            return;
        }

        if (ModalPurchaseAccount is null)
        {
            ModalErrorMessage = "Selecione uma conta ou cartão. Caso não exista, crie uma conta primeiro.";
            return;
        }

        if (!TryParseBrlToCents(ModalPurchaseAmount, out var cents) || cents <= 0)
        {
            ModalErrorMessage = "Informe um valor válido maior que zero.";
            return;
        }

        var date = TryParsePtBrDate(ModalPurchaseDate, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        _ = int.TryParse(ModalPurchaseInstallments, out var inst);
        var count = Math.Clamp(inst <= 0 ? 1 : inst, 1, 60);
        var modality = count > 1 ? PurchaseModality.Installments : PurchaseModality.CashOrSingle;

        await AddPurchaseAsync(ModalPurchaseDesc, cents, date, ModalPurchaseVendor, ModalPurchaseAccount.Id, modality, count);
        await RefreshDashboardIndicatorsAsync();
        CloseModal();
    }

    private async Task SaveAccountModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalAccountName))
        {
            ModalErrorMessage = "Informe o nome da conta ou cartão.";
            return;
        }

        _ = int.TryParse(ModalAccountDueDay, out var due);
        _ = int.TryParse(ModalAccountClosingOffset, out var offset);

        await AddPaymentAccountAsync(
            ModalAccountName,
            ModalAccountKind,
            due <= 0 ? 10 : due,
            ClosingRuleKind.DaysBeforeDueDate,
            offset <= 0 ? 7 : offset,
            ClosingDayPurchaseRule.NextCycle);
        CloseModal();
    }

    private async Task SaveBalanceIncomeModalAsync()
    {
        if (!TryParseBrlToCents(ModalBalanceAmount, out var cents))
        {
            ModalErrorMessage = "Informe um valor válido.";
            return;
        }

        var date = TryParsePtBrDate(ModalBalanceDate, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        if (ModalBalanceIsExpectedIncome)
        {
            if (string.IsNullOrWhiteSpace(ModalBalanceDesc) || cents <= 0)
            {
                ModalErrorMessage = "Informe a descrição e um valor positivo para a entrada prevista.";
                return;
            }
            await AddExpectedIncomeAsync(ModalBalanceDesc, cents, date);
        }
        else
        {
            await SetInitialBalanceAsync(cents, date);
        }

        CloseModal();
    }

    private async Task SaveSubscriptionModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalSubService))
        {
            ModalErrorMessage = "Informe o nome do serviço.";
            return;
        }

        _ = TryParseBrlToCents(ModalSubAmount, out var cents);
        if (cents <= 0)
        {
            ModalErrorMessage = "Informe um valor mensal válido.";
            return;
        }

        var payer = ModalSubIsPaidBySelf ? "Eu" : ModalSubPaidBy.Trim();
        if (string.IsNullOrWhiteSpace(payer))
        {
            ModalErrorMessage = "Informe quem é o responsável pelo pagamento.";
            return;
        }

        var nextDate = TryParsePtBrDate(ModalSubNextRenewal, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime.AddMonths(1));

        if (_modalSubEditId.HasValue)
        {
            using var db = _vaultSession.CreateDbContext();
            var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == _modalSubEditId.Value);
            if (sub is not null)
            {
                sub.ServiceName = ModalSubService.Trim();
                sub.InformativeAmountCents = cents;
                sub.IsPaidBySelf = ModalSubIsPaidBySelf;
                sub.PaidBy = payer;
                sub.NextRenewalDate = nextDate;
                sub.UpdatedAtUtc = _timeProvider.GetUtcNow();
                await db.SaveChangesAsync();
                await LoadSubscriptionsAsync();
                StatusMessage = "Assinatura atualizada.";
            }
        }
        else
        {
            await AddSubscriptionAsync(ModalSubService, payer, ModalSubIsPaidBySelf, cents, nextDate);
        }

        await RefreshDashboardIndicatorsAsync();
        CloseModal();
    }

    private async Task SaveNoteGroupModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalNoteGroupName))
        {
            ModalErrorMessage = "Informe o nome do grupo.";
            return;
        }

        await AddNoteGroupAsync(ModalNoteGroupName);
        CloseModal();
    }

    private async Task SaveNoteModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalNoteTitle))
        {
            ModalErrorMessage = "Informe o título da nota.";
            return;
        }

        await AddNoteAsync(ModalNoteTitle, ModalNoteBody, ModalNoteGroup?.Id);
        CloseModal();
    }

    private bool TryParsePtBrDate(string? raw, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var clean = raw.Trim();
        if (DateOnly.TryParseExact(clean, ["dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd"],
            DomainPrimitives.PtBrCulture, DateTimeStyles.None, out date))
        {
            return true;
        }

        if (DateOnly.TryParseExact(clean, ["dd/MM", "d/M"],
            DomainPrimitives.PtBrCulture, DateTimeStyles.None, out var partial))
        {
            var year = _timeProvider.GetLocalNow().Year;
            date = new DateOnly(year, partial.Month, Math.Min(partial.Day, DateTime.DaysInMonth(year, partial.Month)));
            return true;
        }

        return false;
    }

    private async Task RefreshDashboardIndicatorsAsync()
    {
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        if (CurrentSection == AppSection.Today)
        {
            await LoadTodayAsync();
        }
    }
}
