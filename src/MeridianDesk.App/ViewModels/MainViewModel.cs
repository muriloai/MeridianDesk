using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Import;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.App.ViewModels;

public enum AppSection
{
    Today = 0,
    People = 1,
    Schedule = 2,
    Finance = 3,
    Subscriptions = 4,
    Notes = 5,
    Alerts = 6,
    Settings = 7,
    About = 8,
    SyncAudit = 9
}

public partial class MainViewModel : ObservableObject
{
    public event EventHandler? SettingsSaved;

    public void UpdateDockScopePreference(bool allDesktops)
    {
        Settings.ShowDockOnAllVirtualDesktops = allDesktops;
        OnPropertyChanged(nameof(Settings));
    }
    private readonly IVaultSession _vaultSession;
    private readonly TodayQueryService _todayService;
    private readonly AlertEngineService _alertEngine;
    private readonly ContactImportService _importService;
    private readonly FinanceService _financeService;
    private readonly SubscriptionService _subscriptionService;
    private readonly NotesService _notesService;
    private readonly GoogleSyncOrchestrator _googleSync;
    private readonly TimeProvider _timeProvider;
    private readonly IContextService? _contextService;
    private readonly GoogleOAuthProfileService? _oauthProfileService;
    private readonly GoogleAccountRemovalService? _accountRemovalService;
    private readonly ChangeHistoryService? _changeHistoryService;

    public MainViewModel(
        IVaultSession vaultSession,
        TodayQueryService todayService,
        AlertEngineService alertEngine,
        ContactImportService importService,
        FinanceService financeService,
        SubscriptionService subscriptionService,
        NotesService notesService,
        GoogleSyncOrchestrator googleSync,
        TimeProvider timeProvider,
        IContextService? contextService = null,
        GoogleOAuthProfileService? oauthProfileService = null,
        GoogleAccountRemovalService? accountRemovalService = null,
        ChangeHistoryService? changeHistoryService = null)
    {
        _vaultSession = vaultSession;
        _todayService = todayService;
        _alertEngine = alertEngine;
        _importService = importService;
        _financeService = financeService;
        _subscriptionService = subscriptionService;
        _notesService = notesService;
        _googleSync = googleSync;
        _timeProvider = timeProvider;
        _contextService = contextService;
        _oauthProfileService = oauthProfileService;
        _accountRemovalService = accountRemovalService;
        _changeHistoryService = changeHistoryService;

        VaultExists = _vaultSession.Paths.VaultExists();
        IsLocked = _vaultSession.IsUiLocked || !_vaultSession.IsVaultOpened;
        VaultDirectoryDisplay = _vaultSession.Paths.DataDirectory;
        VaultFolderName = ExtractFolderLabel(_vaultSession.Paths.DataDirectory);

        var nowLocal = _timeProvider.GetLocalNow().DateTime;
        var now = DateOnly.FromDateTime(nowLocal);
        SelectedFinanceYear = now.Year;
        SelectedFinanceMonth = now.Month;
        CalendarDisplayYear = now.Year;
        CalendarDisplayMonth = now.Month;
        SelectedCalendarDate = now;
        FocusedDashboardDate = now;
        TodayDateDisplay = FormatDateHeader(nowLocal);
    }

    [ObservableProperty] private bool _vaultExists;
    [ObservableProperty] private bool _isLocked = true;
    [ObservableProperty] private bool _awaitingRecoveryConfirmation;
    [ObservableProperty] private string _pendingRecoveryKey = string.Empty;
    [ObservableProperty] private bool _hasConfirmedRecoverySaved;
    [ObservableProperty] private string _vaultDirectoryDisplay = string.Empty;
    [ObservableProperty] private string _vaultFolderName = "Cofre padrão";
    [ObservableProperty] private bool _isVaultPathRevealed;
    [ObservableProperty] private string? _recoveryKeyBanner;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private AppSection _currentSection = AppSection.Today;

    public bool ShowQuickActionBar => CurrentSection is not (AppSection.Settings or AppSection.About or AppSection.SyncAudit);

    partial void OnCurrentSectionChanged(AppSection value) =>
        OnPropertyChanged(nameof(ShowQuickActionBar));

    // Today
    [ObservableProperty] private bool _showWeekView;
    [ObservableProperty] private bool _showPeriodOverviewTab;
    [ObservableProperty] private string _todayDateDisplay = string.Empty;
    [ObservableProperty] private string _todayAttentionSummary = "Tudo em ordem hoje";
    [ObservableProperty] private DateOnly _focusedDashboardDate;
    [ObservableProperty] private DateOnly _todayMinDate;
    [ObservableProperty] private DateOnly _todayMaxDate;
    [ObservableProperty] private string _focusedDashboardDateLabel = "Hoje";
    [ObservableProperty] private bool _canNavigateDashboardPrev;
    [ObservableProperty] private bool _canNavigateDashboardNext;
    [ObservableProperty] private bool _isDashboardOnToday = true;
    [ObservableProperty] private string _dashboardPeriodTabLabel = "Esta semana";
    public ObservableCollection<TodayBirthdayCard> TodayBirthdays { get; } = [];
    public ObservableCollection<TodayBirthdayCard> TodayPeriodBirthdays { get; } = [];
    public ObservableCollection<TodayAttentionItem> TodayItems { get; } = [];
    public ObservableCollection<TodayAttentionItem> WeekItems { get; } = [];
    public ObservableCollection<TodayAttentionItem> TodayPeriodItems { get; } = [];

    // Contacts & Merge Review
    private List<Person> _allPeopleCache = [];
    [ObservableProperty] private string _peopleSearch = string.Empty;
    [ObservableProperty] private ContactSearchMatchMode _peopleSearchMatchMode = ContactSearchMatchMode.Contains;
    [ObservableProperty] private string _peopleFilterMode = "All";
    [ObservableProperty] private bool _areContactGroupsExpanded = true;
    [ObservableProperty] private bool _isOpeningWhatsApp;
    [ObservableProperty] private Person? _selectedPerson;
    [ObservableProperty] private string _selectedPersonBirthdayText = string.Empty;
    [ObservableProperty] private string _importPreviewSummaryText = string.Empty;
    [ObservableProperty] private ImportCandidateEvaluation? _selectedImportEvaluation;
    [ObservableProperty] private bool _mergeUseImportedName;
    [ObservableProperty] private bool _mergeUseImportedBirthday = true;
    [ObservableProperty] private bool _mergeQueuePushToGoogle;
    [ObservableProperty] private bool _isManagingGoogleContacts;
    [ObservableProperty] private string _googleContactsFilterMode = "All";
    [ObservableProperty] private bool _isGoogleContactsSyncAvailable;
    [ObservableProperty] private string _googleContactsAccountEmail = string.Empty;
    [ObservableProperty] private string _googleContactsButtonTooltip = "Conecte uma conta Google em Configurações e habilite Contatos.";
    [ObservableProperty] private int _googleContactsTotalCount;
    [ObservableProperty] private int _googleContactsSyncedCount;
    [ObservableProperty] private int _googleContactsUnsyncedCount;
    [ObservableProperty] private int _googleContactsConflictCount;
    public IReadOnlyList<ContactSearchModeOption> ContactSearchModes { get; } =
    [
        new(ContactSearchMatchMode.Contains, "Qualquer parte"),
        new(ContactSearchMatchMode.StartsWith, "Começa com"),
        new(ContactSearchMatchMode.EndsWith, "Termina com")
    ];
    public ObservableCollection<Person> PeopleList { get; } = [];
    public ObservableCollection<ImportCandidateEvaluation> PendingImportEvaluations { get; } = [];
    public ObservableCollection<GoogleContactSyncItem> GoogleContactSyncItems { get; } = [];
    public ObservableCollection<GoogleContactSyncItem> FilteredGoogleContactSyncItems { get; } = [];

    // Sync & Audit (3-way Base vs Local vs Google Cloud)
    [ObservableProperty] private int _syncAuditReadyCount;
    [ObservableProperty] private int _syncAuditConflictCount;
    [ObservableProperty] private int _syncAuditSyncedCount;
    [ObservableProperty] private string _syncAuditBadge = string.Empty;
    [ObservableProperty] private bool _hasSyncConflicts;
    [ObservableProperty] private bool _hasGoogleAccountsConnected;
    [ObservableProperty] private string? _syncBlockReason;
    [ObservableProperty] private string _syncLastGlobalSummary = "Nenhuma conta Google conectada (modo 100% offline).";
    [ObservableProperty] private string _syncAuditStateFilter = "Actionable";
    [ObservableProperty] private string _syncAuditDomainFilter = "Contact";
    [ObservableProperty] private string _syncAuditContactsBadgeCount = string.Empty;
    [ObservableProperty] private string _syncAuditEventsBadgeCount = string.Empty;
    [ObservableProperty] private string _syncAuditTasksBadgeCount = string.Empty;
    [ObservableProperty] private int _activeDomainActionableCount;
    [ObservableProperty] private int _activeDomainReadyCount;
    [ObservableProperty] private int _activeDomainConflictCount;
    [ObservableProperty] private int _activeDomainSyncedCount;
    [ObservableProperty] private int _activeDomainAllCount;
    [ObservableProperty] private bool _activeDomainHasConflicts;
    [ObservableProperty] private string _activeDomainSyncButtonLabel = "Sincronizar Contatos";
    [ObservableProperty] private SyncAuditEntry? _selectedSyncAuditEntry;
    public ObservableCollection<SyncModulePublicSummary> SyncModuleSummaries { get; } = [];
    public ObservableCollection<SyncAuditEntry> SyncAuditEntries { get; } = [];
    public ObservableCollection<SyncAuditEntry> FilteredSyncAuditEntries { get; } = [];

