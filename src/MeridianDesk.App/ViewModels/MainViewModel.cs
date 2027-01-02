using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Accounts;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.People.Import;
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
    private readonly IAccountSyncService _googleSync;
    private readonly TimeProvider _timeProvider;
    private readonly IContextService? _contextService;
    private readonly IOAuthProfileService? _oauthProfileService;
    private readonly IAccountRemovalService? _accountRemovalService;
    private readonly ChangeHistoryService? _changeHistoryService;
    private readonly IRecordTransferService? _recordTransferService;
    private readonly IAppDeploymentEnvironment? _deploymentEnvironment;
    private readonly IRemoteAccountFacade? _remoteAccountFacade;
    private readonly RecordMutationCoordinator _recordMutationCoordinator;
    private readonly AccountOperationCoordinator _accountOperationCoordinator;
    private readonly ConnectedAccountService _connectedAccountService;
    private readonly ActionExecutionGate _actionGate = new();

    public VaultGateViewModel Gate { get; }

    public MainViewModel(
        IVaultSession vaultSession,
        TodayQueryService todayService,
        AlertEngineService alertEngine,
        ContactImportService importService,
        FinanceService financeService,
        SubscriptionService subscriptionService,
        NotesService notesService,
        IAccountSyncService googleSync,
        TimeProvider timeProvider,
        IContextService? contextService = null,
        IOAuthProfileService? oauthProfileService = null,
        IAccountRemovalService? accountRemovalService = null,
        ChangeHistoryService? changeHistoryService = null,
        IRecordTransferService? recordTransferService = null,
        RecordMutationCoordinator? recordMutationCoordinator = null,
        AccountOperationCoordinator? accountOperationCoordinator = null,
        ConnectedAccountService? connectedAccountService = null,
        IAppDeploymentEnvironment? deploymentEnvironment = null,
        IRemoteAccountFacade? remoteAccountFacade = null,
        IVaultSelectionPreferences? vaultSelectionPreferences = null)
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
        _recordTransferService = recordTransferService;
        _deploymentEnvironment = deploymentEnvironment;
        _remoteAccountFacade = remoteAccountFacade;
        _recordMutationCoordinator = recordMutationCoordinator ?? new RecordMutationCoordinator();
        _accountOperationCoordinator = accountOperationCoordinator ?? new AccountOperationCoordinator();
        _connectedAccountService = connectedAccountService ?? new ConnectedAccountService(_vaultSession, _accountOperationCoordinator);
        Gate = new VaultGateViewModel(
            vaultSession as IVaultGateFacade ?? new VaultSessionGateAdapter(vaultSession),
            _deploymentEnvironment,
            vaultSelectionPreferences);
        Gate.VaultUnlocked += async (_, _) => await HandleGateVaultUnlockedAsync();
        PropertyChanged += OnModalDraftPropertyChanged;

        VaultExists = _vaultSession.Paths.VaultExists();
        IsLocked = _vaultSession.IsUiLocked || !_vaultSession.IsVaultOpened;
        VaultDirectoryDisplay = _vaultSession.Paths.VaultFilePath;
        VaultFolderName = _vaultSession.Paths.GetFolderLabel();
        RefreshVaultIdentityDisplay();

        var nowLocal = _timeProvider.GetLocalNow().DateTime;
        var now = DateOnly.FromDateTime(nowLocal);
        Finance = new FinanceViewModel(
            _financeService,
            _timeProvider,
            _actionGate,
            message => StatusMessage = message,
            RefreshPendingTransferIdsAsync,
            items => ApplyTemporaryOwnerFilter(items),
            () => SelectedCreationOwnerChoice?.Selection,
            () => !IsLocked && _vaultSession.IsVaultOpened,
            asIncome => OpenBalanceIncomeModal(asIncome),
            OpenNewAccountModal,
            OpenNewPurchaseModalAsync,
            RequestDeletePaymentAccount,
            RequestDeleteObligation,
            RequestTransferRecordAsync,
            () => ShowOwnerBadges,
            ConnectedAccounts,
            () => PendingTransferRecordIds);
        Finance.PropertyChanged += OnFinanceViewModelPropertyChanged;
        CalendarDisplayYear = now.Year;
        CalendarDisplayMonth = now.Month;
        SelectedCalendarDate = now;
        FocusedDashboardDate = now;
        TodayDateDisplay = FormatDateHeader(nowLocal);
    }

    public FinanceViewModel Finance { get; }

    private void OnFinanceViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var mapped = e.PropertyName switch
        {
            nameof(FinanceViewModel.SelectedYear) => nameof(SelectedFinanceYear),
            nameof(FinanceViewModel.SelectedMonth) => nameof(SelectedFinanceMonth),
            nameof(FinanceViewModel.IncludeExpectedIncomes) => nameof(IncludeExpectedIncomes),
            nameof(FinanceViewModel.ExpectedIncomesToggleLabel) => nameof(ExpectedIncomesToggleLabel),
            nameof(FinanceViewModel.Search) => nameof(FinanceSearch),
            nameof(FinanceViewModel.AvailableBalanceDisplay) => nameof(AvailableBalanceDisplay),
            nameof(FinanceViewModel.OverdueDisplay) => nameof(OverdueDisplay),
            nameof(FinanceViewModel.ExpectedIncomeDisplay) => nameof(ExpectedIncomeDisplay),
            nameof(FinanceViewModel.ObligationsDisplay) => nameof(ObligationsDisplay),
            nameof(FinanceViewModel.ProjectedEndDisplay) => nameof(ProjectedEndDisplay),
            nameof(FinanceViewModel.LowestBalanceDisplay) => nameof(FinanceLowestBalanceDisplay),
            nameof(FinanceViewModel.CoverageSummary) => nameof(FinanceCoverageSummary),
            nameof(FinanceViewModel.HasActivityInMonth) => nameof(HasFinanceActivityInMonth),
            nameof(FinanceViewModel.HasInsufficiencyWarning) => nameof(HasInsufficiencyWarning),
            nameof(FinanceViewModel.InsufficiencyWarning) => nameof(InsufficiencyWarning),
            nameof(FinanceViewModel.PurchasePreviewText) => nameof(PurchasePreviewText),
            nameof(FinanceViewModel.CyclePreviewText) => nameof(CyclePreviewText),
            _ => null
        };
        if (mapped is not null)
            OnPropertyChanged(mapped);
    }

    private sealed class CombinedRecordMutationLease(IAsyncDisposable accountLease, IAsyncDisposable recordLease) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await recordLease.DisposeAsync();
            await accountLease.DisposeAsync();
        }
    }

    private async Task<IAsyncDisposable> AcquireRecordMutationAsync(
        TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var accountIds = await FindMutationAccountIdsAsync(kind, recordId, cancellationToken);
            var accountLease = await _accountOperationCoordinator.AcquireAsync(accountIds, cancellationToken);
            IAsyncDisposable? recordLease = null;
            try
            {
                recordLease = await _recordMutationCoordinator.AcquireAsync(kind, recordId, cancellationToken);
                var currentAccountIds = await FindMutationAccountIdsAsync(kind, recordId, cancellationToken);
                if (currentAccountIds.All(accountIds.Contains))
                    return new CombinedRecordMutationLease(accountLease, recordLease);
            }
            catch
            {
                if (recordLease is not null)
                    await recordLease.DisposeAsync();
                await accountLease.DisposeAsync();
                throw;
            }
            if (recordLease is not null)
                await recordLease.DisposeAsync();
            await accountLease.DisposeAsync();
        }
    }

    private async Task<HashSet<Guid>> FindMutationAccountIdsAsync(
        TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken)
    {
        using var db = _vaultSession.CreateDbContext();
        var ids = new HashSet<Guid>();
        Guid? ownerId = kind switch
        {
            TransferRecordKind.Contact => await db.People.Where(item => item.Id == recordId).Select(item => item.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            TransferRecordKind.Event => await db.ScheduleEvents.Where(item => item.Id == recordId).Select(item => item.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            TransferRecordKind.Task => await db.TodoTasks.Where(item => item.Id == recordId).Select(item => item.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            TransferRecordKind.Finance => await db.FinancialObligations.Where(item => item.Id == recordId).Select(item => item.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            TransferRecordKind.Subscription => await db.Subscriptions.Where(item => item.Id == recordId).Select(item => item.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            TransferRecordKind.Note => await db.Notes.Where(item => item.Id == recordId).Select(item => item.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            _ => null
        };
        if (ownerId is Guid owner)
            ids.Add(owner);
        var activeTransfers = await db.RecordTransferOperations.AsNoTracking()
            .Where(item => item.RecordKind == kind && item.RecordId == recordId &&
                           item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled)
            .Select(item => new { item.SourceAccountId, item.DestinationAccountId })
            .ToListAsync(cancellationToken);
        foreach (var transfer in activeTransfers)
        {
            if (transfer.SourceAccountId is Guid source)
                ids.Add(source);
            if (transfer.DestinationAccountId is Guid destination)
                ids.Add(destination);
        }
        return ids;
    }

    [ObservableProperty] private bool _vaultExists;
    [ObservableProperty] private bool _isLocked = true;
    partial void OnIsLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCreateRecords));
        OnPropertyChanged(nameof(CanNavigateWorkspace));
    }
    [ObservableProperty] private bool _awaitingRecoveryConfirmation;
    [ObservableProperty] private string _pendingRecoveryKey = string.Empty;
    [ObservableProperty] private bool _hasConfirmedRecoverySaved;
    [ObservableProperty] private string _vaultDirectoryDisplay = string.Empty;
    [ObservableProperty] private string _vaultFolderName = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultDisplayName = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultRenameInput = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultIdDisplay = string.Empty;
    [ObservableProperty] private bool _isVaultPathRevealed;
    [ObservableProperty] private bool _isLoginVaultPathRevealed;
    [ObservableProperty] private string? _recoveryKeyBanner;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private AppSection _currentSection = AppSection.Today;

    private static string ResolveSolutionVersion()
    {
        var info = typeof(MainViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx >= 0 ? info[..plusIdx] : info;
        }
        return typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }

    public string AppVersionDisplay => Strings.Format(Strings.App_LoginVersionFormat, ResolveSolutionVersion());
    public string AboutVersionDisplay => Strings.Format(Strings.App_VersionBadgeFormat, ResolveSolutionVersion());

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
    [ObservableProperty] private string _dashboardPeriodTabLabel = string.Empty;
    [ObservableProperty] private string _dashboardPeriodRange = string.Empty;
    public ObservableCollection<TodayBirthdayCard> TodayBirthdays { get; } = [];
    public ObservableCollection<TodayBirthdayCard> TodayPeriodBirthdays { get; } = [];
    public ObservableCollection<TodayAttentionItem> TodayItems { get; } = [];
    public ObservableCollection<TodayAttentionItem> WeekItems { get; } = [];
    public ObservableCollection<TodayAttentionItem> TodayPeriodItems { get; } = [];

    // Contacts & Merge Review
    private List<Person> _allPeopleCache = [];
    [ObservableProperty] private string _peopleSearch = string.Empty;
    [ObservableProperty] private ContactSearchMatchMode _peopleSearchMatchMode = ContactSearchMatchMode.Contains;
    [ObservableProperty] private string _settingsTab = "General";

    [RelayCommand]
    private void SelectSettingsTab(string tab) => SettingsTab = tab;

    public bool ShowingPeriodBirthdays => PeopleFilterMode == "PeriodBirthdays";

    [NotifyPropertyChangedFor(nameof(ShowingPeriodBirthdays))]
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
    public IReadOnlyList<ContactSearchModeOption> ContactSearchModes { get; } =
    [
        new(ContactSearchMatchMode.Contains, Strings.VM_SearchModeContains),
        new(ContactSearchMatchMode.StartsWith, Strings.VM_SearchModeStartsWith),
        new(ContactSearchMatchMode.EndsWith, Strings.VM_SearchModeEndsWith)
    ];
    public ObservableCollection<Person> PeopleList { get; } = [];
    public ObservableCollection<ImportCandidateEvaluation> PendingImportEvaluations { get; } = [];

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
    [ObservableProperty] private bool _showChangeHistoryTab;
    [ObservableProperty] private bool _showTransferOperationsTab;
    [ObservableProperty] private bool _showPrivateVaultConflictsTab;
    [ObservableProperty] private ConnectedAccount? _selectedPrivateVaultAccount;
    [ObservableProperty] private string _privateVaultConflictMessage = string.Empty;
    [ObservableProperty] private string _privateVaultConflictNotice = string.Empty;
    [ObservableProperty] private bool _isLoadingPrivateVaultConflicts;
    [ObservableProperty] private PrivateVaultConflictPreview? _privateVaultConflictPreview;
    [ObservableProperty] private PrivateVaultStatus? _privateVaultStatus;
    [ObservableProperty] private string _changeHistorySearchText = string.Empty;
    [ObservableProperty] private string _changeHistoryKindFilter = Strings.Common_All_Masc;
    [ObservableProperty] private string _changeHistoryPeriodFilter = Strings.Common_All_Masc;
    [ObservableProperty] private string _changeHistoryActionFilter = Strings.Common_All_Fem;
    [ObservableProperty] private ChangeHistoryDisplayItem? _selectedChangeHistoryItem;
    public ObservableCollection<SyncModulePublicSummary> SyncModuleSummaries { get; } = [];
    public ObservableCollection<SyncAuditEntry> SyncAuditEntries { get; } = [];
    public ObservableCollection<SyncAuditEntry> FilteredSyncAuditEntries { get; } = [];
    public ObservableCollection<ChangeHistoryDisplayItem> ChangeHistoryItems { get; } = [];
    public ObservableCollection<TransferOperationDisplayItem> TransferOperationItems { get; } = [];
    public ObservableCollection<PrivateVaultRecordConflictChoice> PrivateVaultConflictChoices { get; } = [];
    public bool ShowSyncAuditContent => !ShowChangeHistoryTab && !ShowTransferOperationsTab && !ShowPrivateVaultConflictsTab;
    public bool CanResolvePrivateVaultConflicts => SelectedPrivateVaultAccount?.EnableMeridianDataBackup == true &&
        PrivateVaultConflictPreview?.CanResolve == true &&
        PrivateVaultConflictChoices.Count > 0 && PrivateVaultConflictChoices.All(choice => choice.SelectedVariant is not null);
    public string PrivateVaultLastPublishedText => PrivateVaultStatus?.LastPublishedAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
        ?? (PrivateVaultStatus?.RemoteArchiveExists == true && PrivateVaultStatus.LatestRemoteSnapshotAtUtc is DateTimeOffset remote
            ? remote.ToLocalTime().ToString("dd/MM/yyyy HH:mm") + Strings.VM_RemoteCopyFoundSuffix
            : PrivateVaultStatus?.RemoteArchiveExists == true ? Strings.VM_RemoteCopyExistsNoLocalDate : Strings.VM_NotPublishedYet);
    public string PrivateVaultLastDownloadedText => PrivateVaultStatus?.LastLocalDownloadAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? Strings.VM_NotDownloadedInInstall;
    public string PrivateVaultLastVerifiedText => PrivateVaultStatus?.LastVerifiedAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? Strings.VM_NotCheckedThisSession;
    public string PrivateVaultStatusLabelText => !string.IsNullOrWhiteSpace(PrivateVaultStatus?.StatusLabel)
        ? PrivateVaultStatus!.StatusLabel
        : SelectedPrivateVaultAccount is null ? Strings.VM_NoAccount : SelectedPrivateVaultAccount.EnableMeridianDataBackup ? Strings.VM_AwaitingCheck : Strings.PrivateVault_StatusDisabled;
    public string PrivateVaultRevisionIdentityText => PrivateVaultStatus is null
        ? "-"
        : !string.IsNullOrWhiteSpace(PrivateVaultStatus.LatestCommitId)
            ? Strings.Format(Strings.VM_PrivateVaultRevisionFormat, PrivateVaultStatus.LatestCommitId[..Math.Min(12, PrivateVaultStatus.LatestCommitId.Length)], PrivateVaultStatus.CurrentRevision ?? "-")
            : PrivateVaultStatus.CurrentRevision ?? Strings.Common_None_Fem;

    public IReadOnlyList<string> ChangeHistoryKindFilters { get; } = [Strings.Common_All_Masc, Strings.VM_KindContact, Strings.VM_KindEvent, Strings.Conv_AlertKindTask, Strings.Nav_Finance, Strings.Conv_AlertKindSubscription, Strings.VM_KindNote];
    public IReadOnlyList<string> ChangeHistoryPeriodFilters { get; } = [Strings.Common_All_Masc, Strings.Common_Today, Strings.VM_FilterLast7Days];
    public IReadOnlyList<string> ChangeHistoryActionFilters { get; } = [Strings.Common_All_Fem, Strings.VM_ActionCreated, Strings.VM_ActionUpdated, Strings.VM_ActionRemoved, Strings.VM_ActionConflictDismissed, Strings.VM_ActionTransferred];

    partial void OnChangeHistorySearchTextChanged(string value) => ApplyChangeHistoryFilters();
    partial void OnChangeHistoryKindFilterChanged(string value) => ApplyChangeHistoryFilters();
    partial void OnChangeHistoryPeriodFilterChanged(string value) => ApplyChangeHistoryFilters();
    partial void OnChangeHistoryActionFilterChanged(string value) => ApplyChangeHistoryFilters();
    partial void OnShowChangeHistoryTabChanged(bool value) => OnPropertyChanged(nameof(ShowSyncAuditContent));
    partial void OnShowTransferOperationsTabChanged(bool value) => OnPropertyChanged(nameof(ShowSyncAuditContent));
    partial void OnShowPrivateVaultConflictsTabChanged(bool value) => OnPropertyChanged(nameof(ShowSyncAuditContent));
    partial void OnSelectedPrivateVaultAccountChanged(ConnectedAccount? value)
    {
        PrivateVaultStatus = null;
        PrivateVaultConflictPreview = null;
        PrivateVaultConflictNotice = string.Empty;
        PrivateVaultConflictMessage = value is null ? "Selecione uma conta Google." : "Carregue a auditoria desta conta.";
        foreach (var choice in PrivateVaultConflictChoices)
            choice.PropertyChanged -= OnPrivateVaultConflictChoiceChanged;
        PrivateVaultConflictChoices.Clear();
        OnPropertyChanged(nameof(CanResolvePrivateVaultConflicts));
        OnPropertyChanged(nameof(PrivateVaultLastPublishedText));
        OnPropertyChanged(nameof(PrivateVaultLastDownloadedText));
        OnPropertyChanged(nameof(PrivateVaultLastVerifiedText));
        OnPropertyChanged(nameof(PrivateVaultStatusLabelText));
        OnPropertyChanged(nameof(PrivateVaultRevisionIdentityText));
    }

    partial void OnPrivateVaultStatusChanged(PrivateVaultStatus? value)
    {
        OnPropertyChanged(nameof(PrivateVaultLastPublishedText));
        OnPropertyChanged(nameof(PrivateVaultLastDownloadedText));
        OnPropertyChanged(nameof(PrivateVaultLastVerifiedText));
        OnPropertyChanged(nameof(PrivateVaultStatusLabelText));
        OnPropertyChanged(nameof(PrivateVaultRevisionIdentityText));
    }

    [ObservableProperty] private PrivateVaultInspectionReport? _privateVaultPreview;
    [ObservableProperty] private bool _isPrivateVaultPreviewOpen;
    [ObservableProperty] private ManualCloudBackupRestorePreview? _manualCloudBackupPreview;
    [ObservableProperty] private bool _isManualCloudBackupPreviewOpen;

    public ObservableCollection<ManualCloudBackupDisplayItem> ManualCloudBackups { get; } = [];

    public string PrivateVaultPreviewSummaryText => PrivateVaultPreview is null
        ? string.Empty
        : Strings.Format(
            Strings.SyncUI_PrivatePreviewSummaryFormat,
            PrivateVaultPreview.LocalRecordCount,
            PrivateVaultPreview.RemoteRecordCount,
            PrivateVaultPreview.LocalPendingUploadCount,
            PrivateVaultPreview.RemotePendingApplyCount,
            PrivateVaultPreview.ConflictKeys.Count);

    public string ManualCloudBackupPreviewSummaryText => ManualCloudBackupPreview is null
        ? string.Empty
        : Strings.Format(
            Strings.SyncUI_ManualBackupRestoreSummaryFormat,
            ManualCloudBackupPreview.Backup.BackupId,
            ManualCloudBackupPreview.NewRecordsInBackup,
            ManualCloudBackupPreview.ChangedRecordsInBackup,
            ManualCloudBackupPreview.LocalOnlyRecords,
            ManualCloudBackupPreview.PendingOperationKeys.Count);

    partial void OnPrivateVaultPreviewChanged(PrivateVaultInspectionReport? value) =>
        OnPropertyChanged(nameof(PrivateVaultPreviewSummaryText));

    partial void OnManualCloudBackupPreviewChanged(ManualCloudBackupRestorePreview? value) =>
        OnPropertyChanged(nameof(ManualCloudBackupPreviewSummaryText));

    [RelayCommand]
    public async Task OpenPrivateVaultPreviewAsync()
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || IsLoadingPrivateVaultConflicts)
            return;

        IsLoadingPrivateVaultConflicts = true;
        try
        {
            PrivateVaultPreview = await _googleSync.InspectPrivateVaultAsync(account.Id);
            IsPrivateVaultPreviewOpen = true;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("PrivateVault", "OpenPrivateVaultPreviewAsync", ex, account.Id.ToString("N"));
            StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_LoadPrivateVaultAudit, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
        }
        finally
        {
            IsLoadingPrivateVaultConflicts = false;
        }
    }

    [RelayCommand]
    public void CancelPrivateVaultPreview()
    {
        IsPrivateVaultPreviewOpen = false;
        PrivateVaultPreview = null;
    }

    [RelayCommand]
    public async Task LoadManualCloudBackupsAsync()
    {
        var account = SelectedPrivateVaultAccount;
        ManualCloudBackups.Clear();
        if (account is null || !account.EnableMeridianDataBackup)
            return;

        try
        {
            var items = await _googleSync.ListManualCloudBackupsAsync(account.Id);
            foreach (var item in items)
                ManualCloudBackups.Add(new ManualCloudBackupDisplayItem(item));
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("PrivateVault", "LoadManualCloudBackupsAsync", ex, account.Id.ToString("N"));
        }
    }

    [RelayCommand]
    public Task CreateManualCloudBackupAsync()
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || IsLoadingPrivateVaultConflicts)
            return Task.CompletedTask;

        return _actionGate.TryRunAsync($"vault:manual-cloud-backup:{account.Id:N}", async () =>
        {
            IsLoadingPrivateVaultConflicts = true;
            try
            {
                var created = await _googleSync.CreateManualCloudBackupAsync(account.Id);
                StatusMessage = Strings.Format(Strings.SyncUI_ManualBackupCreatedFormat, created.BackupId, created.RecordCount);
                await LoadManualCloudBackupsAsync();
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("PrivateVault", "CreateManualCloudBackupAsync", ex, account.Id.ToString("N"));
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UpdatePrivateVaultFailed, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            }
            finally
            {
                IsLoadingPrivateVaultConflicts = false;
            }
        });
    }

    [RelayCommand]
    public async Task PreviewManualCloudBackupRestoreAsync(ManualCloudBackupDisplayItem? item)
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || item is null || IsLoadingPrivateVaultConflicts)
            return;

        IsLoadingPrivateVaultConflicts = true;
        try
        {
            ManualCloudBackupPreview = await _googleSync.PreviewManualCloudBackupRestoreAsync(account.Id, item.Info.BackupId);
            IsManualCloudBackupPreviewOpen = true;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("PrivateVault", "PreviewManualCloudBackupRestoreAsync", ex, account.Id.ToString("N"));
            StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_LoadPrivateVaultAudit, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
        }
        finally
        {
            IsLoadingPrivateVaultConflicts = false;
        }
    }

    [RelayCommand]
    public void CancelManualCloudBackupPreview()
    {
        IsManualCloudBackupPreviewOpen = false;
        ManualCloudBackupPreview = null;
    }

    [RelayCommand]
    public Task ConfirmRestoreManualCloudBackupAsync()
    {
        var account = SelectedPrivateVaultAccount;
        var preview = ManualCloudBackupPreview;
        if (account is null || preview is null || IsLoadingPrivateVaultConflicts)
            return Task.CompletedTask;

        return _actionGate.TryRunAsync($"vault:restore-manual-cloud-backup:{account.Id:N}:{preview.Backup.BackupId}", async () =>
        {
            IsLoadingPrivateVaultConflicts = true;
            try
            {
                var result = await _googleSync.RestoreManualCloudBackupLocallyAsync(account.Id, preview.Backup.BackupId);
                IsManualCloudBackupPreviewOpen = false;
                ManualCloudBackupPreview = null;
                StatusMessage = Strings.Format(Strings.SyncUI_ManualBackupRestoredFormat, preview.Backup.BackupId, result.ImportedOrMerged);
                await RefreshSyncAuditIndicatorsAsync();
                await RefreshCurrentSectionAsync();
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("PrivateVault", "ConfirmRestoreManualCloudBackupAsync", ex, account.Id.ToString("N"));
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UpdatePrivateVaultFailed, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            }
            finally
            {
                IsLoadingPrivateVaultConflicts = false;
            }
        });
    }

    [RelayCommand]
    public void RequestDeleteManualCloudBackup(ManualCloudBackupDisplayItem? item)
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || item is null)
            return;

        var backupId = item.Info.BackupId;
        var body = Strings.Format(Strings.SyncUI_DeleteManualBackupBodyFormat, backupId);
        OpenConfirmActionModal(
            Strings.SyncUI_DeleteManualBackupTitle,
            body,
            [item.SummaryText],
            Strings.SyncUI_DeleteBackupButton,
            isDanger: true,
            async () =>
            {
                var deleted = await _googleSync.DeleteManualCloudBackupAsync(account.Id, backupId);
                if (deleted)
                {
                    if (ManualCloudBackupPreview?.Backup.BackupId == backupId)
                        CancelManualCloudBackupPreview();
                    StatusMessage = Strings.Format(Strings.SyncUI_ManualBackupDeletedFormat, backupId);
                    await LoadManualCloudBackupsAsync();
                }
            });
    }

    [RelayCommand]
    public Task SyncPrivateVaultNowAsync()
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || IsLoadingPrivateVaultConflicts)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"vault:private-sync:{account.Id:N}", async () =>
        {
            if (IsLoadingPrivateVaultConflicts)
                return;
            IsLoadingPrivateVaultConflicts = true;
            try
            {
                var res = await _googleSync.SyncPrivateVaultNowAsync(account.Id);
                StatusMessage = res.Notice ?? Strings.Format(Strings.VM_PrivateCopyUpdatedFormat, res.ImportedOrMerged);
                await LoadPrivateVaultConflictsAsync();
                await RefreshSyncAuditIndicatorsAsync();
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("PrivateVault", "SyncPrivateVaultNowAsync", ex, account.Id.ToString("N"));
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UpdatePrivateVaultFailed, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            }
            finally
            {
                IsLoadingPrivateVaultConflicts = false;
            }
        });
    }

    [RelayCommand]
    public void ShowSyncAuditTab()
    {
        ShowChangeHistoryTab = false;
        ShowTransferOperationsTab = false;
        ShowPrivateVaultConflictsTab = false;
    }

    [RelayCommand]
    public async Task ShowChangeHistoryTabAsync()
    {
        ShowChangeHistoryTab = true;
        ShowTransferOperationsTab = false;
        ShowPrivateVaultConflictsTab = false;
        await LoadChangeHistoryAsync();
    }

    [RelayCommand]
    public async Task ShowTransferOperationsTabAsync()
    {
        ShowChangeHistoryTab = false;
        ShowTransferOperationsTab = true;
        ShowPrivateVaultConflictsTab = false;
        await LoadTransferOperationsAsync();
    }

    [RelayCommand]
    public async Task ShowPrivateVaultConflictsTabAsync()
    {
        ShowChangeHistoryTab = false;
        ShowTransferOperationsTab = false;
        ShowPrivateVaultConflictsTab = true;
        if (ActiveOwnerContext.Kind == OwnerContextKind.Account && ActiveOwnerContext.AccountId is Guid activeId)
            SelectedPrivateVaultAccount = ConnectedAccounts.FirstOrDefault(account => account.Id == activeId);
        else if (SelectedPrivateVaultAccount is null)
            SelectedPrivateVaultAccount = ConnectedAccounts.FirstOrDefault();
        await LoadPrivateVaultConflictsAsync();
    }

    [RelayCommand]
    public async Task LoadPrivateVaultConflictsAsync()
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null)
        {
            PrivateVaultConflictMessage = Strings.VM_SelectGoogleAccountPrivateVault;
            PrivateVaultConflictChoices.Clear();
            OnPropertyChanged(nameof(CanResolvePrivateVaultConflicts));
            return;
        }
        if (!account.EnableMeridianDataBackup)
        {
            PrivateVaultConflictMessage = Strings.VM_PrivateCopyDisabledNotice;
            PrivateVaultConflictChoices.Clear();
            PrivateVaultConflictPreview = null;
            PrivateVaultConflictNotice = string.Empty;
            OnPropertyChanged(nameof(CanResolvePrivateVaultConflicts));
            return;
        }

        IsLoadingPrivateVaultConflicts = true;
        PrivateVaultConflictMessage = Strings.VM_ReadingPrivateCopyConflicts;
        try
        {
            PrivateVaultStatus = await _googleSync.GetPrivateVaultStatusAsync(account.Id);
            PrivateVaultConflictPreview = await _googleSync.GetPrivateVaultConflictPreviewAsync(account.Id);
            PrivateVaultConflictNotice = PrivateVaultConflictPreview.Notice ?? string.Empty;
            foreach (var choice in PrivateVaultConflictChoices)
                choice.PropertyChanged -= OnPrivateVaultConflictChoiceChanged;
            PrivateVaultConflictChoices.Clear();
            foreach (var record in PrivateVaultConflictPreview.Records)
            {
                var choice = new PrivateVaultRecordConflictChoice(record);
                choice.PropertyChanged += OnPrivateVaultConflictChoiceChanged;
                PrivateVaultConflictChoices.Add(choice);
            }
            if (!PrivateVaultConflictPreview.CanResolve && PrivateVaultConflictChoices.Any(choice => !choice.Record.DomainSyncEnabled))
                PrivateVaultConflictNotice = Strings.VM_DisabledDomainsResolveNotice;
            PrivateVaultConflictMessage = PrivateVaultConflictChoices.Count == 0
                ? Strings.VM_NoPrivateConflictChoiceNeeded
                : Strings.Format(Strings.VM_PrivateConflictsNeedChoiceFormat, PrivateVaultConflictChoices.Count);
            await LoadManualCloudBackupsAsync();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("PrivateVault", "LoadPrivateVaultConflictsAsync", ex, account.Id.ToString("N"));
            PrivateVaultConflictMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_LoadPrivateVaultAudit, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            PrivateVaultConflictChoices.Clear();
            PrivateVaultConflictNotice = string.Empty;
        }
        finally
        {
            IsLoadingPrivateVaultConflicts = false;
            OnPropertyChanged(nameof(CanResolvePrivateVaultConflicts));
        }
    }

    private void OnPrivateVaultConflictChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        OnPropertyChanged(nameof(CanResolvePrivateVaultConflicts));

    [RelayCommand]
    public Task ResolvePrivateVaultConflictsAsync()
    {
        if (!CanResolvePrivateVaultConflicts || SelectedPrivateVaultAccount is null)
            return Task.CompletedTask;
        var accountId = SelectedPrivateVaultAccount.Id;
        return _actionGate.TryRunAsync($"vault:private-resolve:{accountId:N}", async () =>
        {
            if (!CanResolvePrivateVaultConflicts)
                return;
            var selections = PrivateVaultConflictChoices.ToDictionary(
                choice => choice.Record.Key,
                choice => choice.SelectedVariant!.IsLocal ? PrivateVaultConstants.LocalVariantId : choice.SelectedVariant.HeadCommitId);
            IsLoadingPrivateVaultConflicts = true;
            try
            {
                var resolved = await _googleSync.ResolvePrivateVaultConflictsAsync(accountId, selections);
                PrivateVaultConflictMessage = Strings.Format(Strings.VM_PrivateResolutionSavedFormat, resolved);
                await LoadPrivateVaultConflictsAsync();
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("PrivateVault", "ResolvePrivateVaultConflictsAsync", ex, accountId.ToString("N"));
                await LoadPrivateVaultConflictsAsync();
                PrivateVaultConflictMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_SavePrivateVaultResolution, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            }
            finally
            {
                IsLoadingPrivateVaultConflicts = false;
            }
        });
    }

    [RelayCommand]
    public void CopySelectedChangeHistory()
    {
        if (SelectedChangeHistoryItem is not null)
            ChangeHistorySnapshotToCopy = SelectedChangeHistoryItem.SnapshotText;
    }

    [ObservableProperty] private string _changeHistorySnapshotToCopy = string.Empty;

    private async Task LoadChangeHistoryAsync()
    {
        if (_changeHistoryService is null || IsLocked)
            return;
        var entries = await _changeHistoryService.ListAsync(ActiveOwnerContext);
        ChangeHistoryItems.Clear();
        foreach (var entry in entries)
        {
            ChangeHistoryItems.Add(new ChangeHistoryDisplayItem(
                entry,
                OwnerLabelFor(entry.OwnerAccountId),
                entry.RecordKind switch
                {
                    TransferRecordKind.Contact => Strings.VM_KindContact,
                    TransferRecordKind.Event => Strings.VM_KindEvent,
                    TransferRecordKind.Task => Strings.Conv_AlertKindTask,
                    TransferRecordKind.Finance => Strings.Nav_Finance,
                    TransferRecordKind.Subscription => Strings.Conv_AlertKindSubscription,
                    TransferRecordKind.Note => Strings.VM_KindNote,
                    _ => entry.RecordKind.ToString()
                },
                FormatChangeHistoryLabel(entry),
                FormatHistorySnapshot(entry.SnapshotJson)));
        }
        ApplyChangeHistoryFilters();
    }

    private static string FormatChangeHistoryLabel(ChangeHistoryEntry entry)
    {
        var label = entry.ChangeKind switch
        {
            ChangeHistoryKind.Created => Strings.VM_ActionCreated,
            ChangeHistoryKind.Updated => Strings.VM_ActionUpdated,
            ChangeHistoryKind.Deleted => Strings.VM_ActionRemoved,
            ChangeHistoryKind.ConflictDiscarded => Strings.VM_ActionConflictDismissed,
            ChangeHistoryKind.Transfer => Strings.VM_ActionTransferred,
            _ => entry.ChangeKind.ToString()
        };
        return string.IsNullOrWhiteSpace(entry.ChangeOrigin) ? label : $"{label} · {entry.ChangeOrigin}";
    }

    private static string FormatHistorySnapshot(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException) { return json; }
    }

    private void ApplyChangeHistoryFilters()
    {
        var kind = ChangeHistoryKindFilter;
        var period = ChangeHistoryPeriodFilter;
        var action = ChangeHistoryActionFilter;
        var search = ChangeHistorySearchText.Trim();
        var nowLocal = _timeProvider.GetLocalNow();
        var todayStartUtc = new DateTimeOffset(nowLocal.Year, nowLocal.Month, nowLocal.Day, 0, 0, 0, nowLocal.Offset).ToUniversalTime();
        var cutoffUtc = period == Strings.Common_Today
            ? todayStartUtc
            : period == Strings.VM_FilterLast7Days
                ? nowLocal.AddDays(-7).ToUniversalTime()
                : DateTimeOffset.MinValue;
        var items = ChangeHistoryItems.Where(item =>
            (kind == Strings.Common_All_Masc || item.RecordLabel == kind) &&
            item.Entry.OccurredAtUtc >= cutoffUtc &&
            MatchesChangeHistoryAction(item.Entry.ChangeKind, action) &&
            (search.Length == 0 || item.SnapshotText.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             item.OwnerLabel.Contains(search, StringComparison.OrdinalIgnoreCase) || item.RecordLabel.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        FilteredChangeHistoryItems.Clear();
        foreach (var item in items)
            FilteredChangeHistoryItems.Add(item);
    }

    private static bool MatchesChangeHistoryAction(ChangeHistoryKind kind, string filter)
    {
        if (filter == Strings.VM_ActionCreated) return kind == ChangeHistoryKind.Created;
        if (filter == Strings.VM_ActionUpdated) return kind == ChangeHistoryKind.Updated;
        if (filter == Strings.VM_ActionRemoved) return kind == ChangeHistoryKind.Deleted;
        if (filter == Strings.VM_ActionConflictDismissed) return kind == ChangeHistoryKind.ConflictDiscarded;
        if (filter == Strings.VM_ActionTransferred) return kind == ChangeHistoryKind.Transfer;
        return true;
    }

    public ObservableCollection<ChangeHistoryDisplayItem> FilteredChangeHistoryItems { get; } = [];

    private async Task LoadTransferOperationsAsync()
    {
        if (_recordTransferService is null || IsLocked)
            return;
        using var db = _vaultSession.CreateDbContext();
        var query = db.RecordTransferOperations.AsNoTracking();
        query = ActiveOwnerContext.Kind switch
        {
            OwnerContextKind.Local => query.Where(item => item.SourceAccountId == null || item.DestinationAccountId == null),
            OwnerContextKind.Account when ActiveOwnerContext.AccountId.HasValue => query.Where(item => item.SourceAccountId == ActiveOwnerContext.AccountId || item.DestinationAccountId == ActiveOwnerContext.AccountId),
            OwnerContextKind.All => query,
            _ => query.Where(_ => false)
        };
        var operations = (await query.ToListAsync())
            .OrderByDescending(item => item.UpdatedAtUtc)
            .Take(250)
            .ToList();
        TransferOperationItems.Clear();
        PrivateVaultConflictChoices.Clear();
        PrivateVaultConflictPreview = null;
        PrivateVaultConflictNotice = string.Empty;
        PrivateVaultConflictMessage = string.Empty;
        foreach (var operation in operations)
        {
            var currentJson = string.Empty;
            if (operation.State is TransferOperationState.Deferred or TransferOperationState.ReadyToApply or TransferOperationState.Conflict or TransferOperationState.DestinationApplied)
            {
                try
                { currentJson = (await _recordTransferService.PreviewCancellationAsync(operation.Id)).CurrentRecordJson; }
                catch (InvalidOperationException) { }
            }
            TransferOperationItems.Add(new TransferOperationDisplayItem(
                operation,
                GetTransferRecordLabel(operation),
                OwnerLabelFor(operation.SourceAccountId),
                OwnerLabelFor(operation.DestinationAccountId),
                GetTransferStateLabel(operation.State),
                operation.LastError ?? (operation.State == TransferOperationState.Deferred ? Strings.VM_TransferStatusAwaitingOnline : operation.State == TransferOperationState.Completed ? Strings.VM_TransferStatusCompleted : Strings.VM_TransferStatusResumable),
                currentJson,
                operation.State is TransferOperationState.Deferred or TransferOperationState.ReadyToApply or TransferOperationState.Conflict or TransferOperationState.DestinationApplied,
                operation.State is TransferOperationState.Deferred or TransferOperationState.ReadyToApply or TransferOperationState.Conflict or TransferOperationState.DestinationApplied,
                currentJson.Length > 0));
        }
    }

    private static string GetTransferRecordLabel(RecordTransferOperation operation)
    {
        try
        {
            using var doc = JsonDocument.Parse(operation.SnapshotJson);
            foreach (var key in new[] { "title", "fullName", "description", "serviceName" })
                if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString() ?? operation.RecordId.ToString("N");
        }
        catch (JsonException) { }
        return $"{operation.RecordKind}: {operation.RecordId:N}";
    }

    private static string GetTransferStateLabel(TransferOperationState state) => state switch
    {
        TransferOperationState.Deferred => Strings.VM_TransferStatePending,
        TransferOperationState.ReadyToApply => Strings.VM_TransferStateReadyToApply,
        TransferOperationState.Validating => Strings.VM_TransferStateValidating,
        TransferOperationState.DestinationApplied => Strings.VM_TransferStateDestinationWritten,
        TransferOperationState.Conflict => Strings.VM_TransferStateNeedsReview,
        TransferOperationState.Completed => Strings.VM_TransferStateCompleted,
        TransferOperationState.Cancelled => Strings.Common_Cancelled,
        TransferOperationState.Failed => Strings.VM_TransferStateFailed,
        _ => state.ToString()
    };

    [RelayCommand]
    public Task ResumeTransferOperationAsync(TransferOperationDisplayItem? item)
    {
        if (item is null || _recordTransferService is null)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"transfer:resume:{item.Operation.Id:N}", async () =>
        {
            var result = await _recordTransferService.CompleteOnlineAsync(item.Operation.Id);
            if (result.NeedsUserChoice)
            {
                OpenConfirmActionModal(Strings.VM_PossibleDuplicateTitle, result.Message,
                    result.MatchingHints ?? [Strings.VM_PossibleDuplicateBody],
                    Strings.VM_PossibleDuplicateConfirm, true,
                    async () =>
                    {
                        var confirmed = await _recordTransferService.CompleteOnlineAsync(item.Operation.Id, proceedDespitePossibleDuplicate: true);
                        StatusMessage = confirmed.Message;
                        await LoadTransferOperationsAsync();
                        await RefreshCurrentSectionAsync();
                    });
                return;
            }
            StatusMessage = result.Message;
            await LoadTransferOperationsAsync();
            await RefreshCurrentSectionAsync();
        });
    }

    [RelayCommand]
    public Task RequestCancelTransferOperation(TransferOperationDisplayItem? item)
    {
        if (item is null || _recordTransferService is null)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"transfer:cancel-preview:{item.Operation.Id:N}", async () =>
        {
            TransferCancellationPreview preview;
            try
            {
                preview = await _recordTransferService.PreviewCancellationAsync(item.Operation.Id);
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("Transfer", "PreviewCancellationAsync", ex, item.Operation.Id.ToString("N"));
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_TransferFailedAuditPreserved, Strings.Error_Cancelled);
                return;
            }
            var cancelDiffText = preview.LocalEditsWouldBeDiscarded
                ? Strings.Format(Strings.VM_TransferCancelPreviewFormat, Environment.NewLine, preview.OriginalSnapshotJson, preview.CurrentRecordJson)
                : preview.CurrentRecordJson;
            OpenConfirmActionModal(Strings.VM_CancelTransferTitle,
                Strings.Format(Strings.VM_CancelTransferBodyFormat, item.RecordLabel, item.SourceOwnerLabel, item.DestinationOwnerLabel),
                [Strings.VM_CancelTransferTip, item.StatusText],
                Strings.VM_CancelTransferConfirm, true,
                async () =>
                {
                    var result = await _recordTransferService.CancelAsync(item.Operation.Id, discardEditedDestinationData: true,
                        expectedPreviewFingerprint: preview.Fingerprint);
                    StatusMessage = result.Message;
                    await LoadTransferOperationsAsync();
                    await RefreshCurrentSectionAsync();
                },
                copyDiffText: cancelDiffText);
        });
    }

    [RelayCommand]
    public void CopyTransferOperationCurrentData(TransferOperationDisplayItem? item)
    {
        if (item is not null)
            ChangeHistorySnapshotToCopy = item.CurrentRecordJson;
    }

    // Schedule & Tasks (Google Calendar style + Tasks Tab)
    [ObservableProperty] private bool _showTasksTabInSchedule;
    [ObservableProperty] private string _tasksFilterMode = "Pending";
    [ObservableProperty] private string _selectedTaskListFilter = Strings.Common_All_Fem;
    [ObservableProperty] private int _calendarDisplayYear;
    [ObservableProperty] private int _calendarDisplayMonth;
    [ObservableProperty] private string _calendarMonthTitle = string.Empty;
    [ObservableProperty] private DateOnly _selectedCalendarDate;
    [ObservableProperty] private string _selectedCalendarDateLabel = string.Empty;
    [ObservableProperty] private TodoTask? _selectedTask;
    [ObservableProperty] private string _selectedTaskTitleDraft = string.Empty;
    [ObservableProperty] private string _selectedTaskNotesDraft = string.Empty;
    [ObservableProperty] private string _selectedTaskDueDateText = string.Empty;
    [ObservableProperty] private bool _selectedTaskHasChanges;
    public bool CanSaveSelectedTask => SelectedTask is not null && SelectedTaskHasChanges;
    [ObservableProperty] private ScheduleEvent? _selectedEvent;
    [ObservableProperty] private CalendarSource? _modalCalendarSource;
    [ObservableProperty] private TaskListSource? _modalTaskListSource;
    public ObservableCollection<ScheduleEvent> EventsList { get; } = [];
    public ObservableCollection<CalendarSource> CalendarSources { get; } = [];
    public ObservableCollection<TaskListSource> TaskListSources { get; } = [];
    public ObservableCollection<CalendarSource> ModalCalendarSources { get; } = [];
    public ObservableCollection<TaskListSource> ModalTaskListSources { get; } = [];
    public ObservableCollection<CalendarFilterChoice> CalendarFilterChoices { get; } = [];
    public bool ShowCalendarFilters => CalendarFilterChoices.Count > 1;
    public ObservableCollection<ScheduleEvent> SelectedDayEvents { get; } = [];
    public ObservableCollection<CalendarDayCell> CalendarDays { get; } = [];
    public ObservableCollection<TodoTask> TasksList { get; } = [];
    public ObservableCollection<TodoTask> FilteredTasksList { get; } = [];
    public ObservableCollection<string> TaskListNames { get; } = [Strings.Core_MyTasks, Strings.Form_LabelWork, Strings.Form_LabelPersonal, Strings.Form_LabelProjects];
    public ObservableCollection<string> TaskListFilterOptions { get; } = [Strings.Common_All_Fem, Strings.Core_MyTasks];

    // Finance (delegated to child FinanceViewModel)
    public int SelectedFinanceYear
    {
        get => Finance.SelectedYear;
        set => Finance.SelectedYear = value;
    }
    public int SelectedFinanceMonth
    {
        get => Finance.SelectedMonth;
        set => Finance.SelectedMonth = value;
    }
    public bool IncludeExpectedIncomes
    {
        get => Finance.IncludeExpectedIncomes;
        set => Finance.IncludeExpectedIncomes = value;
    }
    public string ExpectedIncomesToggleLabel => Finance.ExpectedIncomesToggleLabel;
    public string FinanceSearch
    {
        get => Finance.Search;
        set => Finance.Search = value;
    }
    public string AvailableBalanceDisplay => Finance.AvailableBalanceDisplay;
    public string OverdueDisplay => Finance.OverdueDisplay;
    public string ExpectedIncomeDisplay => Finance.ExpectedIncomeDisplay;
    public string ObligationsDisplay => Finance.ObligationsDisplay;
    public string ProjectedEndDisplay => Finance.ProjectedEndDisplay;
    public string FinanceLowestBalanceDisplay => Finance.LowestBalanceDisplay;
    public string FinanceCoverageSummary => Finance.CoverageSummary;
    public bool HasFinanceActivityInMonth => Finance.HasActivityInMonth;
    public bool HasInsufficiencyWarning => Finance.HasInsufficiencyWarning;
    public string InsufficiencyWarning => Finance.InsufficiencyWarning;
    public string PurchasePreviewText
    {
        get => Finance.PurchasePreviewText;
        set => Finance.PurchasePreviewText = value;
    }
    public string CyclePreviewText
    {
        get => Finance.CyclePreviewText;
        set => Finance.CyclePreviewText = value;
    }
    public ObservableCollection<AccountGroupSummary> FinanceGroups => Finance.Groups;
    public ObservableCollection<PaymentAccount> PaymentAccounts => Finance.PaymentAccounts;
    public ObservableCollection<FinanceCashFlowDayBar> FinanceDailyBars => Finance.DailyBars;
    public ObservableCollection<PaymentAccount> ModalPurchaseAccounts { get; } = [];

    // Subscriptions & Notes
    [ObservableProperty] private string _subscriptionsSelfTotalDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private int _subscriptionsSelfCount;
    [ObservableProperty] private int _subscriptionsThirdPartyCount;
    [ObservableProperty] private SubscriptionItem? _selectedSubscription;
    public ObservableCollection<SubscriptionItem> SubscriptionsList { get; } = [];
    public ObservableCollection<NoteGroup> NoteGroups { get; } = [];
    public ObservableCollection<NoteGroup> ModalNoteGroups { get; } = [];
    public ObservableCollection<NoteGroup> InlineNoteEditorGroups { get; } = [];
    public ObservableCollection<NoteItem> NotesList { get; } = [];
    [ObservableProperty] private NoteItem? _selectedNote;
    [ObservableProperty] private string _selectedNoteTitleDraft = string.Empty;
    [ObservableProperty] private string _selectedNoteBodyDraft = string.Empty;
    [ObservableProperty] private bool _selectedNoteHasChanges;
    public bool CanSaveSelectedNote => SelectedNote is not null && SelectedNoteHasChanges;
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
    public bool HasUsableGoogleCredential => HasPendingGoogleOAuthDraft
        ? !string.IsNullOrWhiteSpace(_pendingGoogleOAuthClientId)
        : IsGoogleOAuthConfigured;

    public bool CanStartGoogleConnection => HasUsableGoogleCredential &&
        (ConnectGoogleScopeContacts || ConnectGoogleScopeCalendar || ConnectGoogleScopeTasks);

    public string GoogleConnectionHint => !HasUsableGoogleCredential
        ? Strings.Mod_ClientIdRequiredBeforeConnect
        : CanStartGoogleConnection ? GoogleOAuthStatusText : Strings.Mod_SelectOneServiceBeforeConnect;

    [ObservableProperty] private bool _hasPendingGoogleOAuthDraft;
    [ObservableProperty] private bool _isGoogleOAuthDraftFromJson;
    [ObservableProperty] private string _googleOAuthDraftSummaryText = string.Empty;
    [ObservableProperty] private bool _isGoogleOAuthConfigured;
    [ObservableProperty] private bool _isGoogleOAuthPanelExpanded;
    [ObservableProperty] private string _googleOAuthStatusText = Strings.VM_OAuthPending;
    [NotifyPropertyChangedFor(nameof(CanStartGoogleConnection), nameof(GoogleConnectionHint))]
    [ObservableProperty] private bool _connectGoogleScopeContacts = true;
    [NotifyPropertyChangedFor(nameof(CanStartGoogleConnection), nameof(GoogleConnectionHint))]
    [ObservableProperty] private bool _connectGoogleScopeCalendar = true;
    [NotifyPropertyChangedFor(nameof(CanStartGoogleConnection), nameof(GoogleConnectionHint))]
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
    partial void OnSelectedCreationOwnerChoiceChanged(OwnerChoice? value)
    {
        if (ActiveModal is ActiveModalKind.TaskForm or ActiveModalKind.EventForm or ActiveModalKind.NoteForm or ActiveModalKind.PurchaseForm)
            RefreshModalSourceChoices(value?.AccountId);
    }
    private HashSet<Guid> _pendingTransferRecordIds = [];
    public IReadOnlySet<Guid> PendingTransferRecordIds => _pendingTransferRecordIds;
    [ObservableProperty] private bool _hasNoAvailableOwnerContext;
    [ObservableProperty] private string _ownerContextLabel = Strings.Common_Local;
    [ObservableProperty] private bool _showModalOwnerSelector;
    [ObservableProperty] private bool _showModalOwnerBadge;
    [ObservableProperty] private string _modalOwnerLabel = string.Empty;
    [ObservableProperty] private bool _modalHasChanges;
    [ObservableProperty] private string _saveConfirmTitle = Strings.Modal_ConfirmPersonSaveTitle;
    [ObservableProperty] private string _saveConfirmPrimaryText = Strings.Common_Yes;
    private string _modalDraftBaseline = string.Empty;
    private string _selectedTaskBaseline = string.Empty;
    private string _selectedNoteBaseline = string.Empty;
    private bool _syncingInlineDrafts;
    private bool _bypassInlineUnsavedGuard;
    private bool _discardModalOnConfirm;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CanSaveModal))][NotifyPropertyChangedFor(nameof(IsNotSubmittingModal))] private bool _isSubmittingModal;
    private Guid _modalSubmissionToken;
    private readonly HashSet<object> _observedModalDraftObjects = [];
    public bool IsNotSubmittingModal => !IsSubmittingModal;
    public bool CanSaveModal => !IsSubmittingModal && (!IsModalEditing || ModalHasChanges) &&
        (ActiveModal != ActiveModalKind.TransferOwner || !TransferNeedsDuplicateConfirmation || TransferProceedDespiteDuplicates);
    public bool IsModalEditing => ActiveModal switch
    {
        ActiveModalKind.PersonForm => _modalPersonEditId.HasValue,
        ActiveModalKind.TaskForm => _modalTaskEditId.HasValue,
        ActiveModalKind.EventForm => _modalEventEditId.HasValue,
        ActiveModalKind.SubscriptionForm => _modalSubEditId.HasValue,
        _ => false
    };
    public bool IsAllOwnerContext => _contextService?.CurrentContext.Kind == OwnerContextKind.All;
    public bool ShowOwnerBadges => IsAllOwnerContext;
    public bool ShowOwnerFilters => IsAllOwnerContext && OwnerFilterChoices.Count > 1;
    public bool HasActiveOwnerFilters => ShowOwnerFilters && OwnerFilterChoices.Any(x => x.IsSelected);
    public IReadOnlyList<OwnerFilterChoice> SelectedOwnerFilterChoices => OwnerFilterChoices.Where(x => x.IsSelected).ToList();
    public bool CanCreateRecords => !HasNoAvailableOwnerContext && !IsLocked;
    public bool CanNavigateWorkspace => !HasNoAvailableOwnerContext && !IsLocked;
    public bool CanTransferSelectedRecord => !IsLocked && _recordTransferService is not null &&
        (SelectedPerson is not null || SelectedTask is not null || SelectedEvent is not null || SelectedSubscription is not null || SelectedNote is not null);
    private bool _isRefreshingOwnerChoices;
    private bool _persistedAllowLocalContext = true;

    partial void OnSelectedContextChoiceChanged(OwnerChoice? value)
    {
        if (!_isRefreshingOwnerChoices && value is not null)
            _ = SetOwnerContextAsync(value);
    }

    partial void OnHasNoAvailableOwnerContextChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCreateRecords));
        OnPropertyChanged(nameof(CanNavigateWorkspace));
    }

    public async Task RefreshOwnerContextsAsync(CancellationToken cancellationToken = default)
    {
        if (_contextService is null)
        {
            using (var localDb = _vaultSession.CreateDbContext())
            {
                var localCalendar = await localDb.CalendarSources.FirstOrDefaultAsync(source => source.ConnectedAccountId == null && source.IsDefault);
                if (localCalendar is null && !await localDb.CalendarSources.AnyAsync(source => source.ConnectedAccountId == null))
                    localDb.CalendarSources.Add(new CalendarSource
                    {
                        ConnectedAccountId = null,
                        ExternalCalendarId = $"local:{Guid.NewGuid():N}",
                        Name = "Pessoal",
                        ColorHex = "#2563EB",
                        IsDefault = true,
                        IsPrimary = true,
                        AccessRole = "owner"
                    });

                var localTaskLists = await localDb.TaskListSources.Where(source => source.ConnectedAccountId == null)
                    .ToListAsync(cancellationToken);
                foreach (var name in new[] { Strings.Core_MyTasks, Strings.Form_LabelWork, Strings.Form_LabelPersonal, Strings.Form_LabelProjects })
                {
                    if (localTaskLists.Any(source => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    localDb.TaskListSources.Add(new TaskListSource
                    {
                        ConnectedAccountId = null,
                        ExternalTaskListId = $"local:{Guid.NewGuid():N}",
                        Name = name,
                        IsDefault = string.Equals(name, Strings.Core_MyTasks, StringComparison.OrdinalIgnoreCase)
                    });
                }
                await localDb.SaveChangesAsync(cancellationToken);
                CalendarSources.Clear();
                foreach (var source in await localDb.CalendarSources.AsNoTracking().OrderBy(source => source.Name).ToListAsync(cancellationToken))
                    CalendarSources.Add(source);
                TaskListSources.Clear();
                foreach (var source in await localDb.TaskListSources.AsNoTracking().OrderBy(source => source.Name).ToListAsync(cancellationToken))
                    TaskListSources.Add(source);
            }

            _isRefreshingOwnerChoices = true;
            ContextChoices.Clear();
            ContextChoices.Add(new OwnerChoice(OwnerContext.Local, Strings.Common_Local));
            AvailableOwnerChoices.Clear();
            AvailableOwnerChoices.Add(new OwnerChoice(OwnerContext.Local, Strings.Common_Local));
            SelectedDefaultOwnerChoice = AvailableOwnerChoices[0];
            SelectedCreationOwnerChoice = AvailableOwnerChoices[0];
            SelectedContextChoice = AvailableOwnerChoices[0];
            HasNoAvailableOwnerContext = false;
            OwnerContextLabel = Strings.Common_Local;
            _isRefreshingOwnerChoices = false;
            return;
        }

        await _contextService.InitializeAsync(cancellationToken);
        var available = await _contextService.GetAvailableContextsAsync(cancellationToken);
        using var db = _vaultSession.CreateDbContext();
        if (Settings.AllowLocalContext)
        {
            var localCalendar = await db.CalendarSources.FirstOrDefaultAsync(source => source.ConnectedAccountId == null && source.IsDefault);
            if (localCalendar is null && !await db.CalendarSources.AnyAsync(source => source.ConnectedAccountId == null))
            {
                localCalendar = new CalendarSource { ConnectedAccountId = null, ExternalCalendarId = $"local:{Guid.NewGuid():N}", Name = Strings.Form_LabelPersonal, ColorHex = "#2563EB", IsDefault = true, IsPrimary = true, AccessRole = "owner" };
                db.CalendarSources.Add(localCalendar);
            }
            var localTaskLists = await db.TaskListSources.Where(source => source.ConnectedAccountId == null)
                .ToListAsync(cancellationToken);
            foreach (var name in new[] { Strings.Core_MyTasks, Strings.Form_LabelWork, Strings.Form_LabelPersonal, Strings.Form_LabelProjects })
            {
                if (localTaskLists.Any(source => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                db.TaskListSources.Add(new TaskListSource
                {
                    ConnectedAccountId = null,
                    ExternalTaskListId = $"local:{Guid.NewGuid():N}",
                    Name = name,
                    IsDefault = string.Equals(name, Strings.Core_MyTasks, StringComparison.OrdinalIgnoreCase)
                });
            }
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync();
        }
        var allCalendars = await db.CalendarSources.AsNoTracking().OrderBy(source => source.Name).ToListAsync();
        var allTaskLists = await db.TaskListSources.AsNoTracking().OrderBy(source => source.Name).ToListAsync();
        CalendarSources.Clear();
        foreach (var source in allCalendars)
            CalendarSources.Add(source);
        TaskListSources.Clear();
        foreach (var source in allTaskLists)
            TaskListSources.Add(source);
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
        if (SelectedPrivateVaultAccount is not null)
            SelectedPrivateVaultAccount = ConnectedAccounts.FirstOrDefault(account => account.Id == SelectedPrivateVaultAccount.Id);
        _isRefreshingOwnerChoices = true;
        ContextChoices.Clear();
        if (available.Any(c => c.Kind == OwnerContextKind.Local))
            ContextChoices.Add(new OwnerChoice(OwnerContext.Local, Strings.Common_Local));
        foreach (var account in accounts)
            ContextChoices.Add(new OwnerChoice(OwnerContext.ForAccount(account.Id), GetAccountOwnerLabel(account)));
        if (available.Any(c => c.Kind == OwnerContextKind.All))
            ContextChoices.Add(new OwnerChoice(available.First(c => c.Kind == OwnerContextKind.All), Strings.Common_All_Masc));

        HasNoAvailableOwnerContext = _contextService.CurrentContext.Kind == OwnerContextKind.Unavailable;
        var current = _contextService.CurrentContext;
        SelectedContextChoice = ContextChoices.FirstOrDefault(c => c.Context.Kind == current.Kind && c.Context.AccountId == current.AccountId)
            ?? (current.Kind == OwnerContextKind.All ? ContextChoices.LastOrDefault(c => c.IsAll) : null);
        OwnerContextLabel = SelectedContextChoice?.Label ?? Strings.VM_NoAccountAvailable;

        AvailableOwnerChoices.Clear();
        if (Settings.AllowLocalContext)
            AvailableOwnerChoices.Add(new OwnerChoice(OwnerContext.Local, Strings.Common_Local));
        foreach (var account in accounts)
            AvailableOwnerChoices.Add(new OwnerChoice(OwnerContext.ForAccount(account.Id), GetAccountOwnerLabel(account)));
        SelectedDefaultOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.AccountId == Settings.DefaultOwnerAccountId && !c.IsAll);
        SelectedCreationOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.AccountId == Settings.DefaultOwnerAccountId && !c.IsAll);
        if (SelectedCreationOwnerChoice is null && Settings.AllowLocalContext)
            SelectedCreationOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.Context.Kind == OwnerContextKind.Local);

        RebuildOwnerFilterChoices(accounts, available);
        OnPropertyChanged(nameof(IsAllOwnerContext));
        OnPropertyChanged(nameof(ShowOwnerBadges));
        Finance.NotifyShellBindingsChanged();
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
        foreach (var choice in OwnerFilterChoices)
            choice.PropertyChanged -= OnOwnerFilterChanged;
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
        if (e.PropertyName == nameof(OwnerFilterChoice.IsSelected))
        {
            OnPropertyChanged(nameof(HasActiveOwnerFilters));
            OnPropertyChanged(nameof(SelectedOwnerFilterChoices));
            if (CurrentSection is not (AppSection.Settings or AppSection.About))
                _ = RefreshCurrentSectionAsync();
        }
    }

    [RelayCommand]
    public void ClearOwnerFilters()
    {
        ResetOwnerFilters();
        _ = RefreshCurrentSectionAsync();
    }

    [RelayCommand]
    public void RemoveOwnerFilter(OwnerFilterChoice? choice)
    {
        if (choice is not null)
            choice.IsSelected = false;
    }

    [RelayCommand]
    public Task EnableLocalContextRecoveryAsync()
    {
        if (_contextService is null || IsLocked)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync("vault:enable-local-context", async () =>
        {
            try
            {
                await _contextService.SetLocalEnabledAsync(true);
                _persistedAllowLocalContext = true;
                Settings.AllowLocalContext = true;
                await RefreshOwnerContextsAsync();
                await LoadSettingsAsync();
                HasNoAvailableOwnerContext = _contextService.CurrentContext.Kind == OwnerContextKind.Unavailable;
                if (!HasNoAvailableOwnerContext)
                    StatusMessage = Strings.VM_LocalAccountReenabled;
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("Context", "ReenableLocalContext", ex);
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
            }
        });
    }

    public async Task SetOwnerContextAsync(OwnerChoice choice)
    {
        if (_contextService is null || IsLocked)
            return;
        if (TryGuardInlineUnsavedChanges(() => SetOwnerContextAsync(choice)))
            return;
        try
        {
            await _contextService.SetCurrentAsync(choice.Context);
            HasNoAvailableOwnerContext = false;
            OwnerContextLabel = choice.Label;
            ResetOwnerFilters();
            ClearCalendarFilterChoices();
            await RefreshCurrentSectionAsync();
            OnPropertyChanged(nameof(IsAllOwnerContext));
            OnPropertyChanged(nameof(ShowOwnerBadges));
            OnPropertyChanged(nameof(ShowOwnerFilters));
            OnPropertyChanged(nameof(HasActiveOwnerFilters));
            OnPropertyChanged(nameof(SelectedOwnerFilterChoices));
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("Context", "SetOwnerContextAsync", ex);
            StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
        }
    }

    private OwnerContext ActiveOwnerContext => _contextService?.CurrentContext ?? OwnerContext.Local;

    private IEnumerable<T> ApplyTemporaryOwnerFilter<T>(IEnumerable<T> records) where T : IOwnedRecord
    {
        return ApplyTemporaryOwnerFilter(records, item => item.OwnerAccountId);
    }

    private IEnumerable<T> ApplyTemporaryOwnerFilter<T>(IEnumerable<T> records, Func<T, Guid?> getOwner)
    {
        var selected = OwnerFilterChoices.Where(x => x.IsSelected).Select(x => x.AccountId).ToHashSet();
        if (ActiveOwnerContext.Kind != OwnerContextKind.All || selected.Count == 0)
            return records;
        return records.Where(record => selected.Contains(getOwner(record)));
    }

    private IQueryable<T> InActiveContext<T>(IQueryable<T> query) where T : IOwnedRecord => query.InContext(ActiveOwnerContext);

    private void ResetOwnerFilters()
    {
        foreach (var filter in OwnerFilterChoices)
            filter.IsSelected = false;
    }

    private void ResetCreationOwnerToDefault()
    {
        SelectedCreationOwnerChoice = AvailableOwnerChoices.FirstOrDefault(c => c.AccountId == Settings.DefaultOwnerAccountId && !c.IsAll)
            ?? AvailableOwnerChoices.FirstOrDefault(c => c.Context.Kind == OwnerContextKind.Local);
    }

    private async Task<Guid?> ResolveNewRecordOwnerAsync(CancellationToken cancellationToken = default) =>
        _contextService is null ? null : await _contextService.GetCreationOwnerAsync(SelectedCreationOwnerChoice?.Selection, cancellationToken);
    public ObservableCollection<Person> MutedPeople { get; } = [];
    [ObservableProperty] private VaultSettings _settings = new();

    public string ThirdPartyNoticesText => Strings.VM_AboutThirdPartyNotices;

    public ObservableCollection<VaultSchemaHistoryDisplayItem> VaultSchemaHistoryEntries { get; } = [];
    [ObservableProperty] private bool _isSyncBlockedByCompatibility;
    [ObservableProperty] private string? _syncCompatibilityWarningText;
    [ObservableProperty] private bool _isSwitchingVault;

    public async Task<Result> CreateVaultAsync(string password, string confirmPassword, Argon2Parameters? kdf = null)
    {
        if (password != confirmPassword)
        {
            StatusMessage = Strings.VM_PasswordsDoNotMatch;
            return Result.Fail(StatusMessage);
        }

        if (!VaultPaths.TryNormalizeVaultDisplayName(Gate.VaultNameInput, out var chosenName))
        {
            StatusMessage = Strings.Vault_InvalidName;
            return Result.Fail(Strings.Vault_InvalidName);
        }

        var res = await _vaultSession.CreateVaultAsync(
            password,
            chosenName,
            kdf,
            Gate.SelectedLanguageCode,
            Gate.SelectedCurrencyCode,
            Gate.SelectedPhoneCountryCode);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return Result.Fail(res.ErrorMessage ?? Strings.Vault_CreateFailed);
        }

        VaultExists = true;
        VaultDirectoryDisplay = _vaultSession.Paths.VaultFilePath;
        VaultFolderName = _vaultSession.Paths.GetFolderLabel();
        RefreshVaultIdentityDisplay();
        Gate.RefreshPathDisplay();
        Gate.SaveCurrentVaultSelection();
        await RefreshOwnerContextsAsync();
        PendingRecoveryKey = res.Value ?? string.Empty;
        HasConfirmedRecoverySaved = false;
        AwaitingRecoveryConfirmation = true;
        IsLocked = true;
        StatusMessage = Strings.VM_VaultCreatedSaveKey;
        return Result.Ok();
    }

    public string BuildRecoverySheetText()
    {
        if (string.IsNullOrWhiteSpace(PendingRecoveryKey))
            return string.Empty;

        var vaultId = string.IsNullOrWhiteSpace(VaultIdDisplay)
            ? (_vaultSession.CurrentMetadata?.VaultId.ToString("D") ?? string.Empty)
            : VaultIdDisplay;

        return string.Join(
            Environment.NewLine,
            Strings.Login_RecoverySheetHeader,
            $"{Strings.Login_RecoverySheetVaultIdLabel}: {vaultId}",
            $"{Strings.Login_RecoverySheetKeyLabel}: {PendingRecoveryKey}",
            string.Empty,
            Strings.Login_RecoverySheetWarning);
    }

    public async Task<Result> SaveRecoverySheetToFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var content = BuildRecoverySheetText();
        var vaultId = string.IsNullOrWhiteSpace(VaultIdDisplay)
            ? (_vaultSession.CurrentMetadata?.VaultId.ToString("D") ?? string.Empty)
            : VaultIdDisplay;
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(vaultId) || string.IsNullOrWhiteSpace(PendingRecoveryKey))
        {
            StatusMessage = Strings.Login_RecoverySheetSaveFailed;
            return Result.Fail(Strings.Login_RecoverySheetSaveFailed);
        }

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var bytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content + Environment.NewLine);
            await using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(bytes, cancellationToken);
                await fs.FlushAsync(cancellationToken);
                fs.Flush(flushToDisk: true);
            }

            var verifiedText = await File.ReadAllTextAsync(fullPath, System.Text.Encoding.UTF8, cancellationToken);
            if (!verifiedText.Contains(vaultId, StringComparison.OrdinalIgnoreCase) ||
                !verifiedText.Contains(PendingRecoveryKey, StringComparison.Ordinal))
            {
                StatusMessage = Strings.Login_RecoverySheetSaveFailed;
                return Result.Fail(Strings.Login_RecoverySheetSaveFailed);
            }

            StatusMessage = Strings.Format(Strings.Login_RecoverySheetSavedFormat, fullPath);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(MainViewModel), "SaveRecoverySheetToFileAsync", ex);
            StatusMessage = Strings.Login_RecoverySheetSaveFailed;
            return Result.Fail(Strings.Login_RecoverySheetSaveFailed);
        }
    }

    [RelayCommand]
    public async Task ConfirmRecoveryKeySavedAsync()
    {
        if (!HasConfirmedRecoverySaved)
        {
            StatusMessage = Strings.VM_ConfirmRecoverySavedWarning;
            return;
        }

        PendingRecoveryKey = string.Empty;
        AwaitingRecoveryConfirmation = false;
        Gate.SaveCurrentVaultSelection();
        IsLocked = false;
        RecoveryKeyBanner = null;
        await RefreshOwnerContextsAsync();
        StatusMessage = Strings.VM_Welcome;
        await RefreshCurrentSectionAsync();
    }

    public async Task<Result> UnlockVaultAsync(string password)
    {
        var res = await Gate.TryUnlockOrPrepareUpgradeAsync(password);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return res;
        }

        return Result.Ok();
    }

    private async Task HandleGateVaultUnlockedAsync()
    {
        IsLocked = false;
        IsLoginVaultPathRevealed = false;
        VaultExists = _vaultSession.Paths.VaultExists();
        VaultDirectoryDisplay = _vaultSession.Paths.VaultFilePath;
        VaultFolderName = _vaultSession.Paths.GetFolderLabel();
        RefreshVaultIdentityDisplay();

        if (_vaultSession is VaultSessionService concrete &&
            (Gate.HasUserOverriddenLanguage || Gate.HasUserOverriddenCurrency || Gate.HasUserOverriddenCountry))
        {
            concrete.UpdateHeaderPublicPreferences(
                uiLanguage: Gate.HasUserOverriddenLanguage ? Gate.SelectedLanguageCode : null,
                currencyCode: Gate.HasUserOverriddenCurrency ? Gate.SelectedCurrencyCode : null,
                defaultPhoneCountryCode: Gate.HasUserOverriddenCountry ? Gate.SelectedPhoneCountryCode : null);

            if (Gate.HasUserOverriddenLanguage)
            {
                using var db = _vaultSession.CreateDbContext();
                var settings = await db.Settings.FirstOrDefaultAsync();
                if (settings is not null && !string.Equals(settings.UiLanguage, Gate.SelectedLanguageCode, StringComparison.OrdinalIgnoreCase))
                {
                    settings.UiLanguage = Gate.SelectedLanguageCode;
                    await db.SaveChangesAsync();
                }
            }
        }

        StatusMessage = Strings.VM_WelcomeBack;
        await RefreshOwnerContextsAsync();
        await RefreshCurrentSectionAsync();
        _ = RefreshRemoteCompatibilityInBackgroundAsync();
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
        IsLoginVaultPathRevealed = false;
        Gate.RefreshPathDisplay();
        StatusMessage = Strings.VM_PasswordResetWithRecovery;
        await RefreshOwnerContextsAsync();
        await RefreshCurrentSectionAsync();
        _ = RefreshRemoteCompatibilityInBackgroundAsync();
        return Result.Ok();
    }

    private async Task RefreshRemoteCompatibilityInBackgroundAsync()
    {
        if (_remoteAccountFacade is null || IsLocked || !_vaultSession.IsVaultOpened)
            return;

        var sessionGeneration = _vaultSession.SessionGeneration;
        try
        {
            var results = await _remoteAccountFacade.CheckAllConnectedAccountsAsync();
            if (_vaultSession.SessionGeneration != sessionGeneration || IsLocked)
                return;

            var blocking = results.FirstOrDefault(kv =>
                kv.Value.Status is SyncHealthStatus.RequiresAppUpdate or SyncHealthStatus.RemoteSchemaNewer);

            if (blocking.Value is not null)
            {
                IsSyncBlockedByCompatibility = true;
                SyncCompatibilityWarningText = blocking.Value.Message ?? Strings.GoogleCompat_RequiresAppUpdate;
                return;
            }

            IsSyncBlockedByCompatibility = false;
            SyncCompatibilityWarningText = null;
        }
        catch
        {
            // Offline or transient probe errors must never disrupt local vault work
        }
    }

    [RelayCommand]
    public void RequestLock()
    {
        if (!IsLocked && HasPendingGoogleOAuthDraft)
        {
            OpenConfirmActionModal(
                Strings.VM_DiscardOAuthDraftTitle,
                Strings.VM_DiscardOAuthDraftOnLockBody,
                [
                    Strings.VM_DiscardOAuthDraftBullet1,
                    Strings.VM_DiscardOAuthDraftBullet2Lock
                ],
                Strings.VM_DiscardAndLock,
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
        ClearSensitiveWorkspaceState();
        StatusMessage = Strings.VM_InterfaceLocked;
    }

    public async Task CloseAndSwitchVaultAsync(
        bool discardPendingGoogleOAuthDraft = false,
        CancellationToken cancellationToken = default)
    {
        if (!_vaultSession.IsVaultOpened)
            return;
        if (ModalHasChanges)
        {
            StatusMessage = Strings.VM_DiscardUnsavedBeforeClose;
            return;
        }
        if (TryGuardInlineUnsavedChanges(() => CloseAndSwitchVaultAsync(discardPendingGoogleOAuthDraft, cancellationToken)))
            return;
        if (HasPendingGoogleOAuthDraft && !discardPendingGoogleOAuthDraft)
        {
            StatusMessage = Strings.VM_DiscardOAuthDraftOnLockBody;
            return;
        }

        IsSwitchingVault = true;
        IsLocked = true;
        Gate.GateStatusMessage = Strings.Gate_SwitchingVault;
        try
        {
            if (discardPendingGoogleOAuthDraft)
                DiscardPendingGoogleOAuthDraft();
            await _vaultSession.CloseVaultAsync(cancellationToken);
            _contextService?.ResetForVaultSwitch();
            ClearSensitiveWorkspaceState();
            Gate.GateStatusMessage = Strings.Gate_ClosedForSwitch;
            StatusMessage = Strings.Gate_ClosedForSwitch;
        }
        catch (Exception ex)
        {
            IsLocked = false;
            Gate.GateStatusMessage = ErrorSanitizer.ToUserSafeMessage(
                ex,
                Strings.Error_DockOperationFailed,
                Strings.Error_Cancelled);
            StatusMessage = Gate.GateStatusMessage;
        }
        finally
        {
            IsSwitchingVault = false;
        }
    }

    private void ClearSensitiveWorkspaceState()
    {
        IsLocked = true;
        CloseModal();
        TodayBirthdays.Clear();
        TodayPeriodBirthdays.Clear();
        TodayItems.Clear();
        WeekItems.Clear();
        TodayPeriodItems.Clear();
        PeopleFilterMode = "All";
        _allPeopleCache.Clear();
        PeopleList.Clear();
        PendingImportEvaluations.Clear();
        Finance.ClearSensitiveState();
        EventsList.Clear();
        CalendarSources.Clear();
        TaskListSources.Clear();
        ModalCalendarSources.Clear();
        ModalTaskListSources.Clear();
        CalendarFilterChoices.Clear();
        SelectedDayEvents.Clear();
        CalendarDays.Clear();
        TasksList.Clear();
        FilteredTasksList.Clear();
        SubscriptionsList.Clear();
        NoteGroups.Clear();
        ModalNoteGroups.Clear();
        InlineNoteEditorGroups.Clear();
        NotesList.Clear();
        ActiveAlerts.Clear();
        AlertHistory.Clear();
        AlertHistoryDisplay.Clear();
        SyncModuleSummaries.Clear();
        SyncAuditEntries.Clear();
        FilteredSyncAuditEntries.Clear();
        ChangeHistoryItems.Clear();
        FilteredChangeHistoryItems.Clear();
        TransferOperationItems.Clear();
        ConnectedAccounts.Clear();
        PrivateVaultConflictChoices.Clear();
        ModalPurchaseAccounts.Clear();
        OAuthProfileChoices.Clear();
        MutedPeople.Clear();
        VaultSchemaHistoryEntries.Clear();
        ContextChoices.Clear();
        AvailableOwnerChoices.Clear();
        OwnerFilterChoices.Clear();
        SelectedContextChoice = null;
        SelectedDefaultOwnerChoice = null;
        SelectedCreationOwnerChoice = null;
        _pendingTransferRecordIds = [];
        OwnerContextLabel = Strings.VM_NoAccountAvailable;
        Settings = new VaultSettings();
        IsSyncBlockedByCompatibility = false;
        SyncCompatibilityWarningText = null;
        IsPrivateVaultPreviewOpen = false;
        PrivateVaultPreview = null;
        IsManualCloudBackupPreviewOpen = false;
        ManualCloudBackupPreview = null;
        ManualCloudBackups.Clear();
        ResetDataTransferAndDriveManagementState();
        HasSavedGoogleOAuthCredentials = false;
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
        SelectedChangeHistoryItem = null;
        SelectedNote = null;
        SelectedTask = null;
        SelectedEvent = null;
        SelectedSubscription = null;
        SelectedCreationOwnerChoice = null;
        CurrentSection = AppSection.Today;
        SettingsTab = "General";
        IsVaultPathRevealed = false;
        IsLoginVaultPathRevealed = false;
        Gate.ClearSessionTransientState();
        Gate.RefreshPathDisplay();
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

    partial void OnVaultDirectoryDisplayChanged(string value)
    {
        VaultFolderName = ExtractFolderLabel(value);
    }

    partial void OnSelectedTaskTitleDraftChanged(string value)
    {
        if (_syncingInlineDrafts || SelectedTask is null)
            return;
        SelectedTask.Title = value;
        RefreshSelectedTaskDirty();
    }

    partial void OnSelectedTaskNotesDraftChanged(string value)
    {
        if (_syncingInlineDrafts || SelectedTask is null)
            return;
        SelectedTask.Notes = string.IsNullOrEmpty(value) ? null : value;
        RefreshSelectedTaskDirty();
    }

    partial void OnSelectedTaskDueDateTextChanged(string value) => RefreshSelectedTaskDirty();

    partial void OnSelectedNoteTitleDraftChanged(string value)
    {
        if (_syncingInlineDrafts || SelectedNote is null)
            return;
        SelectedNote.Title = value;
        RefreshSelectedNoteDirty();
    }

    partial void OnSelectedNoteBodyDraftChanged(string value)
    {
        if (_syncingInlineDrafts || SelectedNote is null)
            return;
        SelectedNote.Body = value;
        RefreshSelectedNoteDirty();
    }

    partial void OnSelectedTaskChanged(TodoTask? oldValue, TodoTask? newValue)
    {
        if (!_bypassInlineUnsavedGuard && oldValue is not null && oldValue.Id != newValue?.Id && WasTaskEdited(oldValue))
        {
            RestoreSelectionAndConfirmDiscard(
                () => { _bypassInlineUnsavedGuard = true; SelectedTask = oldValue; _bypassInlineUnsavedGuard = false; },
                () => { _bypassInlineUnsavedGuard = true; DiscardInlineChanges(); SelectedTask = newValue; _bypassInlineUnsavedGuard = false; return Task.CompletedTask; });
            return;
        }
        _syncingInlineDrafts = true;
        try
        {
            SelectedTaskTitleDraft = newValue?.Title ?? string.Empty;
            SelectedTaskNotesDraft = newValue?.Notes ?? string.Empty;
            SelectedTaskDueDateText = newValue?.DueDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty;
            _selectedTaskBaseline = BuildTaskBaseline(newValue);
        }
        finally { _syncingInlineDrafts = false; }
        RefreshSelectedTaskDirty();
    }

    partial void OnSelectedPersonChanged(Person? value)
    {
        SelectedPersonBirthdayText = value is { BirthdayDay: not null, BirthdayMonth: not null }
            ? value.BirthdayYear.HasValue
                ? $"{value.BirthdayDay.Value:D2}/{value.BirthdayMonth.Value:D2}/{value.BirthdayYear.Value:D4}"
                : $"{value.BirthdayDay.Value:D2}/{value.BirthdayMonth.Value:D2}"
            : string.Empty;
    }

    partial void OnSelectedNoteChanged(NoteItem? oldValue, NoteItem? newValue)
    {
        if (!_bypassInlineUnsavedGuard && oldValue is not null && oldValue.Id != newValue?.Id && WasNoteEdited(oldValue))
        {
            RestoreSelectionAndConfirmDiscard(
                () => { _bypassInlineUnsavedGuard = true; SelectedNote = oldValue; _bypassInlineUnsavedGuard = false; },
                () => { _bypassInlineUnsavedGuard = true; DiscardInlineChanges(); SelectedNote = newValue; _bypassInlineUnsavedGuard = false; return Task.CompletedTask; });
            return;
        }
        _syncingInlineDrafts = true;
        try
        {
            SelectedNoteTitleDraft = newValue?.Title ?? string.Empty;
            SelectedNoteBodyDraft = newValue?.Body ?? string.Empty;
            _selectedNoteBaseline = BuildNoteBaseline(newValue);
        }
        finally { _syncingInlineDrafts = false; }
        RefreshSelectedNoteDirty();

        if (newValue is null)
        {
            SelectedNoteEditorGroup = null;
            SelectedNoteCurrentGroupName = "Sem grupo";
            IsNoteGroupManagerExpanded = false;
            RefreshInlineNoteEditorGroups(null);
            return;
        }

        RefreshInlineNoteEditorGroups(newValue);
        var matched = newValue.GroupId.HasValue
            ? InlineNoteEditorGroups.FirstOrDefault(g => g.Id == newValue.GroupId.Value)
                ?? NoteGroups.FirstOrDefault(g => g.Id == newValue.GroupId.Value)
            : null;
        SelectedNoteEditorGroup = matched;
        SelectedNoteCurrentGroupName = matched?.Name ?? "Sem grupo";
        IsNoteGroupManagerExpanded = false;
    }

    private void RefreshInlineNoteEditorGroups(NoteItem? note)
    {
        InlineNoteEditorGroups.Clear();
        if (note is null)
            return;
        foreach (var group in NoteGroups.Where(g => g.OwnerAccountId == note.OwnerAccountId))
            InlineNoteEditorGroups.Add(group);
    }

    private static string BuildTaskBaseline(TodoTask? task) => task is null
        ? string.Empty
        : $"{task.Title}\u001f{task.DueDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty}\u001f{task.Notes ?? string.Empty}";

    private static string BuildNoteBaseline(NoteItem? note) => note is null
        ? string.Empty
        : $"{note.Title}\u001f{note.Body}";

    private bool WasTaskEdited(TodoTask task) =>
        _selectedTaskBaseline.Length > 0 &&
        !string.Equals($"{task.Title}\u001f{SelectedTaskDueDateText}\u001f{task.Notes ?? string.Empty}", _selectedTaskBaseline, StringComparison.Ordinal);

    private bool WasNoteEdited(NoteItem note) =>
        _selectedNoteBaseline.Length > 0 &&
        !string.Equals($"{note.Title}\u001f{note.Body}", _selectedNoteBaseline, StringComparison.Ordinal);

    internal void RefreshSelectedTaskDirty()
    {
        var dirty = SelectedTask is not null && WasTaskEdited(SelectedTask);
        if (SelectedTaskHasChanges != dirty)
            SelectedTaskHasChanges = dirty;
        OnPropertyChanged(nameof(CanSaveSelectedTask));
    }

    internal void RefreshSelectedNoteDirty()
    {
        var dirty = SelectedNote is not null && WasNoteEdited(SelectedNote);
        if (SelectedNoteHasChanges != dirty)
            SelectedNoteHasChanges = dirty;
        OnPropertyChanged(nameof(CanSaveSelectedNote));
    }

    internal void ResetInlineDirtyBaselines()
    {
        _syncingInlineDrafts = true;
        try
        {
            if (SelectedTask is not null)
            {
                SelectedTaskTitleDraft = SelectedTask.Title;
                SelectedTaskNotesDraft = SelectedTask.Notes ?? string.Empty;
                SelectedTaskDueDateText = SelectedTask.DueDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty;
            }
            if (SelectedNote is not null)
            {
                SelectedNoteTitleDraft = SelectedNote.Title;
                SelectedNoteBodyDraft = SelectedNote.Body;
            }
            _selectedTaskBaseline = BuildTaskBaseline(SelectedTask);
            _selectedNoteBaseline = BuildNoteBaseline(SelectedNote);
        }
        finally { _syncingInlineDrafts = false; }
        RefreshSelectedTaskDirty();
        RefreshSelectedNoteDirty();
    }

    private void DiscardInlineChanges()
    {
        _selectedTaskBaseline = string.Empty;
        _selectedNoteBaseline = string.Empty;
        SelectedTaskHasChanges = false;
        SelectedNoteHasChanges = false;
        OnPropertyChanged(nameof(CanSaveSelectedTask));
        OnPropertyChanged(nameof(CanSaveSelectedNote));
    }

    private bool HasUnsavedInlineChanges() =>
        (SelectedTask is not null && WasTaskEdited(SelectedTask)) ||
        (SelectedNote is not null && WasNoteEdited(SelectedNote));

    internal bool TryGuardInlineUnsavedChanges(Func<Task> continueAction)
    {
        if (!HasUnsavedInlineChanges())
            return false;
        OpenConfirmActionModal(
            Strings.VM_DiscardInlineTitle,
            Strings.VM_DiscardInlineBody,
            [Strings.VM_DiscardInlineBullet],
            Strings.VM_DiscardChangesButton,
            isDanger: true,
            async () =>
            {
                DiscardInlineChanges();
                await continueAction();
            });
        return true;
    }

    private void RestoreSelectionAndConfirmDiscard(Action revertSelection, Func<Task> proceedDiscard)
    {
        if (SynchronizationContext.Current is { } syncCtx)
            syncCtx.Post(_ => revertSelection(), null);
        else
            revertSelection();
        OpenConfirmActionModal(
            Strings.VM_DiscardInlineTitle,
            Strings.VM_DiscardInlineSelectionBody,
            [Strings.VM_DiscardInlineSelectionBullet],
            Strings.VM_DiscardChangesButton,
            isDanger: true,
            proceedDiscard);
    }

    [RelayCommand]
    public void CloseSelectedPerson() => SelectedPerson = null;

    [RelayCommand]
    public void CloseSelectedNote() => SelectedNote = null;

    private static string ExtractFolderLabel(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return Strings.Common_DefaultVaultName;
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
    public void ToggleLoginVaultPathVisibility() => IsLoginVaultPathRevealed = !IsLoginVaultPathRevealed;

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
        if (!CanNavigateDashboardPrev)
            return;
        FocusedDashboardDate = FocusedDashboardDate.AddDays(-1);
        await LoadTodayAsync();
    }

    [RelayCommand]
    public async Task NextDashboardDayAsync()
    {
        if (!CanNavigateDashboardNext)
            return;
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
        SelectedTaskListFilter = string.IsNullOrWhiteSpace(listName) ? Strings.Common_All_Fem : listName;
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
        if (!int.TryParse(daysText, out var days))
            return;
        days = days switch { 15 => 15, 30 => 30, _ => 7 };
        SelectedTodayHorizonDays = days;
        Settings.TodayHorizonDays = days;
        await SaveSettingsAsync(Settings);
    }

    [RelayCommand]
    public async Task NavigateAsync(AppSection section)
    {
        if (HasNoAvailableOwnerContext && section is not (AppSection.Settings or AppSection.About or AppSection.SyncAudit))
        {
            section = AppSection.Settings;
            StatusMessage = Strings.VM_EnableLocalOrConnectGoogle;
        }
        if (section != CurrentSection && TryGuardInlineUnsavedChanges(() => NavigateAsync(section)))
            return;
        if (CurrentSection == AppSection.Settings && section != AppSection.Settings && HasPendingGoogleOAuthDraft)
        {
            OpenConfirmActionModal(
                Strings.VM_DiscardOAuthDraftTitle,
                Strings.Mod_DiscardOAuthBody,
                [
                    Strings.VM_DiscardOAuthDraftBullet1,
                    Strings.VM_DiscardOAuthDraftBullet2Nav
                ],
                Strings.VM_DiscardAndLeave,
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
        ClearCalendarFilterChoices();
        _bypassInlineUnsavedGuard = true;
        try
        {
            DiscardInlineChanges();
            SelectedPerson = null;
            SelectedNote = null;
            SelectedTask = null;
            SelectedEvent = null;
            SelectedSubscription = null;
        }
        finally { _bypassInlineUnsavedGuard = false; }
        if (section != AppSection.People && ShowingPeriodBirthdays)
            PeopleFilterMode = "All";
        CurrentSection = section;
        await RefreshCurrentSectionAsync();
    }

    private void ClearCalendarFilterChoices()
    {
        foreach (var choice in CalendarFilterChoices)
            choice.PropertyChanged -= OnCalendarFilterChanged;
        CalendarFilterChoices.Clear();
        OnPropertyChanged(nameof(ShowCalendarFilters));
    }

    private void OnCalendarFilterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CalendarFilterChoice.IsSelected))
            _ = LoadScheduleAsync();
    }

    private async Task RefreshPendingTransferIdsAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened)
            return;
        using var db = _vaultSession.CreateDbContext();
        var ids = await db.RecordTransferOperations.AsNoTracking()
            .Where(op => op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
            .Select(op => op.RecordId)
            .ToListAsync();
        _pendingTransferRecordIds = ids.ToHashSet();
        OnPropertyChanged(nameof(PendingTransferRecordIds));
        Finance.NotifyShellBindingsChanged();
    }

    [RelayCommand]
    public async Task RefreshCurrentSectionAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened)
            return;

        if (_contextService is not null)
        {
            await _contextService.InitializeAsync();
            if (_contextService.CurrentContext.Kind == OwnerContextKind.Unavailable)
            {
                HasNoAvailableOwnerContext = true;
                if (CurrentSection is not (AppSection.Settings or AppSection.About))
                    CurrentSection = AppSection.Settings;
            }
            else
                HasNoAvailableOwnerContext = false;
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
        await RefreshPendingTransferIdsAsync();
    }

    [RelayCommand]
    public async Task OpenAlertAsync(AlertItem? alert)
    {
        if (alert is null)
            return;
        await OpenAlertOriginAsync(alert);
    }

    public async Task OpenAlertOriginAsync(AlertItem alert)
    {
        if (IsLocked)
            return;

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
        var days = snap.HorizonEnd.DayNumber - snap.Today.DayNumber + 1;
        DashboardPeriodTabLabel = Strings.Format(Strings.Today_NextDays, days);
        DashboardPeriodRange = $"{snap.Today:d} – {snap.HorizonEnd:d}";

        var focusedItems = (await DeduplicateTodaySharedCalendarEventsAsync(ApplyTemporaryOwnerFilter(snap.FocusedDayItems, i => i.OwnerAccountId))).ToList();
        TodayItems.Clear();
        foreach (var i in focusedItems)
            TodayItems.Add(i);

        TodayBirthdays.Clear();
        foreach (var b in ApplyTemporaryOwnerFilter(snap.FocusedDayBirthdays, b => b.OwnerAccountId))
            TodayBirthdays.Add(b);

        WeekItems.Clear();
        foreach (var i in await DeduplicateTodaySharedCalendarEventsAsync(ApplyTemporaryOwnerFilter(snap.WeekItems, i => i.OwnerAccountId)))
            WeekItems.Add(i);

        TodayPeriodItems.Clear();
        foreach (var i in await DeduplicateTodaySharedCalendarEventsAsync(ApplyTemporaryOwnerFilter(snap.PeriodItems, i => i.OwnerAccountId)))
            TodayPeriodItems.Add(i);

        TodayPeriodBirthdays.Clear();
        foreach (var b in ApplyTemporaryOwnerFilter(snap.Birthdays, b => b.OwnerAccountId))
            TodayPeriodBirthdays.Add(b);

        TodayAttentionSummary = BuildAttentionSummary(focusedItems);
    }

    private static string FormatFocusedDayPill(DateOnly focused, DateOnly today)
    {
        var uiCulture = Strings.Culture ?? CultureInfo.CurrentUICulture;
        var dayName = uiCulture.DateTimeFormat.GetAbbreviatedDayName(focused.DayOfWeek);
        if (!string.IsNullOrEmpty(dayName))
        {
            dayName = char.ToUpper(dayName[0], uiCulture) + dayName[1..].TrimEnd('.');
        }

        if (focused == today)
            return Strings.Format(Strings.VM_TodayPrefixFormat, dayName, focused);
        if (focused == today.AddDays(-1))
            return Strings.Format(Strings.VM_YesterdayPrefixFormat, dayName, focused);
        if (focused == today.AddDays(1))
            return Strings.Format(Strings.VM_TomorrowPrefixFormat, dayName, focused);
        return Strings.Format(Strings.VM_DayHeaderFormat, dayName, focused);
    }

    private static string BuildAttentionSummary(IReadOnlyList<TodayAttentionItem> items)
    {
        if (items.Count == 0)
            return Strings.VM_DayAllClear;

        var parts = new List<string>(4);
        var tasks = items.Count(i => i.SourceKind == AlertSourceKind.Task);
        var bills = items.Count(i => i.SourceKind == AlertSourceKind.FinanceObligation);
        var events = items.Count(i => i.SourceKind == AlertSourceKind.Event);
        var subs = items.Count(i => i.SourceKind == AlertSourceKind.Subscription);

        if (tasks > 0)
            parts.Add(tasks == 1 ? "1 tarefa" : $"{tasks} tarefas");
        if (bills > 0)
            parts.Add(bills == 1 ? "1 conta" : $"{bills} contas");
        if (events > 0)
            parts.Add(events == 1 ? "1 evento" : $"{events} eventos");
        if (subs > 0)
            parts.Add(subs == 1 ? "1 assinatura" : $"{subs} assinaturas");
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
        await RefreshConnectedAccountsListAsync();
        await RefreshPendingTransferIdsAsync();
    }

    private void ApplyPeopleFilterFromCache()
    {
        IEnumerable<Person> filtered = _allPeopleCache;

        if (!string.IsNullOrWhiteSpace(PeopleSearch))
        {
            filtered = filtered.Where(p => PhoneNormalizer.MatchesContactSearch(p, PeopleSearch, PeopleSearchMatchMode));
        }

        if (ShowingPeriodBirthdays)
        {
            var birthdayIds = TodayPeriodBirthdays.Select(card => card.PersonId).ToHashSet();
            filtered = filtered.Where(person => birthdayIds.Contains(person.Id));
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
        foreach (var p in list)
            PeopleList.Add(p);
        if (prevId.HasValue)
        {
            SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == prevId.Value);
        }
    }

    private async Task RefreshConnectedAccountsListAsync()
    {
        var accounts = await _connectedAccountService.GetConnectedAccountsAsync();
        ConnectedAccounts.Clear();
        foreach (var a in accounts)
        {
            a.EncryptedAccessToken = null;
            a.EncryptedRefreshToken = null;
            ConnectedAccounts.Add(a);
        }
    }

    public async Task AddQuickPersonAsync(string fullName, string? phoneRaw, int? bdayDay, int? bdayMonth)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            return;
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
        if (IsLocked || !_vaultSession.IsVaultOpened)
            return;
        using var db = _vaultSession.CreateDbContext();
        var visibleCalendars = await db.CalendarSources.AsNoTracking()
            .Where(c => ActiveOwnerContext.Kind == OwnerContextKind.Local
                ? c.ConnectedAccountId == null
                : ActiveOwnerContext.Kind == OwnerContextKind.Account
                    ? c.ConnectedAccountId == ActiveOwnerContext.AccountId
                    : ActiveOwnerContext.Kind == OwnerContextKind.All)
            .OrderByDescending(c => c.IsDefault)
            .ThenBy(c => c.Name)
            .ToListAsync();
        CalendarSources.Clear();
        foreach (var cal in visibleCalendars)
            CalendarSources.Add(cal);
        var visibleOwnerCalendars = ApplyTemporaryOwnerFilter(visibleCalendars, c => c.ConnectedAccountId).ToList();
        RebuildCalendarFilterChoices(visibleOwnerCalendars);

        var selectedCalIds = CalendarFilterChoices.Where(c => c.IsSelected).Select(c => c.Id).ToHashSet();
        var rawEvents = ApplyTemporaryOwnerFilter(await InActiveContext(db.ScheduleEvents).AsNoTracking().Where(e => !e.IsCancelled).ToListAsync());
        if (selectedCalIds.Count > 0)
            rawEvents = rawEvents.Where(e => e.CalendarSourceId.HasValue && selectedCalIds.Contains(e.CalendarSourceId.Value));
        var evs = DeduplicateSharedCalendarEvents(rawEvents).OrderBy(e => e.StartAtUtc).ToList();

        var tks = ApplyTemporaryOwnerFilter(await InActiveContext(db.TodoTasks).AsNoTracking()
            .OrderBy(t => t.IsCompleted)
            .ThenByDescending(t => t.IsStarred)
            .ThenBy(t => t.DueDate == null)
            .ThenBy(t => t.DueDate)
            .ToListAsync());

        if (IsLocked || !_vaultSession.IsVaultOpened)
            return;

        var prevTaskId = SelectedTask?.Id;
        EventsList.Clear();
        foreach (var e in evs)
            EventsList.Add(e);
        TasksList.Clear();
        foreach (var t in tks)
            TasksList.Add(t);

        RefreshTaskListMetadata(tks);

        _bypassInlineUnsavedGuard = true;
        try
        {
            if (prevTaskId.HasValue)
                SelectedTask = TasksList.FirstOrDefault(t => t.Id == prevTaskId.Value);
            ResetInlineDirtyBaselines();
        }
        finally { _bypassInlineUnsavedGuard = false; }

        RebuildFilteredTasks();
        RebuildCalendarGrid();
        await RefreshPendingTransferIdsAsync();
    }

    private void RebuildCalendarFilterChoices(IReadOnlyList<CalendarSource> visibleCalendars)
    {
        var previousSelected = CalendarFilterChoices.Where(c => c.IsSelected).Select(c => c.Id).ToHashSet();
        foreach (var existing in CalendarFilterChoices)
            existing.PropertyChanged -= OnCalendarFilterChanged;
        CalendarFilterChoices.Clear();
        foreach (var cal in visibleCalendars)
        {
            var label = ShowOwnerBadges ? $"{cal.Name} ({OwnerLabelFor(cal.ConnectedAccountId)})" : cal.Name;
            var choice = new CalendarFilterChoice(cal.Id, label, cal.ConnectedAccountId)
            {
                IsSelected = previousSelected.Contains(cal.Id)
            };
            choice.PropertyChanged += OnCalendarFilterChanged;
            CalendarFilterChoices.Add(choice);
        }
        OnPropertyChanged(nameof(ShowCalendarFilters));
    }

    private IReadOnlyList<ScheduleEvent> DeduplicateSharedCalendarEvents(IEnumerable<ScheduleEvent> visibleEvents)
    {
        var calendarsById = CalendarSources.ToDictionary(source => source.Id, source => source.ExternalCalendarId);
        var seen = new HashSet<(string CalendarId, string EventId)>();
        var result = new List<ScheduleEvent>();
        foreach (var ev in visibleEvents)
        {
            if (ev.CalendarSourceId is Guid sourceId && !string.IsNullOrWhiteSpace(ev.ExternalEventId) &&
                calendarsById.TryGetValue(sourceId, out var externalCalendarId) && !string.IsNullOrWhiteSpace(externalCalendarId))
            {
                if (!seen.Add((externalCalendarId, ev.ExternalEventId)))
                    continue;
            }
            result.Add(ev);
        }
        return result;
    }

    private async Task<IReadOnlyList<TodayAttentionItem>> DeduplicateTodaySharedCalendarEventsAsync(IEnumerable<TodayAttentionItem> visibleItems)
    {
        var items = visibleItems.ToList();
        var eventIds = items.Where(item => item.SourceKind == AlertSourceKind.Event).Select(item => item.SourceEntityId).Distinct().ToArray();
        var keyByEvent = await LoadSharedCalendarEventKeysAsync(eventIds);
        if (keyByEvent.Count == 0)
            return items;
        var seen = new HashSet<(string CalendarId, string EventId)>();
        return items.Where(item => item.SourceKind != AlertSourceKind.Event ||
            !keyByEvent.TryGetValue(item.SourceEntityId, out var key) || seen.Add(key)).ToList();
    }

    private async Task<IReadOnlyList<AlertItem>> DeduplicateAlertSharedCalendarEventsAsync(IEnumerable<AlertItem> alerts)
    {
        var items = alerts.ToList();
        var eventIds = items.Where(a => a.SourceKind == AlertSourceKind.Event).Select(a => a.SourceEntityId).Distinct().ToArray();
        var keyByEvent = await LoadSharedCalendarEventKeysAsync(eventIds);
        if (keyByEvent.Count == 0)
            return items;
        var seen = new HashSet<(string CalendarId, string EventId)>();
        return items.Where(item => item.SourceKind != AlertSourceKind.Event ||
            !keyByEvent.TryGetValue(item.SourceEntityId, out var key) || seen.Add(key)).ToList();
    }

    private async Task<Dictionary<Guid, (string ExternalCalendarId, string ExternalEventId)>> LoadSharedCalendarEventKeysAsync(Guid[] eventIds)
    {
        if (eventIds.Length < 2)
            return [];
        using var db = _vaultSession.CreateDbContext();
        var identity = await db.ScheduleEvents.AsNoTracking().Where(ev => eventIds.Contains(ev.Id))
            .Join(db.CalendarSources.AsNoTracking(), ev => ev.CalendarSourceId, source => (Guid?)source.Id,
                (ev, source) => new { ev.Id, ev.ExternalEventId, source.ExternalCalendarId })
            .ToListAsync();
        return identity.Where(row => !string.IsNullOrWhiteSpace(row.ExternalEventId) && !string.IsNullOrWhiteSpace(row.ExternalCalendarId))
            .ToDictionary(row => row.Id, row => (row.ExternalCalendarId, row.ExternalEventId!));
    }

    private void RefreshTaskListMetadata(IEnumerable<TodoTask> tasks)
    {
        var defaults = new[] { Strings.Core_MyTasks, Strings.Form_LabelWork, Strings.Form_LabelPersonal, Strings.Form_LabelProjects };
        var fromDb = tasks
            .Select(t => string.IsNullOrWhiteSpace(t.ListName) ? Strings.Core_MyTasks : t.ListName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        TaskListNames.Clear();
        foreach (var d in defaults)
            TaskListNames.Add(d);
        foreach (var custom in fromDb.Where(n => !TaskListNames.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n))
        {
            TaskListNames.Add(custom);
        }

        TaskListFilterOptions.Clear();
        TaskListFilterOptions.Add(Strings.Common_All_Fem);
        foreach (var used in fromDb.OrderBy(n => string.Equals(n, Strings.Core_MyTasks, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(n => n))
        {
            TaskListFilterOptions.Add(used);
        }
        if (!TaskListFilterOptions.Contains(SelectedTaskListFilter, StringComparer.OrdinalIgnoreCase))
        {
            SelectedTaskListFilter = Strings.Common_All_Fem;
        }
    }

    private void RebuildFilteredTasks()
    {
        IEnumerable<TodoTask> query = TasksList;

        if (!string.Equals(SelectedTaskListFilter, Strings.Common_All_Fem, StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => string.Equals(
                string.IsNullOrWhiteSpace(t.ListName) ? Strings.Core_MyTasks : t.ListName,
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
        foreach (var t in query)
            FilteredTasksList.Add(t);
    }

    private void RebuildCalendarGrid()
    {
        if (CalendarDisplayYear <= 0 || CalendarDisplayMonth <= 0)
        {
            var now = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
            CalendarDisplayYear = now.Year;
            CalendarDisplayMonth = now.Month;
            if (SelectedCalendarDate == default)
                SelectedCalendarDate = now;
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
            foreach (var ev in selectedList)
                SelectedDayEvents.Add(ev);
        }

        var uiCulture = Strings.Culture ?? CultureInfo.CurrentUICulture;
        var selDayName = uiCulture.DateTimeFormat.GetDayName(SelectedCalendarDate.DayOfWeek);
        if (!string.IsNullOrEmpty(selDayName))
        {
            selDayName = char.ToUpper(selDayName[0], uiCulture) + selDayName[1..];
        }
        SelectedCalendarDateLabel = $"{selDayName}, {SelectedCalendarDate:dd/MM/yyyy}";
    }

    public async Task AddQuickTaskAsync(string title, DateOnly? dueDate)
    {
        if (string.IsNullOrWhiteSpace(title))
            return;
        using var db = _vaultSession.CreateDbContext();
        var ownerId = await ResolveNewRecordOwnerAsync();
        var defaultList = await db.TaskListSources.AsNoTracking()
            .Where(l => l.ConnectedAccountId == ownerId)
            .OrderByDescending(l => l.IsDefault)
            .FirstOrDefaultAsync();
        db.TodoTasks.Add(new TodoTask
        {
            OwnerAccountId = ownerId,
            TaskListSourceId = defaultList?.Id,
            ListName = defaultList?.Name ?? Strings.Core_MyTasks,
            SyncState = ownerId is null ? SyncState.Synced : SyncState.Pending,
            Title = title.Trim(),
            DueDate = dueDate,
            UpdatedAtUtc = _timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        StatusMessage = Strings.Modal_TaskSaved;
    }

    public Task LoadFinanceAsync() => Finance.LoadAsync();

    [RelayCommand]
    public Task PreviousFinanceMonthAsync() => Finance.PreviousMonthAsync();

    [RelayCommand]
    public Task NextFinanceMonthAsync() => Finance.NextMonthAsync();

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
        foreach (var s in list)
            SubscriptionsList.Add(s);

        var selfItems = list.Where(s => s.IsActive && s.IsPaidBySelf).ToList();
        SubscriptionsSelfCount = selfItems.Count;
        SubscriptionsThirdPartyCount = list.Count(s => s.IsActive && !s.IsPaidBySelf);
        SubscriptionsSelfTotalDisplay = DomainPrimitives.FormatCurrency(selfItems.Sum(ComputeMonthlyEquivalentCents));
        await RefreshPendingTransferIdsAsync();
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
        var groups = ApplyTemporaryOwnerFilter(await _notesService.GetGroupsAsync());
        MeridianDesk.App.Converters.NoteGroupTitleConverter.RegisterGroups(groups);
        NoteGroups.Clear();
        foreach (var g in groups)
            NoteGroups.Add(g);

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
        foreach (var n in notes)
            NotesList.Add(n);
        MoveNoteUpCommand.NotifyCanExecuteChanged();
        MoveNoteDownCommand.NotifyCanExecuteChanged();
        _bypassInlineUnsavedGuard = true;
        try
        {
            if (prevId.HasValue)
                SelectedNote = NotesList.FirstOrDefault(n => n.Id == prevId.Value);
            else
                SelectedNote = null;

            if (SelectedNote is not null)
            {
                RefreshInlineNoteEditorGroups(SelectedNote);
                var matched = SelectedNote.GroupId.HasValue
                    ? InlineNoteEditorGroups.FirstOrDefault(g => g.Id == SelectedNote.GroupId.Value)
                        ?? NoteGroups.FirstOrDefault(g => g.Id == SelectedNote.GroupId.Value)
                    : null;
                SelectedNoteEditorGroup = matched;
                SelectedNoteCurrentGroupName = matched?.Name ?? "Sem grupo";
            }
            ResetInlineDirtyBaselines();
        }
        finally { _bypassInlineUnsavedGuard = false; }
        await RefreshPendingTransferIdsAsync();
    }

    public async Task LoadAlertsAsync()
    {
        var rawActive = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        var active = ApplyTemporaryOwnerFilter(rawActive, a => a.OwnerAccountId).ToList();
        if (ActiveOwnerContext.Kind == OwnerContextKind.All)
        {
            active = (await DeduplicateAlertSharedCalendarEventsAsync(active)).ToList();
        }
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        ActiveAlerts.Clear();
        foreach (var a in active)
            ActiveAlerts.Add(a);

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
            AlertHistoryAction.Created => Strings.VM_AlertActionGenerated,
            AlertHistoryAction.DeliveredWindows => Strings.VM_AlertActionNotifSent,
            AlertHistoryAction.DeliveredBanner => Strings.VM_AlertActionBannerShown,
            AlertHistoryAction.BannerClosed => Strings.VM_AlertActionBannerClosed,
            AlertHistoryAction.DismissedOccurrence => Strings.VM_AlertActionSnoozed,
            AlertHistoryAction.Undismissed => Strings.VM_ActionRestored,
            AlertHistoryAction.Removed => Strings.VM_ActionRemoved,
            AlertHistoryAction.SourceCompletedOrCancelled => Strings.VM_AlertActionCompletedOrigin,
            AlertHistoryAction.SourceUpdated => Strings.VM_AlertActionOriginUpdated,
            _ => Strings.Audit_FieldRecord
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
        Settings = loadedSettings;

        SelectedTodayHorizonDays = Settings.TodayHorizonDays switch { 15 => 15, 30 => 30, _ => 7 };
        await RefreshConnectedAccountsListAsync();

        var muted = ApplyTemporaryOwnerFilter(await InActiveContext(db.People).AsNoTracking().Where(p => p.MuteBirthdays).OrderBy(p => p.FullName).ToListAsync());
        MutedPeople.Clear();
        foreach (var p in muted)
            MutedPeople.Add(p);

        RefreshGoogleOAuthStatus();
        await RefreshOwnerContextsAsync();
        SelectedBatchTargetOwner ??= AvailableOwnerChoices.FirstOrDefault();
        await RefreshOAuthProfilesAsync();
        await LoadVaultSchemaHistoryAsync();
    }

    private async Task LoadVaultSchemaHistoryAsync()
    {
        VaultSchemaHistoryEntries.Clear();
        var entries = await _vaultSession.GetSchemaHistoryAsync();
        foreach (var entry in entries)
        {
            VaultSchemaHistoryEntries.Add(new VaultSchemaHistoryDisplayItem(
                entry.FromSchemaVersion,
                entry.ToSchemaVersion,
                entry.SeriesLabel,
                entry.AppVersion,
                entry.EngineUsed,
                entry.StepKey,
                entry.AppliedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                entry.VerifiedTablesCount,
                Strings.Format(
                    Strings.Settings_VaultHistoryRowFormat,
                    entry.FromSchemaVersion,
                    entry.SeriesLabel,
                    entry.AppliedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                    entry.AppVersion,
                    entry.VerifiedTablesCount)));
        }
    }

    public IReadOnlyList<TimeZoneOption> AvailableTimeZones { get; } = TimeZoneInfo.GetSystemTimeZones()
        .OrderBy(tz => tz.BaseUtcOffset)
        .ThenBy(tz => tz.DisplayName, StringComparer.OrdinalIgnoreCase)
        .Select(tz => new TimeZoneOption(tz.Id, tz.DisplayName))
        .ToList();

    [RelayCommand]
    private void ResetTimeZoneToLocal()
    {
        TimeZoneInfo.ClearCachedData();
        Settings.TimeZoneId = TimeZoneInfo.Local.Id;
        OnPropertyChanged(nameof(Settings));
    }

    public ObservableCollection<OAuthProfileSummary> OAuthProfileChoices { get; } = [];
    [ObservableProperty] private OAuthProfileSummary? _selectedOAuthProfile;
    [ObservableProperty] private string _newOAuthProfileName = "Meu Google";
    [ObservableProperty] private string _accountLabelDraft = string.Empty;

    private async Task RefreshOAuthProfilesAsync()
    {
        OAuthProfileChoices.Clear();
        if (_oauthProfileService is null)
        {
            using var db = _vaultSession.CreateDbContext();
            HasSavedGoogleOAuthCredentials = await db.GoogleOAuthProfiles.AnyAsync();
            RefreshGoogleOAuthStatus();
            return;
        }
        foreach (var profile in await _oauthProfileService.ListAsync())
            OAuthProfileChoices.Add(profile);
        SelectedOAuthProfile ??= OAuthProfileChoices.FirstOrDefault();
        HasSavedGoogleOAuthCredentials = OAuthProfileChoices.Count > 0;
        RefreshGoogleOAuthStatus();
    }

    private void RefreshGoogleOAuthStatus()
    {
        var allowEnvFallback = _deploymentEnvironment?.IsPortableMode(_vaultSession.Paths.VaultFilePath) != true;
        var hasEnvFallback = allowEnvFallback && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID"));
        var configured = HasSavedGoogleOAuthCredentials || hasEnvFallback;
        IsGoogleOAuthConfigured = configured;

        if (HasPendingGoogleOAuthDraft)
        {
            GoogleOAuthStatusText = HasSavedGoogleOAuthCredentials
                ? Strings.VM_NewCredFilledReplace
                : Strings.VM_CredFilledSave;
            GoogleOAuthDraftSummaryText = IsGoogleOAuthDraftFromJson
                ? Strings.VM_JsonLoadedHiddenStatus
                : Strings.VM_CredFilledHiddenStatus;
        }
        else
        {
            GoogleOAuthDraftSummaryText = string.Empty;
            GoogleOAuthStatusText = configured ? Strings.VM_OAuthEncryptedActive : Strings.VM_OAuthPending;
        }

        OnPropertyChanged(nameof(HasUsableGoogleCredential));
        OnPropertyChanged(nameof(CanStartGoogleConnection));
        OnPropertyChanged(nameof(GoogleConnectionHint));
    }

    public Task SaveSettingsAsync(VaultSettings updated) =>
        _actionGate.TryRunAsync("settings:save", async () =>
        {
            if (_contextService is not null)
            {
                try
                {
                    if (updated.AllowLocalContext != _persistedAllowLocalContext ||
                        (!updated.AllowLocalContext && _contextService.CurrentContext.Kind == OwnerContextKind.Local))
                        await _contextService.SetLocalEnabledAsync(updated.AllowLocalContext);
                    if (SelectedDefaultOwnerChoice is not null && (updated.AllowLocalContext || SelectedDefaultOwnerChoice.AccountId is not null))
                        await _contextService.SetDefaultOwnerAsync(SelectedDefaultOwnerChoice.AccountId);
                    else if (updated.AllowLocalContext)
                        await _contextService.SetDefaultOwnerAsync(null);
                }
                catch (Exception ex)
                {
                    AppDiagnosticLog.Default.RecordException("Settings", "SaveSettingsAsync.Context", ex);
                    StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
                    return;
                }
            }
            using var db = _vaultSession.CreateDbContext();
            var existing = await db.Settings.FirstOrDefaultAsync();
            if (existing is null)
            {
                db.Settings.Add(updated);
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
                existing.RotatingBackupLimit = Math.Clamp(updated.RotatingBackupLimit, 1, 50);
                existing.AllowLocalContext = updated.AllowLocalContext;
                existing.DefaultOwnerAccountId = SelectedDefaultOwnerChoice is not null
                    ? SelectedDefaultOwnerChoice.AccountId
                    : updated.DefaultOwnerAccountId;
            }
            HasSavedGoogleOAuthCredentials = await db.GoogleOAuthProfiles.AnyAsync();
            await db.SaveChangesAsync();
            if (_vaultSession is VaultSessionService concreteSession)
            {
                concreteSession.UpdateHeaderPublicPreferences(
                    uiLanguage: Gate.SelectedLanguageCode,
                    currencyCode: Gate.SelectedCurrencyCode,
                    defaultPhoneCountryCode: Gate.SelectedPhoneCountryCode);
            }
            _persistedAllowLocalContext = updated.AllowLocalContext;
            Settings = updated;
            SettingsSaved?.Invoke(this, EventArgs.Empty);
            SelectedTodayHorizonDays = updated.TodayHorizonDays switch { 15 => 15, 30 => 30, _ => 7 };
            RefreshGoogleOAuthStatus();
            await RefreshConnectedAccountsListAsync();
            await RefreshOwnerContextsAsync();
            StatusMessage = Strings.VM_SettingsSaved;
        });

    [RelayCommand]
    public async Task SetDefaultOwnerAsync(OwnerChoice? choice)
    {
        if (choice is null || _contextService is null)
            return;
        SelectedDefaultOwnerChoice = choice;
        try
        {
            await _contextService.SetDefaultOwnerAsync(choice.AccountId);
            Settings.DefaultOwnerAccountId = choice.AccountId;
            SelectedCreationOwnerChoice = choice;
            StatusMessage = Strings.Format(Strings.VM_DefaultOwnerUpdatedFormat, choice.Label);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("Settings", "SetDefaultOwnerAsync", ex);
            StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
        }
    }

    [RelayCommand]
    public async Task ToggleLocalContextAsync()
    {
        var enabling = !Settings.AllowLocalContext;
        if (!enabling)
        {
            OpenConfirmActionModal(
                Strings.VM_HideLocalContextTitle,
                Strings.VM_HideLocalContextBody,
                [Strings.VM_HideLocalBullet1, Strings.VM_HideLocalBullet2],
                Strings.VM_DisableLocalButton,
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
    public Task<Result<string>> CreateBackupAsync() =>
        _actionGate.TryRunAsync("backup:create", async () =>
        {
            IsCreatingBackup = true;
            StatusMessage = Strings.VM_CreatingEncryptedBackup;
            try
            {
                var res = await _vaultSession.CreateEncryptedBackupAsync(Settings.BackupDirectory);
                StatusMessage = res.IsSuccess ? Strings.Format(Strings.VM_BackupCreatedAtFormat, res.Value ?? string.Empty) : res.ErrorMessage;
                return res;
            }
            finally
            {
                IsCreatingBackup = false;
            }
        }, Result<string>.Fail(Strings.VM_BackupAlreadyRunning));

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
        var msg = Strings.Format(Strings.VM_MetaImportSummaryFormat, summary.FormatName, created, summary.ExistingLinkCount, summary.PossibleDuplicateCount);
        StatusMessage = msg;
        return msg;
    }

    private sealed class VaultSessionGateAdapter(IVaultSession session) : IVaultGateFacade
    {
        public VaultPaths CurrentPaths => session.Paths;
        public bool VaultExists => session.Paths.VaultExists();
        public VaultInspectionResult InspectCurrent() => new Infrastructure.Vault.VaultInspector().InspectFile(session.Paths.VaultFilePath);
        public VaultInspectionResult InspectFile(string filePath) => new Infrastructure.Vault.VaultInspector().InspectFile(filePath);
        public VaultDiscoveryReport DiscoverVaultsAndBackups() => new Infrastructure.Vault.VaultInspector().DiscoverAroundApplication([session.Paths.DataDirectory], session.Paths.VaultFilePath);
        public VaultBackupDiscoveryItem InspectBackupAgainstPrincipal(string backupFilePath) => new Infrastructure.Vault.VaultInspector().InspectBackupAgainstPrincipal(backupFilePath, session.Paths.VaultFilePath);
        public void SelectVaultPath(VaultPaths paths) => session.UpdatePaths(paths);
        public Task<Result<string>> CreateVaultAsync(string password, string? vaultName = null, Argon2Parameters? kdfOverride = null, string? uiLanguage = null, string? currencyCode = null, string? defaultPhoneCountryCode = null, CancellationToken cancellationToken = default) =>
            session.CreateVaultAsync(password, vaultName, kdfOverride, uiLanguage, currencyCode, defaultPhoneCountryCode, cancellationToken);
        public Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default) =>
            session.UnlockWithPasswordAsync(password, cancellationToken);
        public Task<Result> UnlockWithRecoveryKeyAsync(string recoveryKey, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default) =>
            session.UnlockWithRecoveryKeyAsync(recoveryKey, newPassword, kdfOverride, cancellationToken);
        public Task<VaultRestoreResult> RestoreBackupAsync(string backupFilePath, string? secret = null, bool isRecoveryKey = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VaultRestoreResult(false, null, 0, null, null, Strings.Common_UnavailableParen));
    }
}

public sealed record ManualCloudBackupDisplayItem(ManualCloudBackupInfo Info)
{
    public string SummaryText => Strings.Format(
        Strings.SyncUI_ManualBackupItemSummaryFormat,
        Info.BackupId,
        Info.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        Info.RecordCount,
        Info.PendingRecordCount);

    public string DomainsText => Info.IncludedDomains.Count == 0
        ? "—"
        : string.Join(", ", Info.IncludedDomains);
}

public sealed record TimeZoneOption(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record VaultSchemaHistoryDisplayItem(
    int FromSchemaVersion,
    int ToSchemaVersion,
    string SeriesLabel,
    string AppVersion,
    string EngineUsed,
    string StepKey,
    string AppliedAtDisplay,
    int VerifiedTablesCount,
    string SummaryText);
