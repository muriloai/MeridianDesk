using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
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
    About = 8
}

public partial class MainViewModel : ObservableObject
{
    private readonly IVaultSession _vaultSession;
    private readonly TodayQueryService _todayService;
    private readonly AlertEngineService _alertEngine;
    private readonly ContactImportService _importService;
    private readonly FinanceService _financeService;
    private readonly SubscriptionService _subscriptionService;
    private readonly NotesService _notesService;
    private readonly GoogleSyncOrchestrator _googleSync;
    private readonly TimeProvider _timeProvider;

    public MainViewModel(
        IVaultSession vaultSession,
        TodayQueryService todayService,
        AlertEngineService alertEngine,
        ContactImportService importService,
        FinanceService financeService,
        SubscriptionService subscriptionService,
        NotesService notesService,
        GoogleSyncOrchestrator googleSync,
        TimeProvider timeProvider)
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

        VaultExists = _vaultSession.Paths.VaultExists();
        IsLocked = _vaultSession.IsUiLocked || !_vaultSession.IsVaultOpened;
        VaultDirectoryDisplay = _vaultSession.Paths.DataDirectory;

        var now = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        SelectedFinanceYear = now.Year;
        SelectedFinanceMonth = now.Month;
    }

    [ObservableProperty] private bool _vaultExists;
    [ObservableProperty] private bool _isLocked = true;
    [ObservableProperty] private bool _awaitingRecoveryConfirmation;
    [ObservableProperty] private string _pendingRecoveryKey = string.Empty;
    [ObservableProperty] private bool _hasConfirmedRecoverySaved;
    [ObservableProperty] private string _vaultDirectoryDisplay = string.Empty;
    [ObservableProperty] private string? _recoveryKeyBanner;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private AppSection _currentSection = AppSection.Today;

    // Today
    [ObservableProperty] private bool _showWeekView;
    public ObservableCollection<TodayBirthdayCard> TodayBirthdays { get; } = [];
    public ObservableCollection<TodayAttentionItem> TodayItems { get; } = [];
    public ObservableCollection<TodayAttentionItem> WeekItems { get; } = [];

    // People & Merge Review
    [ObservableProperty] private string _peopleSearch = string.Empty;
    [ObservableProperty] private Person? _selectedPerson;
    [ObservableProperty] private string _importPreviewSummaryText = string.Empty;
    [ObservableProperty] private ImportCandidateEvaluation? _selectedImportEvaluation;
    [ObservableProperty] private bool _mergeUseImportedName;
    [ObservableProperty] private bool _mergeUseImportedBirthday = true;
    [ObservableProperty] private bool _mergeQueuePushToGoogle;
    public ObservableCollection<Person> PeopleList { get; } = [];
    public ObservableCollection<ImportCandidateEvaluation> PendingImportEvaluations { get; } = [];

    // Schedule & Tasks
    public ObservableCollection<ScheduleEvent> EventsList { get; } = [];
    public ObservableCollection<TodoTask> TasksList { get; } = [];

    // Finance
    [ObservableProperty] private int _selectedFinanceYear;
    [ObservableProperty] private int _selectedFinanceMonth;
    [ObservableProperty] private bool _includeExpectedIncomes = true;
    [ObservableProperty] private string _financeSearch = string.Empty;
    [ObservableProperty] private string _availableBalanceDisplay = "R$ 0,00";
    [ObservableProperty] private string _overdueDisplay = "R$ 0,00";
    [ObservableProperty] private string _expectedIncomeDisplay = "R$ 0,00";
    [ObservableProperty] private string _obligationsDisplay = "R$ 0,00";
    [ObservableProperty] private string _projectedEndDisplay = "R$ 0,00";
    [ObservableProperty] private string _insufficiencyWarning = "Sem insuficiencia prevista no periodo.";
    [ObservableProperty] private string _purchasePreviewText = string.Empty;
    [ObservableProperty] private string _cyclePreviewText = string.Empty;
    public ObservableCollection<AccountGroupSummary> FinanceGroups { get; } = [];
    public ObservableCollection<PaymentAccount> PaymentAccounts { get; } = [];

    // Subscriptions & Notes
    public ObservableCollection<SubscriptionItem> SubscriptionsList { get; } = [];
    public ObservableCollection<NoteGroup> NoteGroups { get; } = [];
    public ObservableCollection<NoteItem> NotesList { get; } = [];
    [ObservableProperty] private NoteItem? _selectedNote;
    [ObservableProperty] private string _notesSearch = string.Empty;

    // Alerts & Settings
    public ObservableCollection<AlertItem> ActiveAlerts { get; } = [];
    public ObservableCollection<AlertHistoryEntry> AlertHistory { get; } = [];
    public ObservableCollection<ConnectedAccount> ConnectedAccounts { get; } = [];
    public ObservableCollection<Person> MutedPeople { get; } = [];
    [ObservableProperty] private VaultSettings _settings = new();

    public string ThirdPartyNoticesText =>
        "Meridian Desk (Licenca MIT)\n\n" +
        "Componentes de terceiros:\n" +
        "- .NET 10 Runtime / WPF / EF Core 10 / Microsoft.Data.Sqlite.Core (MIT)\n" +
        "- CommunityToolkit.Mvvm (MIT)\n" +
        "- SQLCipher Community Edition v4.6.1 (BSD-3-Clause)\n" +
        "- LibTomCrypt v1.18.2 e LibTomMath v1.3.0 (Unlicense)\n" +
        "- SQLitePCLRaw (Apache-2.0)\n" +
        "- Konscious.Security.Cryptography.Argon2 (MIT)";

    public async Task<Result> CreateVaultAsync(string password, string confirmPassword, Argon2Parameters? kdf = null)
    {
        if (password != confirmPassword)
        {
            StatusMessage = "As senhas informadas nao coincidem.";
            return Result.Fail(StatusMessage);
        }

        var res = await _vaultSession.CreateVaultAsync(password, kdf);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return Result.Fail(res.ErrorMessage ?? "Erro ao criar cofre.");
        }

        VaultExists = true;
        PendingRecoveryKey = res.Value ?? string.Empty;
        HasConfirmedRecoverySaved = false;
        AwaitingRecoveryConfirmation = true;
        IsLocked = true;
        StatusMessage = "Cofre criado. Guarde sua chave de recuperacao antes de continuar.";
        return Result.Ok();
    }

    [RelayCommand]
    public async Task ConfirmRecoveryKeySavedAsync()
    {
        if (!HasConfirmedRecoverySaved)
        {
            StatusMessage = "Marque a confirmacao de que salvou a chave em local seguro.";
            return;
        }

        PendingRecoveryKey = string.Empty;
        AwaitingRecoveryConfirmation = false;
        IsLocked = false;
        RecoveryKeyBanner = null;
        StatusMessage = "Cofre criado e aberto.";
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
        StatusMessage = "Cofre desbloqueado.";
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
        StatusMessage = "Senha redefinida com a chave de recuperacao.";
        await RefreshCurrentSectionAsync();
        return Result.Ok();
    }

    [RelayCommand]
    public void Lock()
    {
        _vaultSession.LockUi();
        IsLocked = true;
        TodayBirthdays.Clear();
        TodayItems.Clear();
        WeekItems.Clear();
        PeopleList.Clear();
        FinanceGroups.Clear();
        NotesList.Clear();
        StatusMessage = "Interface bloqueada.";
    }

    [RelayCommand]
    public async Task NavigateAsync(AppSection section)
    {
        CurrentSection = section;
        await RefreshCurrentSectionAsync();
    }

    [RelayCommand]
    public async Task RefreshCurrentSectionAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened) return;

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
        }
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
            case AlertSourceKind.Task:
                await NavigateAsync(AppSection.Schedule);
                break;
            case AlertSourceKind.FinanceObligation:
                await NavigateAsync(AppSection.Finance);
                break;
            case AlertSourceKind.Subscription:
                await NavigateAsync(AppSection.Subscriptions);
                break;
        }
    }

    public async Task LoadTodayAsync()
    {
        await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        var snap = await _todayService.BuildSnapshotAsync();

        TodayBirthdays.Clear();
        foreach (var b in snap.Birthdays) TodayBirthdays.Add(b);

        TodayItems.Clear();
        foreach (var i in snap.TodayItems) TodayItems.Add(i);

        WeekItems.Clear();
        foreach (var i in snap.WeekItems) WeekItems.Add(i);
    }

    public async Task LoadPeopleAsync()
    {
        using var db = _vaultSession.CreateDbContext();
        var list = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Provenances)
            .AsNoTracking()
            .OrderBy(p => p.FullName)
            .ToListAsync();

        if (!string.IsNullOrWhiteSpace(PeopleSearch))
        {
            list = list.Where(p =>
                p.FullName.Contains(PeopleSearch, StringComparison.OrdinalIgnoreCase) ||
                (p.Nickname?.Contains(PeopleSearch, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }

        PeopleList.Clear();
        foreach (var p in list) PeopleList.Add(p);
    }

    public async Task AddQuickPersonAsync(string fullName, string? phoneRaw, int? bdayDay, int? bdayMonth)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return;
        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var person = new Person
        {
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
        using var db = _vaultSession.CreateDbContext();
        var evs = (await db.ScheduleEvents.AsNoTracking().Where(e => !e.IsCancelled).ToListAsync())
            .OrderBy(e => e.StartAtUtc).ToList();
        var tks = await db.TodoTasks.AsNoTracking().OrderBy(t => t.IsCompleted).ThenBy(t => t.DueDate).ToListAsync();

        EventsList.Clear();
        foreach (var e in evs) EventsList.Add(e);
        TasksList.Clear();
        foreach (var t in tks) TasksList.Add(t);
    }

    public async Task AddQuickTaskAsync(string title, DateOnly? dueDate)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        using var db = _vaultSession.CreateDbContext();
        db.TodoTasks.Add(new TodoTask
        {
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
            var accs = await db.PaymentAccounts.AsNoTracking().OrderBy(a => a.Name).ToListAsync();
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
        InsufficiencyWarning = report.FirstInsufficientDate.HasValue
            ? $"Alerta: saldo insuficiente em {report.FirstInsufficientDate.Value:dd/MM/yyyy} (deficit de {DomainPrimitives.FormatBrl(report.FirstInsufficientDeficitCents)})"
            : "Sem insuficiencia prevista no periodo.";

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
        var list = await db.Subscriptions.Include(s => s.History).AsNoTracking().OrderBy(s => s.NextRenewalDate).ToListAsync();
        SubscriptionsList.Clear();
        foreach (var s in list) SubscriptionsList.Add(s);
    }

    public async Task LoadNotesAsync()
    {
        using (var db = _vaultSession.CreateDbContext())
        {
            var groups = await db.NoteGroups.AsNoTracking().OrderBy(g => g.SortOrder).ToListAsync();
            NoteGroups.Clear();
            foreach (var g in groups) NoteGroups.Add(g);
        }

        var notes = await _notesService.SearchAsync(NotesSearch);
        NotesList.Clear();
        foreach (var n in notes) NotesList.Add(n);
    }

    public async Task LoadAlertsAsync()
    {
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlerts.Clear();
        foreach (var a in active) ActiveAlerts.Add(a);

        using var db = _vaultSession.CreateDbContext();
        var history = (await db.AlertHistoryEntries.AsNoTracking().ToListAsync())
            .OrderByDescending(h => h.OccurredAtUtc)
            .Take(100)
            .ToList();
        AlertHistory.Clear();
        foreach (var h in history) AlertHistory.Add(h);
    }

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
        StatusMessage = res.IsSuccess ? "Dispensa desfeita." : res.ErrorMessage;
        await LoadAlertsAsync();
    }

    public async Task LoadSettingsAsync()
    {
        using var db = _vaultSession.CreateDbContext();
        Settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync() ?? new VaultSettings();
        var accs = await db.ConnectedAccounts.AsNoTracking().ToListAsync();
        ConnectedAccounts.Clear();
        foreach (var a in accs) ConnectedAccounts.Add(a);

        var muted = await db.People.AsNoTracking().Where(p => p.MuteBirthdays).OrderBy(p => p.FullName).ToListAsync();
        MutedPeople.Clear();
        foreach (var p in muted) MutedPeople.Add(p);
    }

    public async Task SaveSettingsAsync(VaultSettings updated)
    {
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
            existing.BackupDirectory = updated.BackupDirectory;
        }
        await db.SaveChangesAsync();
        Settings = updated;
        StatusMessage = "Configuracoes salvas.";
    }

    public async Task<Result<string>> CreateBackupAsync()
    {
        var res = await _vaultSession.CreateEncryptedBackupAsync(Settings.BackupDirectory);
        StatusMessage = res.IsSuccess ? $"Backup criado em: {res.Value}" : res.ErrorMessage;
        return res;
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
        var msg = $"Importacao '{summary.FormatName}': {created} novos, {summary.ExistingLinkCount} existentes, {summary.PossibleDuplicateCount} para revisao.";
        StatusMessage = msg;
        return msg;
    }
}