    // Schedule & Tasks (Google Calendar style + Tasks Tab)
    [ObservableProperty] private bool _showTasksTabInSchedule;
    [ObservableProperty] private string _tasksFilterMode = "Pending";
    [ObservableProperty] private string _selectedTaskListFilter = "Todas";
    [ObservableProperty] private int _calendarDisplayYear;
    [ObservableProperty] private int _calendarDisplayMonth;
    [ObservableProperty] private string _calendarMonthTitle = string.Empty;
    [ObservableProperty] private DateOnly _selectedCalendarDate;
    [ObservableProperty] private string _selectedCalendarDateLabel = string.Empty;
    [ObservableProperty] private TodoTask? _selectedTask;
    [ObservableProperty] private string _selectedTaskDueDateText = string.Empty;
    [ObservableProperty] private ScheduleEvent? _selectedEvent;
    public ObservableCollection<ScheduleEvent> EventsList { get; } = [];
    public ObservableCollection<ScheduleEvent> SelectedDayEvents { get; } = [];
    public ObservableCollection<CalendarDayCell> CalendarDays { get; } = [];
    public ObservableCollection<TodoTask> TasksList { get; } = [];
    public ObservableCollection<TodoTask> FilteredTasksList { get; } = [];
    public ObservableCollection<string> TaskListNames { get; } = ["Minhas tarefas", "Trabalho", "Pessoal", "Projetos"];
    public ObservableCollection<string> TaskListFilterOptions { get; } = ["Todas", "Minhas tarefas"];

    // Finance
    [ObservableProperty] private int _selectedFinanceYear;
    [ObservableProperty] private int _selectedFinanceMonth;
    [ObservableProperty] private bool _includeExpectedIncomes = true;
    [ObservableProperty] private string _expectedIncomesToggleLabel = "Promessas: Incluídas";
    [ObservableProperty] private string _financeSearch = string.Empty;
    [ObservableProperty] private string _availableBalanceDisplay = "R$ 0,00";
    [ObservableProperty] private string _overdueDisplay = "R$ 0,00";
    [ObservableProperty] private string _expectedIncomeDisplay = "R$ 0,00";
    [ObservableProperty] private string _obligationsDisplay = "R$ 0,00";
    [ObservableProperty] private string _projectedEndDisplay = "R$ 0,00";
    [ObservableProperty] private string _financeLowestBalanceDisplay = "R$ 0,00";
    [ObservableProperty] private string _financeCoverageSummary = string.Empty;
    [ObservableProperty] private bool _hasFinanceActivityInMonth;
    [ObservableProperty] private bool _hasInsufficiencyWarning;
    [ObservableProperty] private string _insufficiencyWarning = "Sem insuficiência prevista no período.";
    [ObservableProperty] private string _purchasePreviewText = string.Empty;
    [ObservableProperty] private string _cyclePreviewText = string.Empty;
    public ObservableCollection<AccountGroupSummary> FinanceGroups { get; } = [];
    public ObservableCollection<PaymentAccount> PaymentAccounts { get; } = [];
    public ObservableCollection<FinanceCashFlowDayBar> FinanceDailyBars { get; } = [];

    // Subscriptions & Notes
    [ObservableProperty] private string _subscriptionsSelfTotalDisplay = "R$ 0,00";
    [ObservableProperty] private int _subscriptionsSelfCount;
    [ObservableProperty] private int _subscriptionsThirdPartyCount;
    [ObservableProperty] private SubscriptionItem? _selectedSubscription;
    public ObservableCollection<SubscriptionItem> SubscriptionsList { get; } = [];
    public ObservableCollection<NoteGroup> NoteGroups { get; } = [];
    public ObservableCollection<NoteItem> NotesList { get; } = [];
    [ObservableProperty] private NoteItem? _selectedNote;
    [ObservableProperty] private NoteGroup? _selectedNoteEditorGroup;
    [ObservableProperty] private string _selectedNoteCurrentGroupName = "Sem grupo";
    [ObservableProperty] private bool _isNoteGroupManagerExpanded;
    [ObservableProperty] private string _notesSearch = string.Empty;
    [ObservableProperty] private Guid? _selectedNoteGroupFilterId;
    [ObservableProperty] private NoteGroup? _selectedNoteFilterGroup;

    // Alerts & Settings
    private string? _pendingGoogleOAuthClientId;
    private string? _pendingGoogleOAuthClientSecret;
    public event EventHandler? GoogleOAuthDraftCleared;

    [ObservableProperty] private int _activeAlertsCount;
    [ObservableProperty] private string _activeAlertsBadge = string.Empty;
    [ObservableProperty] private bool _showAlertHistory;
    [ObservableProperty] private bool _isCreatingBackup;
    [ObservableProperty] private bool _isSyncingGoogle;
    [ObservableProperty] private int _selectedTodayHorizonDays = 7;
    [ObservableProperty] private bool _hasSavedGoogleOAuthCredentials;
    [ObservableProperty] private bool _hasPendingGoogleOAuthDraft;
    [ObservableProperty] private bool _isGoogleOAuthDraftFromJson;
    [ObservableProperty] private string _googleOAuthDraftSummaryText = string.Empty;
    [ObservableProperty] private bool _isGoogleOAuthConfigured;
    [ObservableProperty] private bool _isGoogleOAuthPanelExpanded;
    [ObservableProperty] private string _googleOAuthStatusText = "Credencial OAuth pendente";
    [ObservableProperty] private bool _connectGoogleScopeContacts = true;
    [ObservableProperty] private bool _connectGoogleScopeCalendar = true;
    [ObservableProperty] private bool _connectGoogleScopeTasks = true;
    [ObservableProperty] private bool _connectGoogleEnableMeridianDataBackup = true;
    public ObservableCollection<AlertItem> ActiveAlerts { get; } = [];
    public ObservableCollection<AlertHistoryEntry> AlertHistory { get; } = [];
    public ObservableCollection<AlertHistoryDisplayItem> AlertHistoryDisplay { get; } = [];
    public ObservableCollection<ConnectedAccount> ConnectedAccounts { get; } = [];
    public ObservableCollection<OwnerChoice> ContextChoices { get; } = [];
    public ObservableCollection<OwnerChoice> AvailableOwnerChoices { get; } = [];
    public ObservableCollection<OwnerFilterChoice> OwnerFilterChoices { get; } = [];
    [ObservableProperty] private OwnerChoice? _selectedContextChoice;
    [ObservableProperty] private OwnerChoice? _selectedDefaultOwnerChoice;
    [ObservableProperty] private OwnerChoice? _selectedCreationOwnerChoice;
    [ObservableProperty] private bool _hasNoAvailableOwnerContext;
    [ObservableProperty] private string _ownerContextLabel = "Local";
    [ObservableProperty] private bool _showModalOwnerSelector;
    [ObservableProperty] private bool _showModalOwnerBadge;
    [ObservableProperty] private string _modalOwnerLabel = string.Empty;
    public bool IsAllOwnerContext => _contextService?.CurrentContext.Kind == OwnerContextKind.All;
    public bool ShowOwnerFilters => IsAllOwnerContext && OwnerFilterChoices.Count > 1;
    public bool CanCreateRecords => !HasNoAvailableOwnerContext && !IsLocked;
    private bool _isRefreshingOwnerChoices;
    private bool _persistedAllowLocalContext = true;

    partial void OnSelectedContextChoiceChanged(OwnerChoice? value)
    {
        if (!_isRefreshingOwnerChoices && value is not null) _ = SetOwnerContextAsync(value);
    }

    partial void OnHasNoAvailableOwnerContextChanged(bool value) => OnPropertyChanged(nameof(CanCreateRecords));

