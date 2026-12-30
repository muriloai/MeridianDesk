using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.App.ViewModels;

public partial class MainViewModel
{
    partial void OnModalTaskListNameChanged(string value)
    {
        if (_modalTaskEditId.HasValue)
            return;
        var matchingSource = ModalTaskListSources.FirstOrDefault(source =>
            string.Equals(source.Name, value, StringComparison.OrdinalIgnoreCase));
        if (matchingSource is not null)
            ModalTaskListSource = matchingSource;
    }

    private void RefreshModalSourceChoices(Guid? ownerId, Guid? selectedCalendarId = null, Guid? selectedTaskListId = null)
    {
        ModalCalendarSources.Clear();
        foreach (var source in CalendarSources.Where(source => source.ConnectedAccountId == ownerId && !source.IsReadOnly))
            ModalCalendarSources.Add(source);
        ModalTaskListSources.Clear();
        foreach (var source in TaskListSources.Where(source => source.ConnectedAccountId == ownerId))
            ModalTaskListSources.Add(source);
        ModalNoteGroups.Clear();
        foreach (var group in NoteGroups.Where(g => g.OwnerAccountId == ownerId))
            ModalNoteGroups.Add(group);
        ModalPurchaseAccounts.Clear();
        foreach (var acc in PaymentAccounts.Where(a => a.OwnerAccountId == ownerId))
            ModalPurchaseAccounts.Add(acc);

        ModalCalendarSource = ModalCalendarSources.FirstOrDefault(source => source.Id == selectedCalendarId)
            ?? ModalCalendarSources.FirstOrDefault(source => source.IsDefault || source.IsPrimary);
        ModalTaskListSource = ModalTaskListSources.FirstOrDefault(source => source.Id == selectedTaskListId)
            ?? ModalTaskListSources.FirstOrDefault(source => source.IsDefault);
        if (ModalNoteGroup is not null && ModalNoteGroup.OwnerAccountId != ownerId)
            ModalNoteGroup = ModalNoteGroups.FirstOrDefault(g => g.Id == SelectedNoteGroupFilterId);
        if (ModalPurchaseAccount is null || ModalPurchaseAccount.OwnerAccountId != ownerId)
            ModalPurchaseAccount = ModalPurchaseAccounts.FirstOrDefault();
    }

    [ObservableProperty] private ActiveModalKind _activeModal = ActiveModalKind.None;
    [ObservableProperty] private bool _isModalOpen;
    [ObservableProperty] private bool _isPersonSaveConfirmOpen;
    [ObservableProperty] private string _personSaveConfirmMessage = string.Empty;
    [ObservableProperty] private string _modalTitle = string.Empty;
    [ObservableProperty] private string _modalErrorMessage = string.Empty;
    [ObservableProperty] private string _modalPrimaryActionText = "Salvar";
    private TransferRecordKind? _transferRecordKind;
    private Guid? _transferRecordId;
    private Guid? _activeTransferOperationId;
    [ObservableProperty] private string _transferRecordLabel = string.Empty;
    [ObservableProperty] private string _transferContainerLabel = "Destino";
    [ObservableProperty] private OwnerChoice? _selectedTransferDestination;
    [ObservableProperty] private OwnerContainerChoice? _selectedTransferContainer;
    [ObservableProperty] private string _selectedTransferMode = "Online";
    [ObservableProperty] private string _transferStatusText = string.Empty;
    [ObservableProperty] private bool _transferNeedsDuplicateConfirmation;
    [ObservableProperty] private bool _transferProceedDespiteDuplicates;
    public ObservableCollection<OwnerChoice> TransferDestinationChoices { get; } = [];
    public ObservableCollection<OwnerContainerChoice> TransferDestinationContainers { get; } = [];
    public IReadOnlyList<TransferModeOption> TransferModeOptions { get; } =
    [
        new("Online", Strings.Modal_TransferOnlineMode),
        new("Pendente", Strings.Modal_TransferPendingMode),
        new("Copiar", Strings.Modal_TransferCopyMode)
    ];

    partial void OnSelectedTransferDestinationChanged(OwnerChoice? value)
    {
        if (ActiveModal == ActiveModalKind.TransferOwner)
            _ = LoadTransferDestinationContainersAsync(value);
    }

    partial void OnTransferNeedsDuplicateConfirmationChanged(bool value) => OnPropertyChanged(nameof(CanSaveModal));
    partial void OnTransferProceedDespiteDuplicatesChanged(bool value) => OnPropertyChanged(nameof(CanSaveModal));

    [RelayCommand]
    public Task RequestTransferRecordAsync(object? item)
    {
        if (_recordTransferService is null || item is not IOwnedRecord)
            return Task.CompletedTask;
        if (TryGuardInlineUnsavedChanges(() => OpenTransferRecordModalCoreAsync(item)))
            return Task.CompletedTask;
        return OpenTransferRecordModalCoreAsync(item);
    }

    private async Task OpenTransferRecordModalCoreAsync(object? item)
    {
        if (_recordTransferService is null || item is not IOwnedRecord owned)
            return;
        switch (item)
        {
            case Person person:
                _transferRecordKind = TransferRecordKind.Contact;
                _transferRecordId = person.Id;
                TransferRecordLabel = person.FullName;
                break;
            case ScheduleEvent ev:
                _transferRecordKind = TransferRecordKind.Event;
                _transferRecordId = ev.Id;
                TransferRecordLabel = ev.Title;
                break;
            case TodoTask task:
                _transferRecordKind = TransferRecordKind.Task;
                _transferRecordId = task.Id;
                TransferRecordLabel = task.Title;
                break;
            case FinancialObligation obligation:
                _transferRecordKind = TransferRecordKind.Finance;
                _transferRecordId = obligation.Id;
                TransferRecordLabel = obligation.Description;
                break;
            case SubscriptionItem subscription:
                _transferRecordKind = TransferRecordKind.Subscription;
                _transferRecordId = subscription.Id;
                TransferRecordLabel = subscription.ServiceName;
                break;
            case NoteItem note:
                _transferRecordKind = TransferRecordKind.Note;
                _transferRecordId = note.Id;
                TransferRecordLabel = note.Title;
                break;
            default:
                return;
        }
        if (_transferRecordKind is null || _transferRecordId is null)
            return;
        TransferDestinationChoices.Clear();
        foreach (var choice in AvailableOwnerChoices.Where(choice => choice.AccountId != owned.OwnerAccountId))
            TransferDestinationChoices.Add(choice);
        SelectedTransferDestination = TransferDestinationChoices.FirstOrDefault(choice => choice.AccountId == Settings.DefaultOwnerAccountId)
            ?? TransferDestinationChoices.FirstOrDefault();
        SelectedTransferMode = "Online";
        TransferStatusText = string.Empty;
        TransferNeedsDuplicateConfirmation = false;
        TransferProceedDespiteDuplicates = false;
        _activeTransferOperationId = null;
        ModalOwnerLabel = OwnerLabelFor(owned.OwnerAccountId);
        TransferContainerLabel = _transferRecordKind.Value switch
        {
            TransferRecordKind.Event => Strings.Modal_DestCalendarLabel,
            TransferRecordKind.Task => Strings.Modal_DestTaskListLabel,
            TransferRecordKind.Note => Strings.Modal_DestNoteGroupLabel,
            TransferRecordKind.Finance => Strings.Modal_DestPaymentAccountLabel,
            _ => Strings.Common_Preview
        };
        OpenModal(ActiveModalKind.TransferOwner, Strings.Modal_TransferOwnerTitle, Strings.Modal_TransferOwnerConfirm);
        await LoadTransferDestinationContainersAsync(SelectedTransferDestination);
    }

    private async Task LoadTransferDestinationContainersAsync(OwnerChoice? destination)
    {
        TransferDestinationContainers.Clear();
        SelectedTransferContainer = null;
        if (destination is null || _transferRecordKind is null)
            return;
        var accountId = destination.AccountId;
        using var db = _vaultSession.CreateDbContext();
        switch (_transferRecordKind.Value)
        {
            case TransferRecordKind.Event:
                foreach (var source in await db.CalendarSources.AsNoTracking().Where(x => x.ConnectedAccountId == accountId && !x.IsReadOnly).OrderBy(x => x.Name).ToListAsync())
                    TransferDestinationContainers.Add(new OwnerContainerChoice(source.Id, source.Name));
                break;
            case TransferRecordKind.Task:
                foreach (var source in await db.TaskListSources.AsNoTracking().Where(x => x.ConnectedAccountId == accountId).OrderBy(x => x.Name).ToListAsync())
                    TransferDestinationContainers.Add(new OwnerContainerChoice(source.Id, source.Name));
                break;
            case TransferRecordKind.Note:
                foreach (var group in await db.NoteGroups.AsNoTracking().Where(x => x.OwnerAccountId == accountId).OrderBy(x => x.SortOrder).ThenBy(x => x.Name).ToListAsync())
                    TransferDestinationContainers.Add(new OwnerContainerChoice(group.Id, group.Name));
                break;
            case TransferRecordKind.Finance:
                foreach (var paymentAccount in await db.PaymentAccounts.AsNoTracking().Where(x => x.OwnerAccountId == accountId).OrderBy(x => x.Name).ToListAsync())
                    TransferDestinationContainers.Add(new OwnerContainerChoice(paymentAccount.Id, paymentAccount.Name));
                break;
        }
        SelectedTransferContainer = TransferDestinationContainers.FirstOrDefault();
    }

    private async Task SaveTransferOwnerModalAsync()
    {
        if (_recordTransferService is null || _transferRecordKind is null || _transferRecordId is null || SelectedTransferDestination is null)
        {
            ModalErrorMessage = Strings.Modal_SelectAvailableDest;
            return;
        }
        var destinationAccountId = SelectedTransferDestination.AccountId;
        var destinationContainerId = SelectedTransferContainer?.Id;

        if (SelectedTransferMode == "Copiar")
        {
            ModalErrorMessage = string.Empty;
            try
            {
                using var db = _vaultSession.CreateDbContext();
                var copyDomain = _transferRecordKind.Value switch
                {
                    TransferRecordKind.Contact => AppDomainCategory.Contacts,
                    TransferRecordKind.Event => AppDomainCategory.Calendar,
                    TransferRecordKind.Task => AppDomainCategory.Tasks,
                    TransferRecordKind.Note => AppDomainCategory.Notes,
                    TransferRecordKind.Finance => AppDomainCategory.Finance,
                    TransferRecordKind.Subscription => AppDomainCategory.Subscriptions,
                    _ => AppDomainCategory.Notes
                };

                var sourceId = _transferRecordId.Value;
                if (copyDomain == AppDomainCategory.Finance)
                {
                    var purchaseId = await db.FinancialObligations.AsNoTracking()
                        .Where(o => o.Id == sourceId)
                        .Select(o => (Guid?)o.PurchaseId)
                        .FirstOrDefaultAsync();
                    if (purchaseId.HasValue)
                        sourceId = purchaseId.Value;
                }

                var copyResult = await _intraVaultCopyMove.TransferAsync(
                    db, copyDomain, sourceId, destinationAccountId, MeridianDesk.Infrastructure.DataTransfer.RecordTransferMode.Copy);
                if (!copyResult.Succeeded)
                {
                    ModalErrorMessage = copyResult.ErrorMessage ?? Strings.Error_UnexpectedOperation;
                    return;
                }

                StatusMessage = Strings.Format(Strings.Modal_TransferCopyDoneFormat, SelectedTransferDestination.Label);
                CloseModal();
                await RefreshCurrentSectionAsync();
                await RefreshDashboardIndicatorsAsync();
                return;
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("Transfer", "CopyRecordAsync", ex, _transferRecordId?.ToString("N"));
                ModalErrorMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
                return;
            }
        }

        if ((_transferRecordKind is TransferRecordKind.Event or TransferRecordKind.Task or TransferRecordKind.Note or TransferRecordKind.Finance) && !destinationContainerId.HasValue)
        {
            ModalErrorMessage = Strings.Modal_ChooseDestContainerHint;
            return;
        }

        ModalErrorMessage = string.Empty;
        try
        {
            TransferActionResult result;
            if (SelectedTransferMode == "Pendente")
            {
                result = await _recordTransferService.StartDeferredAsync(_transferRecordKind.Value, _transferRecordId.Value, destinationAccountId, destinationContainerId);
            }
            else if (_activeTransferOperationId is Guid operationId)
            {
                result = await _recordTransferService.CompleteOnlineAsync(operationId, TransferProceedDespiteDuplicates);
            }
            else
            {
                result = await _recordTransferService.StartOnlineAsync(_transferRecordKind.Value, _transferRecordId.Value, destinationAccountId, destinationContainerId, TransferProceedDespiteDuplicates);
            }

            if (result.OperationId.HasValue)
                _activeTransferOperationId = result.OperationId;
            if (result.NeedsUserChoice)
            {
                TransferNeedsDuplicateConfirmation = true;
                TransferStatusText = result.Message + (result.MatchingHints is { Count: > 0 } ? "\n" + string.Join("\n", result.MatchingHints) : string.Empty);
                ModalErrorMessage = Strings.Modal_PossibleMatchesFound;
                TransferProceedDespiteDuplicates = false;
                return;
            }
            if (!result.Succeeded)
            {
                TransferStatusText = result.Message;
                ModalErrorMessage = result.Message;
                return;
            }

            StatusMessage = result.Message;
            CloseModal();
            await RefreshCurrentSectionAsync();
            await LoadSyncAuditAsync();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("Transfer", "SubmitTransferOwnerAsync", ex, _transferRecordId?.ToString("N"));
            ModalErrorMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_TransferFailedAuditPreserved, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
        }
    }