    public async Task RefreshOwnerContextsAsync(CancellationToken cancellationToken = default)
    {
        if (_contextService is null)
        {
            _isRefreshingOwnerChoices = true;
            ContextChoices.Clear();
            ContextChoices.Add(new OwnerChoice(OwnerContext.Local, "Local"));
            AvailableOwnerChoices.Clear();
            AvailableOwnerChoices.Add(new OwnerChoice(OwnerContext.Local, "Local"));
            SelectedContextChoice = AvailableOwnerChoices[0];
            HasNoAvailableOwnerContext = false;
            OwnerContextLabel = "Local";
            _isRefreshingOwnerChoices = false;
            return;
        }

        await _contextService.InitializeAsync(cancellationToken);
        var available = await _contextService.GetAvailableContextsAsync(cancellationToken);
        using var db = _vaultSession.CreateDbContext();
        var contextSettings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (contextSettings is not null)
        {
            Settings.AllowLocalContext = contextSettings.AllowLocalContext;
            Settings.DefaultOwnerAccountId = contextSettings.DefaultOwnerAccountId;
            _persistedAllowLocalContext = contextSettings.AllowLocalContext;
        }
        var accounts = await db.ConnectedAccounts.AsNoTracking().OrderBy(a => a.Email).ToListAsync(cancellationToken);
        ConnectedAccounts.Clear();
        foreach (var account in accounts)
        {
            account.EncryptedAccessToken = null;
            account.EncryptedRefreshToken = null;
            ConnectedAccounts.Add(account);
        }
        _isRefreshingOwnerChoices = true;
        ContextChoices.Clear();
        if (available.Any(c => c.Kind == OwnerContextKind.Local))
            ContextChoices.Add(new OwnerChoice(OwnerContext.Local, "Local"));
        foreach (var account in accounts)
            ContextChoices.Add(new OwnerChoice(OwnerContext.ForAccount(account.Id), GetAccountOwnerLabel(account)));
        if (available.Any(c => c.Kind == OwnerContextKind.All))
            ContextChoices.Add(new OwnerChoice(available.First(c => c.Kind == OwnerContextKind.All), "Todos"));

        HasNoAvailableOwnerContext = _contextService.CurrentContext.Kind == OwnerContextKind.Unavailable;
        var current = _contextService.CurrentContext;
        SelectedContextChoice = ContextChoices.FirstOrDefault(c => c.Context.Kind == current.Kind && c.Context.AccountId == current.AccountId)
            ?? (current.Kind == OwnerContextKind.All ? ContextChoices.LastOrDefault(c => c.IsAll) : null);
        OwnerContextLabel = SelectedContextChoice?.Label ?? "Nenhuma conta disponível";

        AvailableOwnerChoices.Clear();
        if (Settings.AllowLocalContext) AvailableOwnerChoices.Add(new OwnerChoice(OwnerContext.Local, "Local"));
        foreach (var account in accounts)
            AvailableOwnerChoices.Add(new OwnerChoice(OwnerContext.ForAccount(account.Id), GetAccountOwnerLabel(account)));
        SelectedDefaultOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.AccountId == Settings.DefaultOwnerAccountId && !c.IsAll);
        SelectedCreationOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.AccountId == Settings.DefaultOwnerAccountId && !c.IsAll);
        if (SelectedCreationOwnerChoice is null && Settings.AllowLocalContext)
            SelectedCreationOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.Context.Kind == OwnerContextKind.Local);

        RebuildOwnerFilterChoices(accounts, available);
        OnPropertyChanged(nameof(IsAllOwnerContext));
        OnPropertyChanged(nameof(ShowOwnerFilters));
        OnPropertyChanged(nameof(CanCreateRecords));
        _isRefreshingOwnerChoices = false;
    }

    private static string GetAccountOwnerLabel(ConnectedAccount account) =>
        string.IsNullOrWhiteSpace(account.UserLabel) ? account.Email : account.UserLabel.Trim();

    public string OwnerLabelFor(Guid? ownerId) => ownerId is null
        ? "Local"
        : ConnectedAccounts.FirstOrDefault(account => account.Id == ownerId) is { } account
            ? GetAccountOwnerLabel(account)
            : ownerId.Value.ToString("D");

    private void RebuildOwnerFilterChoices(IReadOnlyList<ConnectedAccount> accounts, IReadOnlyList<OwnerContext> available)
    {
        foreach (var choice in OwnerFilterChoices) choice.PropertyChanged -= OnOwnerFilterChanged;
        OwnerFilterChoices.Clear();
        if (available.Any(c => c.Kind == OwnerContextKind.Local))
        {
            var local = new OwnerFilterChoice(null, "Local");
            local.PropertyChanged += OnOwnerFilterChanged;
            OwnerFilterChoices.Add(local);
        }
        foreach (var account in accounts)
        {
            var choice = new OwnerFilterChoice(account.Id, GetAccountOwnerLabel(account));
            choice.PropertyChanged += OnOwnerFilterChanged;
            OwnerFilterChoices.Add(choice);
        }
    }

    private void OnOwnerFilterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OwnerFilterChoice.IsSelected)) _ = RefreshCurrentSectionAsync();
    }

    public async Task SetOwnerContextAsync(OwnerChoice choice)
    {
        if (_contextService is null || IsLocked) return;
        try
        {
            await _contextService.SetCurrentAsync(choice.Context);
            HasNoAvailableOwnerContext = false;
            OwnerContextLabel = choice.Label;
            ResetOwnerFilters();
            await RefreshCurrentSectionAsync();
            OnPropertyChanged(nameof(IsAllOwnerContext));
            OnPropertyChanged(nameof(ShowOwnerFilters));
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    private void ResetOwnerFilters()
    {
        foreach (var filter in OwnerFilterChoices) filter.IsSelected = false;
    }

    private OwnerContext ActiveOwnerContext => _contextService?.CurrentContext ?? OwnerContext.Local;

    private IEnumerable<T> ApplyTemporaryOwnerFilter<T>(IEnumerable<T> records) where T : IOwnedRecord
    {
        return ApplyTemporaryOwnerFilter(records, item => item.OwnerAccountId);
    }

    private IEnumerable<T> ApplyTemporaryOwnerFilter<T>(IEnumerable<T> records, Func<T, Guid?> getOwner)
    {
        var selected = OwnerFilterChoices.Where(x => x.IsSelected).Select(x => x.AccountId).ToHashSet();
        if (ActiveOwnerContext.Kind != OwnerContextKind.All || selected.Count == 0) return records;
        return records.Where(record => selected.Contains(getOwner(record)));
    }

    private IQueryable<T> InActiveContext<T>(IQueryable<T> query) where T : IOwnedRecord => query.InContext(ActiveOwnerContext);

    private void ResetCreationOwnerToDefault()
    {
        SelectedCreationOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.AccountId == Settings.DefaultOwnerAccountId && !c.IsAll)
            ?? AvailableOwnerChoices.FirstOrDefault(c => c.Context.Kind == OwnerContextKind.Local);
    }

    private async Task<Guid?> ResolveNewRecordOwnerAsync(CancellationToken cancellationToken = default) =>
        _contextService is null ? null : await _contextService.GetCreationOwnerAsync(SelectedCreationOwnerChoice?.Selection, cancellationToken);
    public ObservableCollection<Person> MutedPeople { get; } = [];
    [ObservableProperty] private VaultSettings _settings = new();

    public string ThirdPartyNoticesText =>
        "Meridian Desk (Licença MIT)\n\n" +
        "Componentes de terceiros:\n" +
        "• .NET 10 Runtime / WPF / EF Core 10 / Microsoft.Data.Sqlite.Core (MIT)\n" +
        "• CommunityToolkit.Mvvm (MIT)\n" +
        "• SQLCipher Community Edition v4.6.1 (BSD-3-Clause)\n" +
        "• LibTomCrypt v1.18.2 e LibTomMath v1.3.0 (Unlicense)\n" +
        "• SQLitePCLRaw (Apache-2.0)\n" +
        "• Konscious.Security.Cryptography.Argon2 (MIT)";

    public async Task<Result> CreateVaultAsync(string password, string confirmPassword, Argon2Parameters? kdf = null)
    {
        if (password != confirmPassword)
        {
            StatusMessage = "As senhas informadas não coincidem.";
            return Result.Fail(StatusMessage);
        }

        var res = await _vaultSession.CreateVaultAsync(password, kdf);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return Result.Fail(res.ErrorMessage ?? "Erro ao criar cofre.");
        }

        VaultExists = true;
        await RefreshOwnerContextsAsync();
        PendingRecoveryKey = res.Value ?? string.Empty;
        HasConfirmedRecoverySaved = false;
        AwaitingRecoveryConfirmation = true;
        IsLocked = true;
        StatusMessage = "Cofre criado. Guarde sua chave de recuperação antes de continuar.";
        return Result.Ok();
    }

    [RelayCommand]
    public async Task ConfirmRecoveryKeySavedAsync()
    {
        if (!HasConfirmedRecoverySaved)
        {
            StatusMessage = "Marque a confirmação de que salvou a chave em local seguro.";
            return;
        }

        PendingRecoveryKey = string.Empty;
        AwaitingRecoveryConfirmation = false;
        IsLocked = false;
        RecoveryKeyBanner = null;
        await RefreshOwnerContextsAsync();
        StatusMessage = "Bem-vindo!";
        await RefreshCurrentSectionAsync();
    }

    public async Task<Result> UnlockVaultAsync(string password)
    {
        var res = await _vaultSession.UnlockWithPasswordAsync(password);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return res;
        }

        IsLocked = false;
        StatusMessage = "Bem-vindo de volta!";
        await RefreshOwnerContextsAsync();
        await RefreshCurrentSectionAsync();
        return Result.Ok();
    }

    public async Task<Result> RecoverVaultAsync(string recoveryKey, string newPassword)
    {
        var res = await _vaultSession.UnlockWithRecoveryKeyAsync(recoveryKey, newPassword);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return res;
        }

        IsLocked = false;
        StatusMessage = "Senha redefinida com a chave de recuperação.";
        await RefreshOwnerContextsAsync();
        await RefreshCurrentSectionAsync();
        return Result.Ok();
    }

    [RelayCommand]
    public void RequestLock()
    {
        if (!IsLocked && HasPendingGoogleOAuthDraft)
        {
            OpenConfirmActionModal(
                "Descartar credencial não conectada?",
                "Você preencheu ou importou uma credencial OAuth que ainda não foi conectada.",
                [
                    "A credencial só é salva automaticamente após concluir 'Conectar Google' com sucesso.",
                    "Ao bloquear o cofre agora, os dados preenchidos e não conectados serão descartados."
                ],
                "Descartar e bloquear",
                isDanger: true,
                () =>
                {
                    DiscardPendingGoogleOAuthDraft();
                    Lock();
                    return Task.CompletedTask;
                });
            return;
        }

        Lock();
    }

    [RelayCommand]
    public void Lock()
    {
        DiscardPendingGoogleOAuthDraft();
        _vaultSession.LockUi();
        IsLocked = true;
        CloseModal();
        TodayBirthdays.Clear();
        TodayPeriodBirthdays.Clear();
        TodayItems.Clear();
        WeekItems.Clear();
        TodayPeriodItems.Clear();
        _allPeopleCache.Clear();
        PeopleList.Clear();
        FinanceGroups.Clear();
        FinanceDailyBars.Clear();
        NotesList.Clear();
        ActiveAlerts.Clear();
        SyncModuleSummaries.Clear();
        SyncAuditEntries.Clear();
        FilteredSyncAuditEntries.Clear();
        ActiveAlertsCount = 0;
        ActiveAlertsBadge = string.Empty;
        HasNoAvailableOwnerContext = false;
        SyncAuditReadyCount = 0;
        SyncAuditConflictCount = 0;
        SyncAuditSyncedCount = 0;
        SyncAuditBadge = string.Empty;
        HasSyncConflicts = false;
        SelectedPerson = null;
        SelectedSyncAuditEntry = null;
        SelectedNote = null;
        SelectedTask = null;
        SelectedEvent = null;
        SelectedSubscription = null;
        IsVaultPathRevealed = false;
        StatusMessage = "Interface bloqueada.";
    }

    partial void OnIncludeExpectedIncomesChanged(bool value)
    {
        ExpectedIncomesToggleLabel = value ? "Promessas: Incluídas" : "Promessas: Ocultas";
    }

    partial void OnPeopleSearchChanged(string value)
    {
        if (!IsLocked && _vaultSession.IsVaultOpened)
        {
            ApplyPeopleFilterFromCache();
        }
    }

    partial void OnPeopleSearchMatchModeChanged(ContactSearchMatchMode value)
    {
        if (!IsLocked && _vaultSession.IsVaultOpened)
        {
            ApplyPeopleFilterFromCache();
        }
    }

    partial void OnNotesSearchChanged(string value)
    {
        if (!IsLocked && _vaultSession.IsVaultOpened)
        {
            _ = LoadNotesAsync();
        }
    }

    partial void OnFinanceSearchChanged(string value)
    {
        if (!IsLocked && _vaultSession.IsVaultOpened)
        {
            _ = LoadFinanceAsync();
        }
    }

    partial void OnVaultDirectoryDisplayChanged(string value)
    {
        VaultFolderName = ExtractFolderLabel(value);
    }

    partial void OnSelectedTaskChanged(TodoTask? value)
    {
        SelectedTaskDueDateText = value?.DueDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty;
    }

    partial void OnSelectedPersonChanged(Person? value)
    {
        SelectedPersonBirthdayText = value is { BirthdayDay: not null, BirthdayMonth: not null }
            ? value.BirthdayYear.HasValue
                ? $"{value.BirthdayDay.Value:D2}/{value.BirthdayMonth.Value:D2}/{value.BirthdayYear.Value:D4}"
                : $"{value.BirthdayDay.Value:D2}/{value.BirthdayMonth.Value:D2}"
            : string.Empty;
    }

    partial void OnSelectedNoteChanged(NoteItem? value)
    {
        if (value is null)
        {
            SelectedNoteEditorGroup = null;
            SelectedNoteCurrentGroupName = "Sem grupo";
            IsNoteGroupManagerExpanded = false;
            return;
        }

        var matched = value.GroupId.HasValue
            ? NoteGroups.FirstOrDefault(g => g.Id == value.GroupId.Value)
            : null;
        SelectedNoteEditorGroup = matched;
        SelectedNoteCurrentGroupName = matched?.Name ?? "Sem grupo";
        IsNoteGroupManagerExpanded = false;
    }

    [RelayCommand]
    public void CloseSelectedPerson() => SelectedPerson = null;

    [RelayCommand]
    public void CloseSelectedNote() => SelectedNote = null;

    private static string ExtractFolderLabel(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return "Cofre padrão";
        var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? trimmed : leaf;
    }

    private static string FormatDateHeader(DateTime dt)
    {
        var dayName = DomainPrimitives.PtBrCulture.DateTimeFormat.GetDayName(dt.DayOfWeek);
        var monthName = DomainPrimitives.PtBrCulture.DateTimeFormat.GetMonthName(dt.Month);
        if (!string.IsNullOrEmpty(dayName))
        {
            dayName = char.ToUpper(dayName[0], DomainPrimitives.PtBrCulture) + dayName[1..];
        }
        return $"{dayName}, {dt.Day} de {monthName} de {dt.Year}";
    }

    [RelayCommand]
    public void ToggleVaultPathVisibility() => IsVaultPathRevealed = !IsVaultPathRevealed;

    [RelayCommand]
    public void ShowActiveAlertsTab() => ShowAlertHistory = false;

    [RelayCommand]
    public void ShowHistoryAlertsTab() => ShowAlertHistory = true;

    [RelayCommand]
    public void ShowDashboardDayTab() => ShowPeriodOverviewTab = false;

    [RelayCommand]
    public void ShowDashboardPeriodTab() => ShowPeriodOverviewTab = true;

    [RelayCommand]
    public async Task PreviousDashboardDayAsync()
    {
        if (!CanNavigateDashboardPrev) return;
        FocusedDashboardDate = FocusedDashboardDate.AddDays(-1);
        await LoadTodayAsync();
    }

    [RelayCommand]
    public async Task NextDashboardDayAsync()
    {
        if (!CanNavigateDashboardNext) return;
        FocusedDashboardDate = FocusedDashboardDate.AddDays(1);
        await LoadTodayAsync();
    }

    [RelayCommand]
    public async Task ResetDashboardDayToTodayAsync()
    {
        FocusedDashboardDate = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        ShowPeriodOverviewTab = false;
        await LoadTodayAsync();
    }

    [RelayCommand]
    public async Task SetPeopleFilterAsync(string mode)
    {
        PeopleFilterMode = mode;
        SelectedPerson = null;
        if (_allPeopleCache.Count > 0)
        {
            ApplyPeopleFilterFromCache();
        }
        else
        {
            await LoadPeopleAsync();
        }
    }

    [RelayCommand]
    public void ClearPeopleSearch() => PeopleSearch = string.Empty;

    [RelayCommand]
    public void SetPeopleSearchMatchMode(string mode)
    {
        if (Enum.TryParse<ContactSearchMatchMode>(mode, ignoreCase: true, out var parsed))
        {
            PeopleSearchMatchMode = parsed;
        }
    }

    [RelayCommand]
    public void ExpandAllContactGroups() => AreContactGroupsExpanded = true;

    [RelayCommand]
    public void CollapseAllContactGroups() => AreContactGroupsExpanded = false;

    [RelayCommand]
    public async Task SetNotesGroupFilterAsync(object? groupIdObj)
    {
        SelectedNoteGroupFilterId = groupIdObj is Guid id ? id : null;
        SelectedNote = null;
        await LoadNotesAsync();
    }

    [RelayCommand]
    public void ShowScheduleCalendarTab() => ShowTasksTabInSchedule = false;

    [RelayCommand]
    public void ShowScheduleTasksTab() => ShowTasksTabInSchedule = true;

    [RelayCommand]
    public void SetTasksFilter(string mode)
    {
        TasksFilterMode = mode;
        SelectedTask = null;
        RebuildFilteredTasks();
    }

    [RelayCommand]
    public void SetTaskListFilter(string listName)
    {
        SelectedTaskListFilter = string.IsNullOrWhiteSpace(listName) ? "Todas" : listName;
        SelectedTask = null;
        RebuildFilteredTasks();
    }

    partial void OnSelectedTaskListFilterChanged(string value)
    {
        SelectedTask = null;
        RebuildFilteredTasks();
    }

    [RelayCommand]
    public void PreviousCalendarMonth()
    {
        var d = new DateOnly(CalendarDisplayYear, CalendarDisplayMonth, 1).AddMonths(-1);
        CalendarDisplayYear = d.Year;
        CalendarDisplayMonth = d.Month;
        RebuildCalendarGrid();
    }

    [RelayCommand]
    public void NextCalendarMonth()
    {
        var d = new DateOnly(CalendarDisplayYear, CalendarDisplayMonth, 1).AddMonths(1);
        CalendarDisplayYear = d.Year;
        CalendarDisplayMonth = d.Month;
        RebuildCalendarGrid();
    }

    [RelayCommand]
    public void GoToCalendarToday()
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        CalendarDisplayYear = today.Year;
        CalendarDisplayMonth = today.Month;
        SelectedCalendarDate = today;
        RebuildCalendarGrid();
    }

    [RelayCommand]
    public void SelectCalendarDay(DateOnly day)
    {
        SelectedCalendarDate = day;
        if (day.Year != CalendarDisplayYear || day.Month != CalendarDisplayMonth)
        {
            CalendarDisplayYear = day.Year;
            CalendarDisplayMonth = day.Month;
        }
        RebuildCalendarGrid();
    }

    [RelayCommand]
    public async Task SetTodayHorizonDaysAsync(string daysText)
    {
        if (!int.TryParse(daysText, out var days)) return;
        days = days switch { 15 => 15, 30 => 30, _ => 7 };
        SelectedTodayHorizonDays = days;
        Settings.TodayHorizonDays = days;
        await SaveSettingsAsync(Settings);
    }

    [RelayCommand]
    public async Task NavigateAsync(AppSection section)
    {
        if (HasNoAvailableOwnerContext && section is not (AppSection.Settings or AppSection.About))
        {
            section = AppSection.Settings;
            StatusMessage = "Ative Local ou conecte uma conta Google nas Configurações para usar o Meridian Desk.";
        }
        if (CurrentSection == AppSection.Settings && section != AppSection.Settings && HasPendingGoogleOAuthDraft)
        {
            OpenConfirmActionModal(
                "Descartar credencial não conectada?",
                "Existem dados de credencial OAuth preenchidos que ainda não foram conectados a uma conta Google.",
                [
                    "A credencial só é salva automaticamente após concluir 'Conectar Google' com sucesso.",
                    "Se sair das Configurações agora, os dados preenchidos e não conectados serão descartados."
                ],
                "Descartar e sair",
                isDanger: true,
                async () =>
                {
                    DiscardPendingGoogleOAuthDraft();
                    await NavigateCoreAsync(section);
                });
            return;
        }

        await NavigateCoreAsync(section);
    }

    private async Task NavigateCoreAsync(AppSection section)
    {
        ResetOwnerFilters();
        SelectedPerson = null;
        SelectedNote = null;
        SelectedTask = null;
        SelectedEvent = null;
        SelectedSubscription = null;
        IsManagingGoogleContacts = false;
        CurrentSection = section;
        await RefreshCurrentSectionAsync();
    }

    [RelayCommand]
    public async Task RefreshCurrentSectionAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened) return;

        if (_contextService is not null)
        {
            await _contextService.InitializeAsync();
            if (_contextService.CurrentContext.Kind == OwnerContextKind.Unavailable)
            {
                HasNoAvailableOwnerContext = true;
                if (CurrentSection is not (AppSection.Settings or AppSection.About)) CurrentSection = AppSection.Settings;
            }
            else HasNoAvailableOwnerContext = false;
        }

        switch (CurrentSection)
        {
            case AppSection.Today:
                await LoadTodayAsync();
                break;
            case AppSection.People:
                await LoadPeopleAsync();
                break;
            case AppSection.Schedule:
                await LoadScheduleAsync();
                break;
            case AppSection.Finance:
                await LoadFinanceAsync();
                break;
            case AppSection.Subscriptions:
                await LoadSubscriptionsAsync();
                break;
            case AppSection.Notes:
                await LoadNotesAsync();
                break;
            case AppSection.Alerts:
                await LoadAlertsAsync();
                break;
            case AppSection.Settings:
                await LoadSettingsAsync();
                break;
            case AppSection.SyncAudit:
                await LoadSyncAuditAsync();
                break;
        }

        if (CurrentSection != AppSection.SyncAudit)
        {
            await RefreshSyncAuditIndicatorsAsync();
        }
    }

    [RelayCommand]
    public async Task OpenAlertAsync(AlertItem? alert)
    {
        if (alert is null) return;
        await OpenAlertOriginAsync(alert);
    }

    public async Task OpenAlertOriginAsync(AlertItem alert)
    {
        if (IsLocked) return;

        switch (alert.SourceKind)
        {
            case AlertSourceKind.Birthday:
                await NavigateAsync(AppSection.People);
                SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == alert.SourceEntityId);
                break;
            case AlertSourceKind.Event:
                ShowTasksTabInSchedule = false;
                await NavigateAsync(AppSection.Schedule);
                SelectedTask = null;
                SelectedEvent = EventsList.FirstOrDefault(e => e.Id == alert.SourceEntityId);
                if (SelectedEvent is not null)
                {
                    var evDate = SelectedEvent.IsAllDay && SelectedEvent.AllDayStartDate.HasValue
                        ? SelectedEvent.AllDayStartDate.Value
                        : DateOnly.FromDateTime(SelectedEvent.StartAtUtc.ToLocalTime().DateTime);
                    SelectCalendarDay(evDate);
                }
                break;
            case AlertSourceKind.Task:
                ShowTasksTabInSchedule = true;
                await NavigateAsync(AppSection.Schedule);
                SelectedEvent = null;
                SelectedTask = TasksList.FirstOrDefault(t => t.Id == alert.SourceEntityId);
                if (SelectedTask is not null && SelectedTask.IsCompleted && TasksFilterMode == "Pending")
                {
                    SetTasksFilter("All");
                }
                break;
            case AlertSourceKind.FinanceObligation:
                if (alert.OccurrenceDate != default)
                {
                    SelectedFinanceYear = alert.OccurrenceDate.Year;
                    SelectedFinanceMonth = alert.OccurrenceDate.Month;
                }
                await NavigateAsync(AppSection.Finance);
                break;
            case AlertSourceKind.Subscription:
                await NavigateAsync(AppSection.Subscriptions);
                SelectedSubscription = SubscriptionsList.FirstOrDefault(s => s.Id == alert.SourceEntityId);
                break;
        }
    }

    public async Task LoadTodayAsync()
    {
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;

        var requestedDate = FocusedDashboardDate == default
            ? DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime)
            : FocusedDashboardDate;
        var snap = await _todayService.BuildSnapshotAsync(requestedDate);

        TodayMinDate = snap.Today.AddDays(-1);
        TodayMaxDate = snap.HorizonEnd;
        FocusedDashboardDate = snap.FocusedDate;
        IsDashboardOnToday = snap.FocusedDate == snap.Today;
        CanNavigateDashboardPrev = snap.FocusedDate > TodayMinDate;
        CanNavigateDashboardNext = snap.FocusedDate < TodayMaxDate;
        FocusedDashboardDateLabel = FormatFocusedDayPill(snap.FocusedDate, snap.Today);
        DashboardPeriodTabLabel = snap.HorizonDays switch
        {
            15 => "15 dias",
            30 => "1 mês",
            _ => "Esta semana"
        };

        var focusedItems = ApplyTemporaryOwnerFilter(snap.FocusedDayItems, i => i.OwnerAccountId).ToList();
        TodayItems.Clear();
        foreach (var i in focusedItems) TodayItems.Add(i);

        TodayBirthdays.Clear();
        foreach (var b in ApplyTemporaryOwnerFilter(snap.FocusedDayBirthdays, b => b.OwnerAccountId)) TodayBirthdays.Add(b);

        WeekItems.Clear();
        foreach (var i in ApplyTemporaryOwnerFilter(snap.WeekItems, i => i.OwnerAccountId)) WeekItems.Add(i);

        TodayPeriodItems.Clear();
        foreach (var i in ApplyTemporaryOwnerFilter(snap.PeriodItems, i => i.OwnerAccountId)) TodayPeriodItems.Add(i);

        TodayPeriodBirthdays.Clear();
        foreach (var b in ApplyTemporaryOwnerFilter(snap.Birthdays, b => b.OwnerAccountId)) TodayPeriodBirthdays.Add(b);

        TodayAttentionSummary = BuildAttentionSummary(focusedItems);
    }

    private static string FormatFocusedDayPill(DateOnly focused, DateOnly today)
    {
        var dayName = DomainPrimitives.PtBrCulture.DateTimeFormat.GetAbbreviatedDayName(focused.DayOfWeek);
        if (!string.IsNullOrEmpty(dayName))
        {
            dayName = char.ToUpper(dayName[0], DomainPrimitives.PtBrCulture) + dayName[1..].TrimEnd('.');
        }

        if (focused == today) return $"Hoje · {dayName}, {focused:dd/MM}";
        if (focused == today.AddDays(-1)) return $"Ontem · {dayName}, {focused:dd/MM}";
        if (focused == today.AddDays(1)) return $"Amanhã · {dayName}, {focused:dd/MM}";
        return $"{dayName}, {focused:dd/MM}";
    }

    private static string BuildAttentionSummary(IReadOnlyList<TodayAttentionItem> items)
    {
        if (items.Count == 0) return "Tudo em ordem no dia";

        var parts = new List<string>(4);
        var tasks = items.Count(i => i.SourceKind == AlertSourceKind.Task);
        var bills = items.Count(i => i.SourceKind == AlertSourceKind.FinanceObligation);
        var events = items.Count(i => i.SourceKind == AlertSourceKind.Event);
        var subs = items.Count(i => i.SourceKind == AlertSourceKind.Subscription);

        if (tasks > 0) parts.Add(tasks == 1 ? "1 tarefa" : $"{tasks} tarefas");
        if (bills > 0) parts.Add(bills == 1 ? "1 conta" : $"{bills} contas");
        if (events > 0) parts.Add(events == 1 ? "1 evento" : $"{events} eventos");
        if (subs > 0) parts.Add(subs == 1 ? "1 assinatura" : $"{subs} assinaturas");
        return string.Join(" · ", parts);
    }

    public async Task LoadPeopleAsync()
    {
        using var db = _vaultSession.CreateDbContext();
        _allPeopleCache = await InActiveContext(db.People)
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .Include(p => p.SocialProfiles)
            .Include(p => p.Provenances)
            .AsNoTracking()
            .OrderBy(p => p.FullName)
            .ToListAsync();

        ApplyPeopleFilterFromCache();
        await RefreshGoogleContactsAvailabilityAsync(db);
    }

    private void ApplyPeopleFilterFromCache()
    {
        IEnumerable<Person> filtered = _allPeopleCache;

        if (!string.IsNullOrWhiteSpace(PeopleSearch))
        {
            filtered = filtered.Where(p => PhoneNormalizer.MatchesContactSearch(p, PeopleSearch, PeopleSearchMatchMode));
        }

        filtered = PeopleFilterMode switch
        {
            "Birthdays" => filtered.Where(p => p.BirthdayDay.HasValue && p.BirthdayMonth.HasValue && !p.MuteBirthdays),
            "Muted" => filtered.Where(p => p.MuteBirthdays),
            _ => filtered
        };

        filtered = ApplyTemporaryOwnerFilter(filtered);
        var list = filtered
            .OrderBy(p => PhoneNormalizer.NormalizeNameForComparison(p.FullName))
            .ThenBy(p => p.FullName)
            .ToList();

        var prevId = SelectedPerson?.Id;
        AreContactGroupsExpanded = true;
        PeopleList.Clear();
        foreach (var p in list) PeopleList.Add(p);
        if (prevId.HasValue)
        {
            SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == prevId.Value);
        }
    }

    private async Task RefreshGoogleContactsAvailabilityAsync(MeridianDesk.Infrastructure.Persistence.MeridianDeskDbContext? existingDb = null)
    {
        var db = existingDb ?? _vaultSession.CreateDbContext();
        try
        {
            var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync();
            var accounts = await db.ConnectedAccounts.AsNoTracking().OrderBy(a => a.Email).ToListAsync();
            if (settings is not null)
            {
                HasSavedGoogleOAuthCredentials = !string.IsNullOrWhiteSpace(settings.EncryptedGoogleOAuthClientId);
                settings.EncryptedGoogleOAuthClientId = null;
                settings.EncryptedGoogleOAuthClientSecret = null;
                Settings = settings;
                RefreshGoogleOAuthStatus();
            }

            ConnectedAccounts.Clear();
            foreach (var a in accounts)
            {
                a.EncryptedAccessToken = null;
                a.EncryptedRefreshToken = null;
                ConnectedAccounts.Add(a);
            }

            var chosen = Settings.GoogleContactsAccountId.HasValue
                ? accounts.FirstOrDefault(a => a.Id == Settings.GoogleContactsAccountId.Value && a.EnableContactsSync)
                : accounts.FirstOrDefault(a => a.EnableContactsSync);

            IsGoogleContactsSyncAvailable = chosen is not null;
            GoogleContactsAccountEmail = chosen?.Email ?? string.Empty;
            GoogleContactsButtonTooltip = chosen is not null
                ? $"Auditoria e sincronização de contatos vinculada a {chosen.Email}"
                : accounts.Count == 0
                    ? "Conecte uma conta Google em Configurações e habilite o serviço Contatos."
                    : "Habilite o serviço Contatos em uma conta Google em Configurações.";
        }
        finally
        {
            if (existingDb is null)
            {
                await db.DisposeAsync();
            }
        }
    }

    public async Task AddQuickPersonAsync(string fullName, string? phoneRaw, int? bdayDay, int? bdayMonth)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return;
        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var ownerId = await ResolveNewRecordOwnerAsync();
        var person = new Person
        {
            OwnerAccountId = ownerId,
            FullName = fullName.Trim(),
            BirthdayDay = bdayDay,
            BirthdayMonth = bdayMonth,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        if (!string.IsNullOrWhiteSpace(phoneRaw))
        {
            var (norm, fix) = PhoneNormalizer.Normalize(phoneRaw);
            person.Phones.Add(new PersonPhone
            {
                RawNumber = phoneRaw.Trim(),
                NormalizedE164 = norm,
                IsWhatsApp = true,
                NeedsRegionCorrection = fix
            });
        }
        db.People.Add(person);
        await db.SaveChangesAsync();
        await LoadPeopleAsync();
        StatusMessage = $"Contato '{person.FullName}' salvo.";
    }

    public async Task LoadScheduleAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened) return;
        using var db = _vaultSession.CreateDbContext();
        var evs = ApplyTemporaryOwnerFilter(await InActiveContext(db.ScheduleEvents).AsNoTracking().Where(e => !e.IsCancelled).ToListAsync())
            .OrderBy(e => e.StartAtUtc).ToList();
        var tks = ApplyTemporaryOwnerFilter(await InActiveContext(db.TodoTasks).AsNoTracking()
            .OrderBy(t => t.IsCompleted)
            .ThenByDescending(t => t.IsStarred)
            .ThenBy(t => t.DueDate == null)
            .ThenBy(t => t.DueDate)
            .ToListAsync());

        if (IsLocked || !_vaultSession.IsVaultOpened) return;

        var prevTaskId = SelectedTask?.Id;
        EventsList.Clear();
        foreach (var e in evs) EventsList.Add(e);
        TasksList.Clear();
        foreach (var t in tks) TasksList.Add(t);

        RefreshTaskListMetadata(tks);

        if (prevTaskId.HasValue)
        {
            SelectedTask = TasksList.FirstOrDefault(t => t.Id == prevTaskId.Value);
        }

        RebuildFilteredTasks();
        RebuildCalendarGrid();
    }

    private void RefreshTaskListMetadata(IEnumerable<TodoTask> tasks)
    {
        var defaults = new[] { "Minhas tarefas", "Trabalho", "Pessoal", "Projetos" };
        var fromDb = tasks
            .Select(t => string.IsNullOrWhiteSpace(t.ListName) ? "Minhas tarefas" : t.ListName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        TaskListNames.Clear();
        foreach (var d in defaults) TaskListNames.Add(d);
        foreach (var custom in fromDb.Where(n => !TaskListNames.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n))
        {
            TaskListNames.Add(custom);
        }

        TaskListFilterOptions.Clear();
        TaskListFilterOptions.Add("Todas");
        foreach (var used in fromDb.OrderBy(n => string.Equals(n, "Minhas tarefas", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(n => n))
        {
            TaskListFilterOptions.Add(used);
        }
        if (!TaskListFilterOptions.Contains(SelectedTaskListFilter, StringComparer.OrdinalIgnoreCase))
        {
            SelectedTaskListFilter = "Todas";
        }
    }

    private void RebuildFilteredTasks()
    {
        IEnumerable<TodoTask> query = TasksList;

        if (!string.Equals(SelectedTaskListFilter, "Todas", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => string.Equals(
                string.IsNullOrWhiteSpace(t.ListName) ? "Minhas tarefas" : t.ListName,
                SelectedTaskListFilter,
                StringComparison.OrdinalIgnoreCase));
        }

        query = TasksFilterMode switch
        {
            "Pending" => query.Where(t => !t.IsCompleted),
            "Starred" => query.Where(t => !t.IsCompleted && t.IsStarred),
            "Unscheduled" => query.Where(t => !t.IsCompleted && !t.DueDate.HasValue),
            "Completed" => query.Where(t => t.IsCompleted),
            _ => query
        };

        FilteredTasksList.Clear();
        foreach (var t in query) FilteredTasksList.Add(t);
    }

    private void RebuildCalendarGrid()
    {
        if (CalendarDisplayYear <= 0 || CalendarDisplayMonth <= 0)
        {
            var now = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
            CalendarDisplayYear = now.Year;
            CalendarDisplayMonth = now.Month;
            if (SelectedCalendarDate == default) SelectedCalendarDate = now;
        }

        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        var firstOfMonth = new DateOnly(CalendarDisplayYear, CalendarDisplayMonth, 1);
        var monthName = DomainPrimitives.PtBrCulture.DateTimeFormat.GetMonthName(CalendarDisplayMonth);
        if (!string.IsNullOrEmpty(monthName))
        {
            monthName = char.ToUpper(monthName[0], DomainPrimitives.PtBrCulture) + monthName[1..];
        }
        CalendarMonthTitle = $"{monthName} de {CalendarDisplayYear}";

        var firstDayOfWeek = Settings.FirstDayOfWeek;
        var offset = ((int)firstOfMonth.DayOfWeek - (int)firstDayOfWeek + 7) % 7;
        var gridStart = firstOfMonth.AddDays(-offset);

        var eventsByDate = EventsList
            .GroupBy(e => e.IsAllDay && e.AllDayStartDate.HasValue
                ? e.AllDayStartDate.Value
                : DateOnly.FromDateTime(e.StartAtUtc.ToLocalTime().DateTime))
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.StartAtUtc).ToList());

        CalendarDays.Clear();
        for (var i = 0; i < 42; i++)
        {
            var d = gridStart.AddDays(i);
            eventsByDate.TryGetValue(d, out var dayEvents);
            dayEvents ??= [];
            var overflow = Math.Max(0, dayEvents.Count - 2);
            CalendarDays.Add(new CalendarDayCell(
                d,
                d.Day.ToString(CultureInfo.InvariantCulture),
                d.Month == CalendarDisplayMonth && d.Year == CalendarDisplayYear,
                d == today,
                d == SelectedCalendarDate,
                dayEvents,
                overflow));
        }

        SelectedDayEvents.Clear();
        if (eventsByDate.TryGetValue(SelectedCalendarDate, out var selectedList))
        {
            foreach (var ev in selectedList) SelectedDayEvents.Add(ev);
        }

        var selDayName = DomainPrimitives.PtBrCulture.DateTimeFormat.GetDayName(SelectedCalendarDate.DayOfWeek);
        if (!string.IsNullOrEmpty(selDayName))
        {
            selDayName = char.ToUpper(selDayName[0], DomainPrimitives.PtBrCulture) + selDayName[1..];
        }
        SelectedCalendarDateLabel = $"{selDayName}, {SelectedCalendarDate:dd/MM/yyyy}";
    }

    public async Task AddQuickTaskAsync(string title, DateOnly? dueDate)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        using var db = _vaultSession.CreateDbContext();
        var ownerId = await ResolveNewRecordOwnerAsync();
        db.TodoTasks.Add(new TodoTask
        {
            OwnerAccountId = ownerId,
            SyncState = ownerId is null ? SyncState.Synced : SyncState.Pending,
            Title = title.Trim(),
            DueDate = dueDate,
            UpdatedAtUtc = _timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        StatusMessage = "Tarefa salva.";
    }

    public async Task LoadFinanceAsync()
    {
        using (var db = _vaultSession.CreateDbContext())
        {
            var accs = ApplyTemporaryOwnerFilter(await InActiveContext(db.PaymentAccounts).AsNoTracking().OrderBy(a => a.Name).ToListAsync());
            PaymentAccounts.Clear();
            foreach (var a in accs) PaymentAccounts.Add(a);
        }

        var report = await _financeService.BuildMonthlyProjectionAsync(
            SelectedFinanceYear, SelectedFinanceMonth, IncludeExpectedIncomes, FinanceSearch);

        AvailableBalanceDisplay = DomainPrimitives.FormatBrl(report.AvailableBalanceCents);
        OverdueDisplay = DomainPrimitives.FormatBrl(report.OverdueCents);
        ExpectedIncomeDisplay = DomainPrimitives.FormatBrl(report.ExpectedIncomeCents);
        ObligationsDisplay = DomainPrimitives.FormatBrl(report.TotalObligationsCents);
        ProjectedEndDisplay = DomainPrimitives.FormatBrl(report.ProjectedEndBalanceCents);
        FinanceLowestBalanceDisplay = DomainPrimitives.FormatBrl(report.LowestProjectedBalanceCents);
        HasInsufficiencyWarning = report.FirstInsufficientDate.HasValue;
        InsufficiencyWarning = report.FirstInsufficientDate.HasValue
            ? $"Alerta de caixa: saldo insuficiente previsto em {report.FirstInsufficientDate.Value:dd/MM/yyyy} (déficit de {DomainPrimitives.FormatBrl(report.FirstInsufficientDeficitCents)})."
            : "Fluxo de caixa equilibrado neste período.";

        FinanceCoverageSummary = report.FirstInsufficientDate.HasValue
            ? $"Risco de descoberto em {report.FirstInsufficientDate.Value:dd/MM/yyyy} (faltam {DomainPrimitives.FormatBrl(report.FirstInsufficientDeficitCents)})"
            : report.TotalObligationsCents > 0
                ? $"Cobertura integral: menor saldo projetado no mês será de {DomainPrimitives.FormatBrl(report.LowestProjectedBalanceCents)}"
                : "Sem vencimentos previstos neste mês.";

        FinanceDailyBars.Clear();
        var maxVol = report.DailyTimeline.Count == 0
            ? 1L
            : Math.Max(1L, report.DailyTimeline.Max(d => Math.Max(d.OutflowCents, d.InflowCents)));
        HasFinanceActivityInMonth = report.DailyTimeline.Any(d => d.OutflowCents > 0 || d.InflowCents > 0);

        foreach (var pt in report.DailyTimeline)
        {
            var outH = pt.OutflowCents > 0 ? Math.Max(6.0, (double)pt.OutflowCents / maxVol * 64.0) : 0.0;
            var inH = pt.InflowCents > 0 ? Math.Max(6.0, (double)pt.InflowCents / maxVol * 64.0) : 0.0;
            var tip = $"Dia {pt.Date:dd/MM/yyyy}\nEntradas: {DomainPrimitives.FormatBrl(pt.InflowCents)}\nObrigações: {DomainPrimitives.FormatBrl(pt.OutflowCents)}\nSaldo projetado: {DomainPrimitives.FormatBrl(pt.RunningBalanceCents)}";
            FinanceDailyBars.Add(new FinanceCashFlowDayBar(
                pt.Date,
                pt.DayNumber.ToString("D2", CultureInfo.InvariantCulture),
                pt.OutflowCents,
                pt.InflowCents,
                pt.RunningBalanceCents,
                outH,
                inH,
                pt.IsDeficit,
                pt.OutflowCents > 0 || pt.InflowCents > 0,
                pt.OutflowCents > 0,
                pt.InflowCents > 0,
                tip));
        }

        FinanceGroups.Clear();
        foreach (var g in report.GroupedByCollector) FinanceGroups.Add(g);
    }

    [RelayCommand]
    public async Task PreviousFinanceMonthAsync()
    {
        var d = new DateOnly(SelectedFinanceYear, SelectedFinanceMonth, 1).AddMonths(-1);
        SelectedFinanceYear = d.Year;
        SelectedFinanceMonth = d.Month;
        await LoadFinanceAsync();
    }

    [RelayCommand]
    public async Task NextFinanceMonthAsync()
    {
        var d = new DateOnly(SelectedFinanceYear, SelectedFinanceMonth, 1).AddMonths(1);
        SelectedFinanceYear = d.Year;
        SelectedFinanceMonth = d.Month;
        await LoadFinanceAsync();
    }

    public async Task LoadSubscriptionsAsync()
    {
        using var db = _vaultSession.CreateDbContext();
        var list = ApplyTemporaryOwnerFilter(await InActiveContext(db.Subscriptions)
            .Include(s => s.History)
            .AsNoTracking()
            .OrderByDescending(s => s.IsPaidBySelf)
            .ThenBy(s => s.NextRenewalDate)
            .ToListAsync());

        SubscriptionsList.Clear();
        foreach (var s in list) SubscriptionsList.Add(s);

        var selfItems = list.Where(s => s.IsActive && s.IsPaidBySelf).ToList();
        SubscriptionsSelfCount = selfItems.Count;
        SubscriptionsThirdPartyCount = list.Count(s => s.IsActive && !s.IsPaidBySelf);
        SubscriptionsSelfTotalDisplay = DomainPrimitives.FormatBrl(selfItems.Sum(ComputeMonthlyEquivalentCents));
    }

    public static long ComputeMonthlyEquivalentCents(SubscriptionItem sub)
    {
        var interval = Math.Max(1, sub.PeriodInterval);
        return sub.PeriodUnit switch
        {
            RecurrenceUnit.Days => (long)Math.Round(sub.InformativeAmountCents * (30.0 / interval), MidpointRounding.AwayFromZero),
            RecurrenceUnit.Months => (long)Math.Round(sub.InformativeAmountCents / (double)interval, MidpointRounding.AwayFromZero),
            RecurrenceUnit.Years => (long)Math.Round(sub.InformativeAmountCents / (12.0 * interval), MidpointRounding.AwayFromZero),
            _ => sub.InformativeAmountCents
        };
    }

    public async Task LoadNotesAsync()
    {
        using (var db = _vaultSession.CreateDbContext())
        {
            var groups = ApplyTemporaryOwnerFilter(await InActiveContext(db.NoteGroups).AsNoTracking().OrderBy(g => g.SortOrder).ToListAsync());
            MeridianDesk.App.Converters.NoteGroupTitleConverter.RegisterGroups(groups);
            NoteGroups.Clear();
            foreach (var g in groups) NoteGroups.Add(g);
        }

        SelectedNoteFilterGroup = SelectedNoteGroupFilterId.HasValue
            ? NoteGroups.FirstOrDefault(g => g.Id == SelectedNoteGroupFilterId.Value)
            : null;
        if (SelectedNoteGroupFilterId.HasValue && SelectedNoteFilterGroup is null)
        {
            SelectedNoteGroupFilterId = null;
        }

        var prevId = SelectedNote?.Id;
        var notes = await _notesService.SearchAsync(NotesSearch);
        if (SelectedNoteGroupFilterId.HasValue)
        {
            notes = notes.Where(n => n.GroupId == SelectedNoteGroupFilterId.Value).ToList();
        }
        NotesList.Clear();
        foreach (var n in notes) NotesList.Add(n);
        if (prevId.HasValue)
        {
            SelectedNote = NotesList.FirstOrDefault(n => n.Id == prevId.Value);
        }
        else
        {
            SelectedNote = null;
        }

        if (SelectedNote is not null)
        {
            var matched = SelectedNote.GroupId.HasValue
                ? NoteGroups.FirstOrDefault(g => g.Id == SelectedNote.GroupId.Value)
                : null;
            SelectedNoteEditorGroup = matched;
            SelectedNoteCurrentGroupName = matched?.Name ?? "Sem grupo";
        }
    }

    public async Task LoadAlertsAsync()
    {
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        ActiveAlerts.Clear();
        foreach (var a in active) ActiveAlerts.Add(a);

        using var db = _vaultSession.CreateDbContext();
        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        var alertsById = (await InActiveContext(db.AlertItems).AsNoTracking().ToListAsync())
            .ToDictionary(a => a.Id);

        var history = (await db.AlertHistoryEntries.AsNoTracking().ToListAsync())
            .OrderByDescending(h => h.OccurredAtUtc)
            .ThenByDescending(h => h.Action)
            .Take(100)
            .ToList();

        var latestActionableIdByAlert = history
            .Where(h => h.Action is AlertHistoryAction.DismissedOccurrence or AlertHistoryAction.Removed)
            .GroupBy(h => h.AlertItemId)
            .ToDictionary(g => g.Key, g => g.First().Id);

        AlertHistory.Clear();
        AlertHistoryDisplay.Clear();
        foreach (var h in history)
        {
            AlertHistory.Add(h);
            alertsById.TryGetValue(h.AlertItemId, out var alert);
            var title = alert?.Title ?? "Alerta";
            var actionLabel = FormatHistoryActionLabel(h.Action);
            var detailsText = string.IsNullOrWhiteSpace(h.Details)
                ? $"{actionLabel}: {title}"
                : h.Details.Trim();

            var canRestore = alert is not null
                && (alert.Status == AlertStatus.DismissedForOccurrence || alert.Status == AlertStatus.Removed)
                && alert.OccurrenceDate >= today.AddDays(-1)
                && latestActionableIdByAlert.TryGetValue(h.AlertItemId, out var latestId)
                && latestId == h.Id;

            AlertHistoryDisplay.Add(new AlertHistoryDisplayItem(
                h.Id,
                h.AlertItemId,
                alert?.SourceKind ?? AlertSourceKind.Task,
                title,
                actionLabel,
                detailsText,
                h.OccurredAtUtc.ToLocalTime(),
                canRestore));
        }
    }

    private static string FormatHistoryActionLabel(AlertHistoryAction action) =>
        action switch
        {
            AlertHistoryAction.Created => "Alerta gerado",
            AlertHistoryAction.DeliveredWindows => "Notificação enviada",
            AlertHistoryAction.DeliveredBanner => "Aviso exibido",
            AlertHistoryAction.BannerClosed => "Banner fechado",
            AlertHistoryAction.DismissedOccurrence => "Ignorado desta vez",
            AlertHistoryAction.Undismissed => "Restaurado",
            AlertHistoryAction.Removed => "Removido",
            AlertHistoryAction.SourceCompletedOrCancelled => "Concluído na origem",
            AlertHistoryAction.SourceUpdated => "Origem atualizada",
            _ => "Registro"
        };

    [RelayCommand]
    public async Task DismissAlertAsync(Guid alertId)
    {
        await _alertEngine.DismissForOccurrenceAsync(alertId);
        await RefreshCurrentSectionAsync();
        StatusMessage = "Aviso ignorado desta vez.";
    }

    [RelayCommand]
    public async Task UndismissAlertAsync(Guid alertId)
    {
        var res = await _alertEngine.UndismissAsync(alertId);
        StatusMessage = res.IsSuccess ? "Alerta restaurado para os alertas ativos." : res.ErrorMessage;
        await LoadAlertsAsync();
        await RefreshDashboardIndicatorsAsync();
    }

    public async Task LoadSettingsAsync()
    {
        using var db = _vaultSession.CreateDbContext();
        var loadedSettings = await db.Settings.AsNoTracking().FirstOrDefaultAsync() ?? new VaultSettings();
        _persistedAllowLocalContext = loadedSettings.AllowLocalContext;
        HasSavedGoogleOAuthCredentials = !string.IsNullOrWhiteSpace(loadedSettings.EncryptedGoogleOAuthClientId);
        // Nunca expor nem manter textos cifrados de credenciais OAuth no objeto Settings da UI
        loadedSettings.EncryptedGoogleOAuthClientId = null;
        loadedSettings.EncryptedGoogleOAuthClientSecret = null;
        Settings = loadedSettings;

        SelectedTodayHorizonDays = Settings.TodayHorizonDays switch { 15 => 15, 30 => 30, _ => 7 };
        var accs = await db.ConnectedAccounts.AsNoTracking().ToListAsync();
        ConnectedAccounts.Clear();
        foreach (var a in accs)
        {
            a.EncryptedAccessToken = null;
            a.EncryptedRefreshToken = null;
            ConnectedAccounts.Add(a);
        }

        var muted = ApplyTemporaryOwnerFilter(await InActiveContext(db.People).AsNoTracking().Where(p => p.MuteBirthdays).OrderBy(p => p.FullName).ToListAsync());
        MutedPeople.Clear();
        foreach (var p in muted) MutedPeople.Add(p);

        RefreshGoogleOAuthStatus();
        await RefreshOwnerContextsAsync();
        await RefreshOAuthProfilesAsync();
        await RefreshGoogleContactsAvailabilityAsync(db);
    }

    public ObservableCollection<GoogleOAuthProfileSummary> OAuthProfileChoices { get; } = [];
    [ObservableProperty] private GoogleOAuthProfileSummary? _selectedOAuthProfile;
    [ObservableProperty] private string _newOAuthProfileName = "Meu Google";
    [ObservableProperty] private string _accountLabelDraft = string.Empty;

    private async Task RefreshOAuthProfilesAsync()
    {
        OAuthProfileChoices.Clear();
        if (_oauthProfileService is null) return;
        foreach (var profile in await _oauthProfileService.ListAsync()) OAuthProfileChoices.Add(profile);
        SelectedOAuthProfile ??= OAuthProfileChoices.FirstOrDefault();
        HasSavedGoogleOAuthCredentials = OAuthProfileChoices.Count > 0 || HasSavedGoogleOAuthCredentials;
        RefreshGoogleOAuthStatus();
    }

    private void RefreshGoogleOAuthStatus()
    {
        var hasEnvFallback = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID"));
        var configured = HasSavedGoogleOAuthCredentials || hasEnvFallback;
        IsGoogleOAuthConfigured = configured;

        if (HasPendingGoogleOAuthDraft)
        {
            GoogleOAuthStatusText = HasSavedGoogleOAuthCredentials
                ? "Nova credencial preenchida · conecte para substituir"
                : "Credencial preenchida · conecte para salvar";

            GoogleOAuthDraftSummaryText = IsGoogleOAuthDraftFromJson
                ? "Arquivo JSON carregado de forma oculta. Clique em 'Conectar Google' para validar e salvar automaticamente."
                : "Dados preenchidos de forma oculta. Clique em 'Conectar Google' para validar e salvar automaticamente.";
        }
        else
        {
            GoogleOAuthDraftSummaryText = string.Empty;
            GoogleOAuthStatusText = configured ? "Credencial criptografada ativa" : "Credencial OAuth pendente";
        }
    }

    public async Task SaveSettingsAsync(VaultSettings updated)
    {
        if (_contextService is not null)
        {
            try
            {
                if (updated.AllowLocalContext != _persistedAllowLocalContext)
                    await _contextService.SetLocalEnabledAsync(updated.AllowLocalContext);
                if (SelectedDefaultOwnerChoice is not null)
                    await _contextService.SetDefaultOwnerAsync(SelectedDefaultOwnerChoice.AccountId);
                else if (updated.AllowLocalContext)
                    await _contextService.SetDefaultOwnerAsync(null);
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
                return;
            }
        }
        using var db = _vaultSession.CreateDbContext();
        var existing = await db.Settings.FirstOrDefaultAsync();
        if (existing is null)
        {
            updated.EncryptedGoogleOAuthClientId = null;
            updated.EncryptedGoogleOAuthClientSecret = null;
            db.Settings.Add(updated);
            HasSavedGoogleOAuthCredentials = false;
        }
        else
        {
            existing.StartWithWindows = updated.StartWithWindows;
            existing.MinimizeToTrayOnClose = updated.MinimizeToTrayOnClose;
            existing.ShowDockOnAllVirtualDesktops = updated.ShowDockOnAllVirtualDesktops;
            existing.IdleLockMinutes = updated.IdleLockMinutes;
            existing.LockOnWindowsSessionLock = updated.LockOnWindowsSessionLock;
            existing.TimeZoneId = updated.TimeZoneId;
            existing.FirstDayOfWeek = updated.FirstDayOfWeek;
            existing.DailySummaryTime = updated.DailySummaryTime;
            existing.BirthdayLeadDays = updated.BirthdayLeadDays;
            existing.EventLeadMinutes = updated.EventLeadMinutes;
            existing.SubscriptionLeadDays = updated.SubscriptionLeadDays;
            existing.FinanceLeadDays = updated.FinanceLeadDays;
            existing.WindowsNotificationsEnabled = updated.WindowsNotificationsEnabled;
            existing.GenericExternalNotifications = updated.GenericExternalNotifications;
            existing.FloatingBannerEnabled = updated.FloatingBannerEnabled;
            existing.TodayHorizonDays = updated.TodayHorizonDays;
            existing.BackupDirectory = updated.BackupDirectory;
            existing.GoogleContactsAccountId = updated.GoogleContactsAccountId;
            existing.AllowLocalContext = updated.AllowLocalContext;
            existing.DefaultOwnerAccountId = SelectedDefaultOwnerChoice is not null
                ? SelectedDefaultOwnerChoice.AccountId
                : updated.DefaultOwnerAccountId;
            HasSavedGoogleOAuthCredentials = !string.IsNullOrWhiteSpace(existing.EncryptedGoogleOAuthClientId);
        }
        await db.SaveChangesAsync();
        _persistedAllowLocalContext = updated.AllowLocalContext;
        updated.EncryptedGoogleOAuthClientId = null;
        updated.EncryptedGoogleOAuthClientSecret = null;
        Settings = updated;
        SettingsSaved?.Invoke(this, EventArgs.Empty);
        SelectedTodayHorizonDays = updated.TodayHorizonDays switch { 15 => 15, 30 => 30, _ => 7 };
        RefreshGoogleOAuthStatus();
        await RefreshGoogleContactsAvailabilityAsync(db);
        await RefreshOwnerContextsAsync();
        StatusMessage = "Configurações salvas.";
    }

    [RelayCommand]
    public async Task SetDefaultOwnerAsync(OwnerChoice? choice)
    {
        if (choice is null || _contextService is null) return;
        SelectedDefaultOwnerChoice = choice;
        try
        {
            await _contextService.SetDefaultOwnerAsync(choice.AccountId);
            Settings.DefaultOwnerAccountId = choice.AccountId;
            SelectedCreationOwnerChoice = choice;
            StatusMessage = $"Destino padrão atualizado: {choice.Label}.";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    [RelayCommand]
    public async Task ToggleLocalContextAsync()
    {
        var enabling = !Settings.AllowLocalContext;
        if (!enabling)
        {
            OpenConfirmActionModal(
                "Ocultar contexto Local?",
                "Os registros Locais ficarão ocultos enquanto Local estiver desativado e voltarão a aparecer se você reativá-lo.",
                ["Nenhum registro será apagado.", "Se Local for o destino padrão, escolha uma conta Google antes de cadastrar no contexto Todos."],
                "Desativar Local",
                isDanger: true,
                async () =>
                {
                    Settings.AllowLocalContext = false;
                    await SaveSettingsAsync(Settings);
                });
            return;
        }
        Settings.AllowLocalContext = true;
        await SaveSettingsAsync(Settings);
    }

    [RelayCommand]
    public async Task<Result<string>> CreateBackupAsync()
    {
        if (IsCreatingBackup) return Result<string>.Fail("Backup já está em andamento.");
        IsCreatingBackup = true;
        StatusMessage = "Gerando backup criptografado...";
        try
        {
            var res = await _vaultSession.CreateEncryptedBackupAsync(Settings.BackupDirectory);
            StatusMessage = res.IsSuccess ? $"Backup criado em: {res.Value}" : res.ErrorMessage;
            return res;
        }
        finally
        {
            IsCreatingBackup = false;
        }
    }

    public async Task<string> ImportMetaFileAsync(string filePath)
    {
        var parsed = MetaExportImporter.ParseFile(filePath);
        var summary = await _importService.EvaluateImportAsync(
            parsed.FormatName, parsed.RecognizedFields, parsed.IncompatibleSections, parsed.Candidates);

        var created = 0;
        foreach (var ev in summary.Evaluations.Where(e => e.Category == ImportMatchCategory.NewPerson))
        {
            await _importService.CreateNewFromCandidateAsync(ev.Candidate);
            created++;
        }

        await LoadPeopleAsync();
        var msg = $"Importação '{summary.FormatName}': {created} novos, {summary.ExistingLinkCount} existentes, {summary.PossibleDuplicateCount} para revisão.";
        StatusMessage = msg;
        return msg;
    }
}