    private void OnModalDraftPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, this) && e.PropertyName?.StartsWith("Selected", StringComparison.Ordinal) == true)
            OnPropertyChanged(nameof(CanTransferSelectedRecord));
        if (ReferenceEquals(sender, this) && e.PropertyName is nameof(ModalHasChanges) or nameof(ModalErrorMessage) or nameof(ModalTitle) or nameof(ModalPrimaryActionText) or nameof(ModalOwnerLabel) or nameof(CanSaveModal))
            return;
        if (ReferenceEquals(sender, this) && e.PropertyName?.EndsWith("PreviewText", StringComparison.Ordinal) == true)
            return;
        if (!ReferenceEquals(sender, this) || e.PropertyName is null || e.PropertyName.StartsWith("Modal", StringComparison.Ordinal) ||
            e.PropertyName == nameof(SelectedCreationOwnerChoice) || e.PropertyName.StartsWith("SelectedTransfer", StringComparison.Ordinal))
            UpdateModalDirtyState();
    }

    [RelayCommand]
    public async Task TransferSelectedRecordAsync()
    {
        object? selected = SelectedPerson ?? (object?)SelectedEvent ?? (object?)SelectedTask ?? (object?)SelectedSubscription ?? (object?)SelectedNote;
        if (selected is not null)
            await RequestTransferRecordAsync(selected);
    }

    private void ObserveModalDraftItems()
    {
        foreach (var property in GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public).Where(p => p.Name.StartsWith("Modal", StringComparison.Ordinal)))
        {
            if (property.GetValue(this) is not INotifyCollectionChanged collection || !_observedModalDraftObjects.Add(collection))
                continue;
            collection.CollectionChanged += OnModalDraftCollectionChanged;
        }
        foreach (var property in GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public).Where(p => p.Name.StartsWith("Modal", StringComparison.Ordinal)))
        {
            if (property.GetValue(this) is not System.Collections.IEnumerable items || property.GetValue(this) is string)
                continue;
            foreach (var item in items)
                if (item is INotifyPropertyChanged observable && _observedModalDraftObjects.Add(observable))
                    observable.PropertyChanged += OnModalDraftPropertyChanged;
        }
    }

    private void OnModalDraftCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObserveModalDraftItems();
        UpdateModalDirtyState();
    }

    private string CaptureModalDraft()
    {
        var values = new SortedDictionary<string, object?>();
        foreach (var property in GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                     .Where(p => p.Name.StartsWith("Modal", StringComparison.Ordinal) &&
                         p.Name is not ("ModalHasChanges" or "ModalErrorMessage" or "ModalTitle" or "ModalPrimaryActionText" or "ModalOwnerLabel") &&
                         !p.Name.EndsWith("PreviewText", StringComparison.Ordinal)))
        {
            var value = property.GetValue(this);
            if (value is System.Collections.IEnumerable items && value is not string)
            {
                values[property.Name] = items.Cast<object?>().Select(item => item is null ? null : item is INotifyPropertyChanged
                    ? JsonSerializer.Serialize(item, item.GetType())
                    : item.GetType().GetProperty("Id")?.GetValue(item)?.ToString() ?? item.ToString()).ToArray();
            }
            else if (value is null || value.GetType().IsValueType || value is string)
                values[property.Name] = value;
            else
                values[property.Name] = value.GetType().GetProperty("Id")?.GetValue(value)?.ToString() ?? value.ToString();
        }
        values[nameof(SelectedCreationOwnerChoice)] = SelectedCreationOwnerChoice?.AccountId?.ToString("D") ?? "Local";
        values[nameof(SelectedTransferDestination)] = SelectedTransferDestination?.AccountId?.ToString("D") ?? "";
        values[nameof(SelectedTransferContainer)] = SelectedTransferContainer?.Id.ToString("D") ?? "";
        values[nameof(SelectedTransferMode)] = SelectedTransferMode;
        return JsonSerializer.Serialize(values);
    }

    private void UpdateModalDirtyState()
    {
        if (!IsModalOpen || ActiveModal is ActiveModalKind.ConfirmAction or ActiveModalKind.ConfirmRemoveAlert)
            return;
        ModalHasChanges = _modalDraftBaseline.Length > 0 && CaptureModalDraft() != _modalDraftBaseline;
        OnPropertyChanged(nameof(CanSaveModal));
    }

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
    private DateTimeOffset? _modalPersonOriginalUpdatedAtUtc;
    [ObservableProperty] private bool _isModalPersonEdit;
    [ObservableProperty] private string _modalPersonFullName = string.Empty;
    [ObservableProperty] private string _modalPersonNickname = string.Empty;
    [ObservableProperty] private string _modalPersonEmail = string.Empty;
    [ObservableProperty] private string _modalPersonBirthday = string.Empty;
    [ObservableProperty] private string _modalPersonNotes = string.Empty;
    [ObservableProperty] private bool _modalPersonMuteBirthdays;
    [ObservableProperty] private bool _modalPersonExcludeFromGoogleSync;
    public IReadOnlyList<string> PhoneTypeOptions { get; } = ["Celular", "Fixo", "Trabalho", "Outro"];
    public IReadOnlyList<string> EmailTypeOptions { get; } = ["Pessoal", "Trabalho", "Outro"];
    public IReadOnlyList<string> AddressTypeOptions { get; } = [Strings.Core_DefaultAddressHome, Strings.Form_LabelWork, Strings.Core_DefaultSocialOther];
    public IReadOnlyList<string> SocialPlatformOptions { get; } = ["Instagram", "Facebook", "LinkedIn", "X / Twitter", "Site", Strings.Core_DefaultSocialOther];
    public ObservableCollection<PersonPhoneDraft> ModalPersonPhones { get; } = [];
    public ObservableCollection<PersonEmailDraft> ModalPersonEmails { get; } = [];
    public ObservableCollection<PersonAddressDraft> ModalPersonAddresses { get; } = [];
    public ObservableCollection<PersonSocialProfileDraft> ModalPersonSocialProfiles { get; } = [];
    public ObservableCollection<PersonProvenance> ModalPersonProvenances { get; } = [];

    // --- Modal: Tarefa (estilo Google Tasks: lista, estrela, prazo opcional, hora, recorrência e subtarefas) ---
    private Guid? _modalTaskEditId;
    private DateTimeOffset? _modalTaskOriginalUpdatedAtUtc;
    [ObservableProperty] private string _modalTaskTitle = string.Empty;
    [ObservableProperty] private string _modalTaskListName = Strings.Core_MyTasks;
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
        new(TaskRecurrenceKind.None, Strings.Core_RecurrenceNone),
        new(TaskRecurrenceKind.Daily, Strings.Core_RecurrenceDaily),
        new(TaskRecurrenceKind.Weekly, Strings.Core_RecurrenceWeekly),
        new(TaskRecurrenceKind.Monthly, Strings.Core_RecurrenceMonthly),
        new(TaskRecurrenceKind.Yearly, Strings.Core_RecurrenceYearly)
    ];

    // --- Modal: Evento ---
    private Guid? _modalEventEditId;
    private DateTimeOffset? _modalEventOriginalUpdatedAtUtc;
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

    // --- Modal: Assinatura (com inteligência Pago por mim -> Quem paga + modalidade de cobrança) ---
    private Guid? _modalSubEditId;
    private DateTimeOffset? _modalSubOriginalUpdatedAtUtc;
    [ObservableProperty] private string _modalSubService = string.Empty;
    [ObservableProperty] private string _modalSubAmount = string.Empty;
    [ObservableProperty] private bool _modalSubIsPaidBySelf = true;
    [ObservableProperty] private string _modalSubPaidBy = "Eu";
    [ObservableProperty] private bool _isModalSubPaidByEditable;
    [ObservableProperty] private string _modalSubNextRenewal = string.Empty;
    [ObservableProperty] private string _modalSubReminderOffsetsDays = "30, 7, 0";
    [ObservableProperty] private SubscriptionBillingOption? _modalSubBillingOption;
    [ObservableProperty] private bool _isModalSubCustomBilling;
    [ObservableProperty] private string _modalSubCustomInterval = "1";
    [ObservableProperty] private RecurrenceUnit _modalSubCustomUnit = RecurrenceUnit.Months;

    public IReadOnlyList<SubscriptionBillingOption> SubscriptionBillingOptions { get; } =
    [
        new("Monthly", Strings.Conv_SubCycleMonthly, RecurrenceUnit.Months, 1),
        new("Weekly", Strings.Modal_SubBillingWeekly, RecurrenceUnit.Days, 7),
        new("Biweekly", Strings.Modal_SubBillingBiweekly, RecurrenceUnit.Days, 15),
        new("Bimonthly", Strings.Modal_SubBillingBimonthly, RecurrenceUnit.Months, 2),
        new("Quarterly", Strings.Modal_SubBillingQuarterly, RecurrenceUnit.Months, 3),
        new("Semiannual", Strings.Modal_SubBillingSemiannual, RecurrenceUnit.Months, 6),
        new("Annual", Strings.Conv_SubCycleAnnual, RecurrenceUnit.Years, 1),
        new("Custom", Strings.Modal_SubBillingCustom.TrimEnd('.'), RecurrenceUnit.Months, 1, IsCustom: true)
    ];

    public IReadOnlyList<RecurrenceUnitOption> RecurrenceUnitOptions { get; } =
    [
        new(RecurrenceUnit.Days, Strings.Modal_UnitDays),
        new(RecurrenceUnit.Months, Strings.Modal_UnitMonths),
        new(RecurrenceUnit.Years, Strings.Modal_UnitYears)
    ];

    partial void OnModalSubBillingOptionChanged(SubscriptionBillingOption? value)
    {
        IsModalSubCustomBilling = value?.IsCustom == true;
    }

    // --- Modal: Grupo de Notas / Nota ---
    [ObservableProperty] private string _modalNoteGroupName = string.Empty;
    [ObservableProperty] private string _modalNoteTitle = string.Empty;
    [ObservableProperty] private NoteGroup? _modalNoteGroup;
    [ObservableProperty] private string _modalNoteBody = string.Empty;
    [ObservableProperty] private bool _modalNoteExcludeFromGoogleSync;
    [ObservableProperty] private bool _modalPurchaseExcludeFromGoogleSync;
    [ObservableProperty] private bool _modalSubExcludeFromGoogleSync;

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
            Description = Strings.Common_Preview,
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
            ? Strings.Format(Strings.Modal_PurchaseInstallmentPreviewFormat, count, DomainPrimitives.FormatCurrency(first.AmountCents), first.DueDate, last.DueDate)
            : Strings.Format(Strings.Modal_PurchaseSinglePreviewFormat, DomainPrimitives.FormatCurrency(first.AmountCents), first.DueDate);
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
            Name = Strings.Common_Preview,
            Kind = ModalAccountKind,
            DueDayOfMonth = Math.Clamp(due <= 0 ? 10 : due, 1, 31),
            ClosingRuleKind = ClosingRuleKind.DaysBeforeDueDate,
            ClosingDayOrOffset = Math.Clamp(offset <= 0 ? 7 : offset, 1, 31),
            ClosingDayBehavior = ClosingDayPurchaseRule.NextCycle
        };
        var cycles = BillingCycleCalculator.PreviewNextCycles(acc, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime), 3);
        ModalAccountPreviewText = Strings.Modal_NextCyclesPrefix + string.Join("  |  ", cycles.Select(c => Strings.Format(Strings.Modal_CycleCloseDueFormat, c.ClosingDate, c.DueDate)));
    }

    private void OpenModal(ActiveModalKind kind, string title, string primaryActionText = "Salvar")
    {
        ModalErrorMessage = string.Empty;
        IsPersonSaveConfirmOpen = false;
        IsSubmittingModal = false;
        _modalSubmissionToken = Guid.NewGuid();
        ActiveModal = kind;
        ModalTitle = title;
        ModalPrimaryActionText = primaryActionText;
        var editing = kind switch
        {
            ActiveModalKind.PersonForm => _modalPersonEditId.HasValue,
            ActiveModalKind.TaskForm => _modalTaskEditId.HasValue,
            ActiveModalKind.EventForm => _modalEventEditId.HasValue,
            ActiveModalKind.SubscriptionForm => _modalSubEditId.HasValue,
            _ => false
        };
        var hasCreationOwner = kind is ActiveModalKind.PersonForm or ActiveModalKind.TaskForm or ActiveModalKind.EventForm or
            ActiveModalKind.PurchaseForm or ActiveModalKind.AccountForm or ActiveModalKind.BalanceIncomeForm or
            ActiveModalKind.SubscriptionForm or ActiveModalKind.NoteGroupForm or ActiveModalKind.NoteForm;
        ShowModalOwnerSelector = !editing && hasCreationOwner && IsAllOwnerContext;
        ShowModalOwnerBadge = editing;
        if (!editing)
            ResetCreationOwnerToDefault();
        IsModalOpen = true;
        ObserveModalDraftItems();
        _modalDraftBaseline = CaptureModalDraft();
        ModalHasChanges = false;
        OnPropertyChanged(nameof(IsModalEditing));
        OnPropertyChanged(nameof(CanSaveModal));
    }

    [RelayCommand]
    public void CloseModal()
    {
        _modalSubmissionToken = Guid.Empty;
        IsSubmittingModal = false;
        _discardModalOnConfirm = false;
        IsPersonSaveConfirmOpen = false;
        IsModalOpen = false;
        ActiveModal = ActiveModalKind.None;
        ModalErrorMessage = string.Empty;
        ModalPrimaryActionText = "Salvar";
        _modalDraftBaseline = string.Empty;
        ModalHasChanges = false;
    }

    [RelayCommand]
    public void RequestModalClose()
    {
        if (!ModalHasChanges)
        {
            CloseModal();
            return;
        }
        _discardModalOnConfirm = true;
        SaveConfirmTitle = Strings.Modal_DiscardFormTitle;
        SaveConfirmPrimaryText = Strings.Modal_DiscardButton;
        PersonSaveConfirmMessage = Strings.Modal_DiscardFormBody;
        IsPersonSaveConfirmOpen = true;
    }

    [RelayCommand]
    public async Task RequestModalPrimaryActionAsync()
    {
        if (IsSubmittingModal || !IsModalOpen || _modalSubmissionToken == Guid.Empty)
            return;
        ModalErrorMessage = string.Empty;
        if (IsModalEditing && !ModalHasChanges)
            return;
        if (ActiveModal == ActiveModalKind.PersonForm)
        {
            if (!TryValidatePersonModal(out _, out _, out _))
            {
                return;
            }
            PersonSaveConfirmMessage = Strings.Format(Strings.Modal_ConfirmPersonSaveBodyFormat, ModalPersonFullName.Trim());
            IsPersonSaveConfirmOpen = true;
            return;
        }

        await SaveActiveModalAsync();
    }

    [RelayCommand]
    public async Task ConfirmPersonSaveAsync()
    {
        if (IsSubmittingModal || !IsModalOpen || _modalSubmissionToken == Guid.Empty)
            return;
        IsPersonSaveConfirmOpen = false;
        if (_discardModalOnConfirm)
        {
            CloseModal();
            return;
        }
        await SaveActiveModalAsync();
    }

    [RelayCommand]
    public void CancelPersonSave()
    {
        IsPersonSaveConfirmOpen = false;
        _discardModalOnConfirm = false;
        SaveConfirmTitle = Strings.Modal_ConfirmPersonSaveTitle;
        SaveConfirmPrimaryText = Strings.Common_Yes;
    }

    private bool TryValidatePersonModal(out int? bdayDay, out int? bdayMonth, out int? bdayYear)
    {
        bdayDay = null;
        bdayMonth = null;
        bdayYear = null;

        if (string.IsNullOrWhiteSpace(ModalPersonFullName))
        {
            ModalErrorMessage = Strings.Modal_PersonNameRequired;
            return false;
        }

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
                ModalErrorMessage = Strings.Modal_InvalidBirthdayFormat;
                return false;
            }
        }

        return true;
    }

    [ObservableProperty] private string _confirmActionCopyText = string.Empty;
    public bool CanCopyConfirmActionText => !string.IsNullOrWhiteSpace(ConfirmActionCopyText);
    partial void OnConfirmActionCopyTextChanged(string value) => OnPropertyChanged(nameof(CanCopyConfirmActionText));

    [RelayCommand]
    public void OpenConfirmRemoveAlertModal(MeridianDesk.Core.Alerts.AlertItem? alert)
    {
        if (alert is null)
            return;
        _modalRemoveAlertId = alert.Id;
        ModalRemoveAlertTitle = alert.Title;
        ModalRemoveAlertSubtitle = alert.Subtitle ?? Strings.Format(Strings.Modal_AlertDateFormat, alert.OccurrenceDate);
        ModalRemoveAlertReason = string.Empty;
        OpenModal(ActiveModalKind.ConfirmRemoveAlert, Strings.Modal_RemoveAlertTitle, Strings.Modal_RemoveAlertConfirm);
    }

    public void OpenConfirmActionModal(
        string title,
        string subtitle,
        IEnumerable<string> bulletPoints,
        string primaryActionText,
        bool isDanger,
        Func<Task> onConfirm,
        string? copyDiffText = null)
    {
        _confirmActionCallback = onConfirm;
        ConfirmActionTitle = title;
        ConfirmActionSubtitle = subtitle;
        ConfirmActionIsDanger = isDanger;
        ConfirmActionIsInfoOnly = false;
        ConfirmActionCopyText = copyDiffText ?? string.Empty;
        ConfirmActionBulletPoints.Clear();
        foreach (var b in bulletPoints)
        {
            if (!string.IsNullOrWhiteSpace(b))
                ConfirmActionBulletPoints.Add(b);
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
        ConfirmActionCopyText = string.Empty;
        ConfirmActionBulletPoints.Clear();
        if (bulletPoints is not null)
        {
            foreach (var b in bulletPoints)
            {
                if (!string.IsNullOrWhiteSpace(b))
                    ConfirmActionBulletPoints.Add(b);
            }
        }
        OpenModal(ActiveModalKind.ConfirmAction, title, "Entendi");
    }

    [RelayCommand]
    public void OpenNewPersonModal()
    {
        _modalPersonEditId = null;
        _modalPersonOriginalUpdatedAtUtc = null;
        IsModalPersonEdit = false;
        ModalPersonFullName = string.Empty;
        ModalPersonNickname = string.Empty;
        ModalPersonPhones.Clear();
        ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
        ModalPersonEmails.Clear();
        ModalPersonEmails.Add(new PersonEmailDraft { Label = "Pessoal", Email = string.Empty });
        ModalPersonAddresses.Clear();
        ModalPersonSocialProfiles.Clear();
        ModalPersonProvenances.Clear();
        ModalPersonEmail = string.Empty;
        ModalPersonBirthday = string.Empty;
        ModalPersonNotes = string.Empty;
        ModalPersonMuteBirthdays = false;
        ModalPersonExcludeFromGoogleSync = false;
        OpenModal(ActiveModalKind.PersonForm, Strings.Modal_NewContactTitle);
    }

    [RelayCommand]
    public void OpenEditPersonModal(Person? person)
    {
        if (person is null)
            return;
        _modalPersonEditId = person.Id;
        _modalPersonOriginalUpdatedAtUtc = person.UpdatedAtUtc;
        ModalOwnerLabel = OwnerLabelFor(person.OwnerAccountId);
        IsModalPersonEdit = true;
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

        ModalPersonEmails.Clear();
        foreach (var email in person.Emails)
        {
            ModalPersonEmails.Add(new PersonEmailDraft
            {
                Label = string.IsNullOrWhiteSpace(email.Label) ? "Pessoal" : email.Label,
                Email = email.Email
            });
        }
        if (ModalPersonEmails.Count == 0)
        {
            ModalPersonEmails.Add(new PersonEmailDraft { Label = "Pessoal", Email = string.Empty });
        }

        ModalPersonAddresses.Clear();
        foreach (var addr in person.Addresses)
        {
            ModalPersonAddresses.Add(new PersonAddressDraft
            {
                Label = string.IsNullOrWhiteSpace(addr.Label) ? "Casa" : addr.Label,
                AddressText = addr.AddressText
            });
        }

        ModalPersonSocialProfiles.Clear();
        foreach (var soc in person.SocialProfiles)
        {
            ModalPersonSocialProfiles.Add(new PersonSocialProfileDraft
            {
                Platform = string.IsNullOrWhiteSpace(soc.Platform) ? "Instagram" : soc.Platform,
                HandleOrUrl = soc.HandleOrUrl
            });
        }

        ModalPersonProvenances.Clear();
        foreach (var prov in person.Provenances)
        {
            ModalPersonProvenances.Add(prov);
        }

        ModalPersonEmail = person.Emails.FirstOrDefault()?.Email ?? string.Empty;
        ModalPersonBirthday = person.BirthdayDay.HasValue && person.BirthdayMonth.HasValue
            ? person.BirthdayYear.HasValue
                ? $"{person.BirthdayDay.Value:D2}/{person.BirthdayMonth.Value:D2}/{person.BirthdayYear.Value:D4}"
                : $"{person.BirthdayDay.Value:D2}/{person.BirthdayMonth.Value:D2}"
            : string.Empty;
        ModalPersonNotes = person.Notes ?? string.Empty;
        ModalPersonMuteBirthdays = person.MuteBirthdays;
        ModalPersonExcludeFromGoogleSync = person.ExcludeFromGoogleSync;
        OpenModal(ActiveModalKind.PersonForm, Strings.Modal_EditContactTitle);
    }

    [RelayCommand]
    public void AddModalPersonPhone()
    {
        ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
    }

    [RelayCommand]
    public void RemoveModalPersonPhone(PersonPhoneDraft? item)
    {
        if (item is null)
            return;
        ModalPersonPhones.Remove(item);
        if (ModalPersonPhones.Count == 0)
        {
            ModalPersonPhones.Add(new PersonPhoneDraft { Label = "Celular", Number = string.Empty, IsWhatsApp = true });
        }
    }

    [RelayCommand]
    public void AddModalPersonEmail()
    {
        ModalPersonEmails.Add(new PersonEmailDraft { Label = "Pessoal", Email = string.Empty });
    }

    [RelayCommand]
    public void RemoveModalPersonEmail(PersonEmailDraft? item)
    {
        if (item is null)
            return;
        ModalPersonEmails.Remove(item);
        if (ModalPersonEmails.Count == 0)
        {
            ModalPersonEmails.Add(new PersonEmailDraft { Label = "Pessoal", Email = string.Empty });
        }
    }

    [RelayCommand]
    public void AddModalPersonAddress()
    {
        ModalPersonAddresses.Add(new PersonAddressDraft { Label = "Casa", AddressText = string.Empty });
    }

    [RelayCommand]
    public void RemoveModalPersonAddress(PersonAddressDraft? item)
    {
        if (item is null)
            return;
        ModalPersonAddresses.Remove(item);
    }

    [RelayCommand]
    public void AddModalPersonSocialProfile()
    {
        ModalPersonSocialProfiles.Add(new PersonSocialProfileDraft { Platform = "Instagram", HandleOrUrl = string.Empty });
    }

    [RelayCommand]
    public void RemoveModalPersonSocialProfile(PersonSocialProfileDraft? item)
    {
        if (item is null)
            return;
        ModalPersonSocialProfiles.Remove(item);
    }

    [RelayCommand]
    public void OpenNewTaskModal()
    {
        _modalTaskEditId = null;
        _modalTaskOriginalUpdatedAtUtc = null;
        RefreshModalSourceChoices(IsAllOwnerContext ? SelectedCreationOwnerChoice?.AccountId : ActiveOwnerContext.AccountId);
        ModalTaskTitle = string.Empty;
        ModalTaskListName = string.Equals(SelectedTaskListFilter, Strings.Common_All_Fem, StringComparison.OrdinalIgnoreCase)
            ? Strings.Core_MyTasks
            : SelectedTaskListFilter;
        ModalTaskDueDate = string.Empty;
        ModalTaskReminderTime = string.Empty;
        ModalTaskIsStarred = false;
        ModalTaskRecurrence = TaskRecurrenceKind.None;
        ModalNewSubtaskTitle = string.Empty;
        ModalTaskNotes = string.Empty;
        ModalTaskIsCompleted = false;
        ModalTaskSubtasks.Clear();
        OpenModal(ActiveModalKind.TaskForm, Strings.Modal_NewTaskTitle);
    }

    [RelayCommand]
    public void OpenEditTaskModal(TodoTask? task)
    {
        if (task is null)
            return;
        _modalTaskEditId = task.Id;
        _modalTaskOriginalUpdatedAtUtc = task.UpdatedAtUtc;
        RefreshModalSourceChoices(task.OwnerAccountId, selectedTaskListId: task.TaskListSourceId);
        ModalOwnerLabel = OwnerLabelFor(task.OwnerAccountId);
        ModalTaskTitle = task.Title;
        ModalTaskListName = string.IsNullOrWhiteSpace(task.ListName) ? Strings.Core_MyTasks : task.ListName;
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
        OpenModal(ActiveModalKind.TaskForm, Strings.Modal_EditTaskTitle);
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
        _modalEventOriginalUpdatedAtUtc = null;
        RefreshModalSourceChoices(IsAllOwnerContext ? SelectedCreationOwnerChoice?.AccountId : ActiveOwnerContext.AccountId);
        var targetDate = initialDate ?? (SelectedCalendarDate == default
            ? DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime)
            : SelectedCalendarDate);
        ModalEventTitle = string.Empty;
        ModalEventDate = targetDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        ModalEventStartTime = "09:00";
        ModalEventIsAllDay = false;
        ModalEventLocation = string.Empty;
        ModalEventDescription = string.Empty;
        OpenModal(ActiveModalKind.EventForm, Strings.Modal_NewEventTitle);
    }

    [RelayCommand]
    public void OpenEditEventModal(ScheduleEvent? ev)
    {
        if (ev is null)
            return;
        _modalEventEditId = ev.Id;
        _modalEventOriginalUpdatedAtUtc = ev.UpdatedAtUtc;
        RefreshModalSourceChoices(ev.OwnerAccountId, selectedCalendarId: ev.CalendarSourceId);
        ModalOwnerLabel = OwnerLabelFor(ev.OwnerAccountId);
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
        OpenModal(ActiveModalKind.EventForm, Strings.Modal_EditEventTitle);
    }

    [RelayCommand]
    public async Task OpenNewPurchaseModalAsync()
    {
        if (PaymentAccounts.Count == 0 && !IsLocked && _vaultSession.IsVaultOpened)
        {
            await LoadFinanceAsync();
        }
        OpenModal(ActiveModalKind.PurchaseForm, Strings.Modal_NewPurchaseTitle);
        RefreshModalSourceChoices(IsAllOwnerContext ? SelectedCreationOwnerChoice?.AccountId : ActiveOwnerContext.AccountId);
        ModalPurchaseDesc = string.Empty;
        ModalPurchaseVendor = string.Empty;
        ModalPurchaseAmount = string.Empty;
        ModalPurchaseAccount = ModalPurchaseAccounts.FirstOrDefault();
        ModalPurchaseInstallments = "1";
        ModalPurchaseDate = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        ModalPurchasePreviewText = string.Empty;
        _modalDraftBaseline = CaptureModalDraft();
        ModalHasChanges = false;
        RefreshModalPurchasePreview();
    }

    [RelayCommand]
    public void OpenNewAccountModal()
    {
        ModalAccountName = string.Empty;
        ModalAccountKind = PaymentAccountKind.CreditCard;
        ModalAccountDueDay = "10";
        ModalAccountClosingOffset = "7";
        OpenModal(ActiveModalKind.AccountForm, Strings.Modal_NewAccountTitle);
        RefreshModalAccountPreview();
    }

    [RelayCommand]
    public void OpenBalanceIncomeModal(bool asIncome = false)
    {
        ModalBalanceModeToggle(asIncome);
        OpenModal(ActiveModalKind.BalanceIncomeForm, asIncome ? Strings.Modal_AddExpectedIncomeTitle : Strings.Modal_UpdateBalanceOrIncomeTitle);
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
        _modalSubOriginalUpdatedAtUtc = null;
        ModalSubService = string.Empty;
        ModalSubAmount = string.Empty;
        ModalSubIsPaidBySelf = true;
        ModalSubPaidBy = "Eu";
        IsModalSubPaidByEditable = false;
        ModalSubBillingOption = SubscriptionBillingOptions[0];
        ModalSubCustomInterval = "1";
        ModalSubCustomUnit = RecurrenceUnit.Months;
        ModalSubNextRenewal = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime.AddMonths(1)).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        ModalSubReminderOffsetsDays = "30, 7, 0";
        OpenModal(ActiveModalKind.SubscriptionForm, Strings.Modal_NewSubscriptionTitle);
    }

    [RelayCommand]
    public void OpenEditSubscriptionModal(SubscriptionItem? sub)
    {
        if (sub is null)
            return;
        _modalSubEditId = sub.Id;
        _modalSubOriginalUpdatedAtUtc = sub.UpdatedAtUtc;
        ModalOwnerLabel = OwnerLabelFor(sub.OwnerAccountId);
        ModalSubService = sub.ServiceName;
        ModalSubAmount = (sub.InformativeAmountCents / 100m).ToString("N2", DomainPrimitives.PtBrCulture);
        ModalSubIsPaidBySelf = sub.IsPaidBySelf;
        ModalSubPaidBy = sub.IsPaidBySelf ? "Eu" : sub.PaidBy;
        IsModalSubPaidByEditable = !sub.IsPaidBySelf;

        var interval = Math.Max(1, sub.PeriodInterval);
        var matchedPreset = SubscriptionBillingOptions.FirstOrDefault(o =>
            !o.IsCustom && o.Unit == sub.PeriodUnit && o.Interval == interval);
        ModalSubBillingOption = matchedPreset ?? SubscriptionBillingOptions[^1];
        ModalSubCustomInterval = interval.ToString(CultureInfo.InvariantCulture);
        ModalSubCustomUnit = sub.PeriodUnit;

        ModalSubNextRenewal = sub.NextRenewalDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        try
        {
            ModalSubReminderOffsetsDays = string.Join(", ", JsonSerializer.Deserialize<int[]>(sub.ReminderOffsetsDaysJson) ?? [30, 7, 0]);
        }
        catch (JsonException) { ModalSubReminderOffsetsDays = "30, 7, 0"; }
        OpenModal(ActiveModalKind.SubscriptionForm, Strings.Modal_EditSubscriptionTitle);
    }

    [RelayCommand]
    public void OpenNewNoteGroupModal()
    {
        ModalNoteGroupName = string.Empty;
        OpenModal(ActiveModalKind.NoteGroupForm, Strings.Modal_NewNoteGroupTitle);
    }

    [RelayCommand]
    public async Task OpenNewNoteModalAsync()
    {
        if (NoteGroups.Count == 0 && !IsLocked && _vaultSession.IsVaultOpened)
        {
            await LoadNotesAsync();
        }
        OpenModal(ActiveModalKind.NoteForm, Strings.Modal_NewNoteTitle);
        RefreshModalSourceChoices(IsAllOwnerContext ? SelectedCreationOwnerChoice?.AccountId : ActiveOwnerContext.AccountId);
        ModalNoteTitle = string.Empty;
        ModalNoteGroup = SelectedNoteGroupFilterId.HasValue
            ? ModalNoteGroups.FirstOrDefault(g => g.Id == SelectedNoteGroupFilterId.Value)
            : null;
        ModalNoteBody = string.Empty;
        _modalDraftBaseline = CaptureModalDraft();
        ModalHasChanges = false;
    }

    [RelayCommand]
    public Task SaveActiveModalAsync()
    {
        var token = _modalSubmissionToken;
        var modal = ActiveModal;
        if (!IsModalOpen || modal == ActiveModalKind.None || token == Guid.Empty || IsSubmittingModal)
            return Task.CompletedTask;

        return _actionGate.TryRunAsync($"modal:submit:{token:N}", async () =>
        {
            if (!IsModalOpen || _modalSubmissionToken != token || ActiveModal != modal)
                return;

            IsSubmittingModal = true;
            ModalErrorMessage = string.Empty;
            try
            {
                switch (modal)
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
                    case ActiveModalKind.TransferOwner:
                        await SaveTransferOwnerModalAsync();
                        break;
                    case ActiveModalKind.ConfirmRemoveAlert:
                        await ConfirmRemoveAlertModalAsync();
                        break;
                    case ActiveModalKind.ConfirmAction:
                        await ConfirmGenericActionModalAsync();
                        break;
                }
            }
            finally
            {
                IsSubmittingModal = false;
            }
        });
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
            ? Strings.Modal_AlertRemovedDefaultReason
            : ModalRemoveAlertReason.Trim();
        var res = await _alertEngine.RemoveAlertAsync(_modalRemoveAlertId.Value, reason);
        if (!res.IsSuccess)
        {
            ModalErrorMessage = res.ErrorMessage ?? Strings.Modal_AlertRemoveFailed;
            return;
        }

        await LoadAlertsAsync();
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = Strings.Format(Strings.Modal_AlertRemovedStatusFormat, ModalRemoveAlertTitle);
        CloseModal();
    }

    private async Task SavePersonModalAsync()
    {
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, _modalPersonEditId ?? Guid.Empty);
        if (!TryValidatePersonModal(out var bdayDay, out var bdayMonth, out var bdayYear))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        Person? person;
        var isEdit = _modalPersonEditId.HasValue;
        if (isEdit)
        {
            person = await InActiveContext(db.People)
                .Include(p => p.Phones)
                .Include(p => p.Emails)
                .Include(p => p.Addresses)
                .Include(p => p.SocialProfiles)
                .Include(p => p.Provenances)
                .FirstOrDefaultAsync(p => p.Id == _modalPersonEditId!.Value);
            if (person is null)
            {
                ModalErrorMessage = Strings.Modal_ContactUnavailableRefresh;
                return;
            }
            if (_modalPersonOriginalUpdatedAtUtc != person.UpdatedAtUtc)
            {
                ModalErrorMessage = Strings.Modal_ContactStaleConcurrent;
                return;
            }
        }
        else
        {
            person = new Person { CreatedAtUtc = now, OwnerAccountId = await ResolveNewRecordOwnerAsync() };
            db.People.Add(person);
        }

        person.FullName = ModalPersonFullName.Trim();
        person.Nickname = string.IsNullOrWhiteSpace(ModalPersonNickname) ? null : ModalPersonNickname.Trim();
        person.BirthdayDay = bdayDay;
        person.BirthdayMonth = bdayMonth;
        person.BirthdayYear = bdayYear;
        person.Notes = string.IsNullOrWhiteSpace(ModalPersonNotes) ? null : ModalPersonNotes;
        person.MuteBirthdays = ModalPersonMuteBirthdays;
        person.ExcludeFromGoogleSync = ModalPersonExcludeFromGoogleSync;
        person.UpdatedAtUtc = now;

        person.Phones.Clear();
        foreach (var draft in ModalPersonPhones)
        {
            if (string.IsNullOrWhiteSpace(draft.Number))
                continue;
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

        person.Emails.Clear();
        var validEmailDrafts = ModalPersonEmails.Where(e => !string.IsNullOrWhiteSpace(e.Email)).ToList();
        if (validEmailDrafts.Count > 0)
        {
            foreach (var draft in validEmailDrafts)
            {
                var cleanEmail = draft.Email.Trim();
                person.Emails.Add(new PersonEmail
                {
                    PersonId = person.Id,
                    Email = cleanEmail,
                    NormalizedEmail = PhoneNormalizer.NormalizeEmail(cleanEmail),
                    Label = string.IsNullOrWhiteSpace(draft.Label) ? "Pessoal" : draft.Label.Trim()
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(ModalPersonEmail))
        {
            var emailClean = ModalPersonEmail.Trim();
            person.Emails.Add(new PersonEmail
            {
                PersonId = person.Id,
                Email = emailClean,
                NormalizedEmail = PhoneNormalizer.NormalizeEmail(emailClean),
                Label = "Pessoal"
            });
        }

        person.Addresses.Clear();
        foreach (var draft in ModalPersonAddresses)
        {
            if (string.IsNullOrWhiteSpace(draft.AddressText))
                continue;
            person.Addresses.Add(new PersonAddress
            {
                PersonId = person.Id,
                Label = string.IsNullOrWhiteSpace(draft.Label) ? "Casa" : draft.Label.Trim(),
                AddressText = draft.AddressText.Trim()
            });
        }

        person.SocialProfiles.Clear();
        foreach (var draft in ModalPersonSocialProfiles)
        {
            if (string.IsNullOrWhiteSpace(draft.HandleOrUrl))
                continue;
            person.SocialProfiles.Add(new PersonSocialProfile
            {
                PersonId = person.Id,
                Platform = string.IsNullOrWhiteSpace(draft.Platform) ? "Outro" : draft.Platform.Trim(),
                HandleOrUrl = draft.HandleOrUrl.Trim()
            });
        }

        if (isEdit)
        {
            foreach (var prov in person.Provenances.Where(p => p.SourceKind == ContactSourceKind.GooglePeople))
            {
                if (prov.SyncState != SyncState.NeedsAttention)
                {
                    prov.SyncState = SyncState.Pending;
                }
            }
        }

        await db.SaveChangesAsync();
        var savedId = person.Id;
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == savedId);
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Format(Strings.VM_ContactSavedFormat, person.FullName);
        CloseModal();
    }

    private async Task SaveTaskModalAsync()
    {
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, _modalTaskEditId ?? Guid.Empty);
        if (string.IsNullOrWhiteSpace(ModalTaskTitle))
        {
            ModalErrorMessage = Strings.Modal_TaskTitleRequired;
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
                ModalErrorMessage = Strings.Modal_InvalidDateOrBlank;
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
                ModalErrorMessage = Strings.Modal_InvalidTimeExample;
                return;
            }
        }

        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var taskOwnerId = _modalTaskEditId.HasValue
            ? await InActiveContext(db.TodoTasks).Where(existing => existing.Id == _modalTaskEditId.Value).Select(existing => existing.OwnerAccountId).FirstOrDefaultAsync()
            : await ResolveNewRecordOwnerAsync();
        if (ModalTaskListSource is null || ModalTaskListSource.ConnectedAccountId != taskOwnerId)
        {
            ModalErrorMessage = Strings.Modal_SelectOwnerTaskList;
            return;
        }
        TodoTask task;
        if (_modalTaskEditId.HasValue)
        {
            task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == _modalTaskEditId.Value)
                ?? null!;
            if (task is null)
            {
                ModalErrorMessage = Strings.Modal_TaskUnavailableRefresh;
                return;
            }
            if (_modalTaskOriginalUpdatedAtUtc != task.UpdatedAtUtc)
            {
                ModalErrorMessage = Strings.Modal_TaskStaleConcurrent;
                return;
            }
        }
        else
        {
            task = new TodoTask { OwnerAccountId = taskOwnerId, SyncState = taskOwnerId is null ? SyncState.Synced : SyncState.Pending };
            db.TodoTasks.Add(task);
        }

        task.Title = ModalTaskTitle.Trim();
        task.TaskListSourceId = ModalTaskListSource.Id;
        task.ListName = ModalTaskListSource.Name;
        task.DueDate = dueDate;
        task.LocalReminderTime = reminderTime;
        task.IsStarred = ModalTaskIsStarred;
        task.Recurrence = ModalTaskRecurrence;
        task.SubtasksJson = TodoTaskHelper.SerializeSubtasks(
            ModalTaskSubtasks.Select(s => new TodoTaskSubtask(s.Title, s.IsDone)));
        task.Notes = string.IsNullOrWhiteSpace(ModalTaskNotes) ? null : ModalTaskNotes;
        task.IsCompleted = ModalTaskIsCompleted;
        task.CompletedAtUtc = ModalTaskIsCompleted ? (task.CompletedAtUtc ?? now) : null;
        if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
        {
            task.SyncState = SyncState.Pending;
        }
        task.UpdatedAtUtc = now;

        await db.SaveChangesAsync();
        var savedId = task.Id;
        await LoadScheduleAsync();
        SelectedTask = TasksList.FirstOrDefault(t => t.Id == savedId);
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Modal_TaskSaved;
        CloseModal();
    }

    private async Task SaveEventModalAsync()
    {
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Event, _modalEventEditId ?? Guid.Empty);
        if (string.IsNullOrWhiteSpace(ModalEventTitle))
        {
            ModalErrorMessage = Strings.Modal_EventTitleRequired;
            return;
        }

        if (!TryParsePtBrDate(ModalEventDate, out var date))
        {
            ModalErrorMessage = Strings.Modal_InvalidDateFormat;
            return;
        }

        TimeOnly startTime = new(9, 0);
        if (!ModalEventIsAllDay && !TimeOnly.TryParseExact(ModalEventStartTime.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out startTime))
        {
            ModalErrorMessage = Strings.Modal_InvalidTimeExample;
            return;
        }

        var tz = Settings.ResolveTimeZone();
        var startLocal = date.ToDateTime(ModalEventIsAllDay ? TimeOnly.MinValue : startTime);
        var startUtc = new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)).ToUniversalTime();
        var endUtc = ModalEventIsAllDay ? startUtc.AddDays(1) : startUtc.AddHours(1);

        using var db = _vaultSession.CreateDbContext();
        var eventOwnerId = _modalEventEditId.HasValue
            ? await InActiveContext(db.ScheduleEvents).Where(existing => existing.Id == _modalEventEditId.Value).Select(existing => existing.OwnerAccountId).FirstOrDefaultAsync()
            : await ResolveNewRecordOwnerAsync();
        if (ModalCalendarSource is null || ModalCalendarSource.ConnectedAccountId != eventOwnerId)
        {
            ModalErrorMessage = Strings.Modal_SelectOwnerCalendar;
            return;
        }
        ScheduleEvent ev;
        if (_modalEventEditId.HasValue)
        {
            ev = await InActiveContext(db.ScheduleEvents).FirstOrDefaultAsync(e => e.Id == _modalEventEditId.Value)
                ?? null!;
            if (ev is null)
            {
                ModalErrorMessage = Strings.Modal_EventUnavailableRefresh;
                return;
            }
            if (_modalEventOriginalUpdatedAtUtc != ev.UpdatedAtUtc)
            {
                ModalErrorMessage = Strings.Modal_EventStaleConcurrent;
                return;
            }
        }
        else
        {
            ev = new ScheduleEvent { OwnerAccountId = eventOwnerId, SyncState = eventOwnerId is null ? SyncState.Synced : SyncState.Pending };
            db.ScheduleEvents.Add(ev);
        }

        ev.Title = ModalEventTitle.Trim();
        ev.CalendarSourceId = ModalCalendarSource.Id;
        ev.StartAtUtc = startUtc;
        ev.EndAtUtc = endUtc;
        ev.TimeZoneId = tz.Id;
        ev.IsAllDay = ModalEventIsAllDay;
        ev.AllDayStartDate = ModalEventIsAllDay ? date : null;
        ev.AllDayEndDate = ModalEventIsAllDay ? date.AddDays(1) : null;
        ev.Location = string.IsNullOrWhiteSpace(ModalEventLocation) ? null : ModalEventLocation.Trim();
        ev.Description = string.IsNullOrWhiteSpace(ModalEventDescription) ? null : ModalEventDescription.Trim();
        if (!string.IsNullOrWhiteSpace(ev.ExternalEventId) && ev.SyncState != SyncState.NeedsAttention)
        {
            ev.SyncState = SyncState.Pending;
        }
        ev.UpdatedAtUtc = _timeProvider.GetUtcNow();

        await db.SaveChangesAsync();
        SelectedCalendarDate = date;
        CalendarDisplayYear = date.Year;
        CalendarDisplayMonth = date.Month;
        await LoadScheduleAsync();
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Modal_EventSaved;
        CloseModal();
    }

    private async Task SavePurchaseModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalPurchaseDesc))
        {
            ModalErrorMessage = Strings.Modal_PurchaseDescRequired;
            return;
        }

        if (ModalPurchaseAccount is null)
        {
            ModalErrorMessage = Strings.Modal_PurchaseAccountRequired;
            return;
        }

        if (!TryParseBrlToCents(ModalPurchaseAmount, out var cents) || cents <= 0)
        {
            ModalErrorMessage = Strings.Modal_AmountPositiveRequired;
            return;
        }

        var date = TryParsePtBrDate(ModalPurchaseDate, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        _ = int.TryParse(ModalPurchaseInstallments, out var inst);
        var count = Math.Clamp(inst <= 0 ? 1 : inst, 1, 60);
        var modality = count > 1 ? PurchaseModality.Installments : PurchaseModality.CashOrSingle;

        await AddPurchaseAsync(ModalPurchaseDesc, cents, date, ModalPurchaseVendor, ModalPurchaseAccount.Id, modality, count);
        if (ModalPurchaseExcludeFromGoogleSync)
        {
            using var db = _vaultSession.CreateDbContext();
            var latest = (await db.Purchases.Where(p => p.Description == ModalPurchaseDesc.Trim() && p.TotalAmountCents == cents).ToListAsync())
                .OrderByDescending(p => p.CreatedAtUtc)
                .FirstOrDefault();
            if (latest is not null)
            {
                latest.ExcludeFromGoogleSync = true;
                await db.SaveChangesAsync();
            }
        }
        ModalPurchaseExcludeFromGoogleSync = false;
        await RefreshDashboardIndicatorsAsync();
        CloseModal();
    }

    private async Task SaveAccountModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalAccountName))
        {
            ModalErrorMessage = Strings.Modal_AccountNameRequired;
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
            ModalErrorMessage = Strings.Modal_ValidAmountRequired;
            return;
        }

        var date = TryParsePtBrDate(ModalBalanceDate, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

        if (ModalBalanceIsExpectedIncome)
        {
            if (string.IsNullOrWhiteSpace(ModalBalanceDesc) || cents <= 0)
            {
                ModalErrorMessage = Strings.Modal_ExpectedIncomeRequired;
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
            ModalErrorMessage = Strings.Modal_ServiceNameRequired;
            return;
        }

        _ = TryParseBrlToCents(ModalSubAmount, out var cents);
        if (cents <= 0)
        {
            ModalErrorMessage = Strings.Modal_AmountPositiveRequired;
            return;
        }

        var payer = ModalSubIsPaidBySelf ? Strings.Core_Self : ModalSubPaidBy.Trim();
        if (string.IsNullOrWhiteSpace(payer))
        {
            ModalErrorMessage = Strings.Modal_PayerRequired;
            return;
        }

        var option = ModalSubBillingOption ?? SubscriptionBillingOptions[0];
        var periodUnit = option.IsCustom ? ModalSubCustomUnit : option.Unit;
        var periodInterval = option.Interval;
        if (option.IsCustom)
        {
            if (!int.TryParse(ModalSubCustomInterval.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out periodInterval) ||
                periodInterval < 1 || periodInterval > 365)
            {
                ModalErrorMessage = Strings.Modal_ValidCycleIntervalRequired;
                return;
            }
        }

        var nextDate = TryParsePtBrDate(ModalSubNextRenewal, out var parsed)
            ? parsed
            : DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime.AddMonths(1));
        var reminderOffsets = ModalSubReminderOffsetsDays.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : -1)
            .ToArray();
        if (reminderOffsets.Length is 0 or > 10 || reminderOffsets.Any(days => days is < 0 or > 365))
        {
            ModalErrorMessage = Strings.Modal_ValidReminderLeadsRequired;
            return;
        }
        var reminderOffsetsJson = JsonSerializer.Serialize(reminderOffsets.Distinct().OrderByDescending(days => days));

        if (_modalSubEditId.HasValue)
        {
            await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Subscription, _modalSubEditId.Value);
            using var db = _vaultSession.CreateDbContext();
            var sub = await InActiveContext(db.Subscriptions).FirstOrDefaultAsync(s => s.Id == _modalSubEditId.Value);
            if (sub is null)
            {
                ModalErrorMessage = Strings.Modal_SubUnavailableRefresh;
                return;
            }
            if (_modalSubOriginalUpdatedAtUtc != sub.UpdatedAtUtc)
            {
                ModalErrorMessage = Strings.Modal_SubStaleConcurrent;
                return;
            }

            sub.ServiceName = ModalSubService.Trim();
            sub.InformativeAmountCents = cents;
            sub.IsPaidBySelf = ModalSubIsPaidBySelf;
            sub.PaidBy = payer;
            sub.PeriodUnit = periodUnit;
            sub.PeriodInterval = periodInterval;
            sub.NextRenewalDate = nextDate;
            sub.ReminderOffsetsDaysJson = reminderOffsetsJson;
            sub.LeadDays = reminderOffsets.Max();
            sub.ExcludeFromGoogleSync = ModalSubExcludeFromGoogleSync;
            sub.UpdatedAtUtc = _timeProvider.GetUtcNow();
            await db.SaveChangesAsync();
            await LoadSubscriptionsAsync();
            StatusMessage = Strings.Modal_SubUpdated;
        }
        else
        {
            await _subscriptionService.CreateSubscriptionAsync(
                ModalSubService, payer, ModalSubIsPaidBySelf, cents, nextDate, periodUnit, periodInterval,
                ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null,
                reminderOffsetsDaysJson: reminderOffsetsJson);
            if (ModalSubExcludeFromGoogleSync)
            {
                using var db = _vaultSession.CreateDbContext();
                var latest = (await db.Subscriptions.Where(s => s.ServiceName == ModalSubService.Trim()).ToListAsync())
                    .OrderByDescending(s => s.UpdatedAtUtc)
                    .FirstOrDefault();
                if (latest is not null)
                {
                    latest.ExcludeFromGoogleSync = true;
                    await db.SaveChangesAsync();
                }
            }
            await LoadSubscriptionsAsync();
        }
        ModalSubExcludeFromGoogleSync = false;

        await RefreshDashboardIndicatorsAsync();
        CloseModal();
    }

    private async Task SaveNoteGroupModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalNoteGroupName))
        {
            ModalErrorMessage = Strings.Modal_GroupNameRequired;
            return;
        }

        await AddNoteGroupAsync(ModalNoteGroupName);
        CloseModal();
    }

    private async Task SaveNoteModalAsync()
    {
        if (string.IsNullOrWhiteSpace(ModalNoteTitle))
        {
            ModalErrorMessage = Strings.Modal_NoteTitleRequired;
            return;
        }

        await AddNoteAsync(ModalNoteTitle, ModalNoteBody, ModalNoteGroup?.Id);
        if (ModalNoteExcludeFromGoogleSync && SelectedNote is not null)
        {
            using var db = _vaultSession.CreateDbContext();
            var created = await db.Notes.FirstOrDefaultAsync(n => n.Id == SelectedNote.Id);
            if (created is not null)
            {
                created.ExcludeFromGoogleSync = true;
                await db.SaveChangesAsync();
            }
            await LoadNotesAsync();
        }
        ModalNoteExcludeFromGoogleSync = false;
        CloseModal();
    }

    private bool TryParsePtBrDate(string? raw, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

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
