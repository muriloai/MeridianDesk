using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Infrastructure.Finance;

namespace MeridianDesk.App.ViewModels;

/// <summary>
/// Child ViewModel for the Finance module, owning period state, projections,
/// and CSV/JSON export without direct DbContext or window dependencies.
/// </summary>
public sealed partial class FinanceViewModel : ObservableObject
{
    private readonly FinanceService _financeService;
    private readonly TimeProvider _timeProvider;
    private readonly ActionExecutionGate _actionGate;
    private readonly Action<string> _setStatus;
    private readonly Func<Task> _refreshPendingTransfers;
    private readonly Func<IEnumerable<PaymentAccount>, IEnumerable<PaymentAccount>> _filterPaymentAccounts;
    private readonly Func<OwnerSelection?> _getCreationOwnerSelection;
    private readonly Func<bool> _canAutoReloadOnSearch;
    private readonly Action<bool>? _openBalanceIncomeModal;
    private readonly Action? _openNewAccountModal;
    private readonly Func<Task>? _openNewPurchaseModal;
    private readonly Action<PaymentAccount?>? _requestDeletePaymentAccount;
    private readonly Action<FinancialObligation?>? _requestDeleteObligation;
    private readonly Func<object?, Task>? _requestTransferRecord;
    private readonly Func<bool> _getShowOwnerBadges;
    private readonly Func<IReadOnlySet<Guid>> _getPendingTransferRecordIds;

    [ObservableProperty] private int _selectedYear;
    [ObservableProperty] private int _selectedMonth;
    [ObservableProperty] private bool _includeExpectedIncomes = true;
    [ObservableProperty] private string _expectedIncomesToggleLabel = Strings.VM_PromisesIncluded;
    [ObservableProperty] private string _search = string.Empty;
    [ObservableProperty] private string _availableBalanceDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private string _overdueDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private string _expectedIncomeDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private string _obligationsDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private string _projectedEndDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private string _lowestBalanceDisplay = DomainPrimitives.FormatCurrency(0);
    [ObservableProperty] private string _coverageSummary = string.Empty;
    [ObservableProperty] private bool _hasActivityInMonth;
    [ObservableProperty] private bool _hasInsufficiencyWarning;
    [ObservableProperty] private string _insufficiencyWarning = Strings.VM_NoDeficitInPeriod;
    [ObservableProperty] private string _purchasePreviewText = string.Empty;
    [ObservableProperty] private string _cyclePreviewText = string.Empty;

    public ObservableCollection<AccountGroupSummary> Groups { get; } = [];
    public ObservableCollection<PaymentAccount> PaymentAccounts { get; } = [];
    public ObservableCollection<FinanceCashFlowDayBar> DailyBars { get; } = [];
    public ObservableCollection<ConnectedAccount> ConnectedAccounts { get; }

    public bool ShowOwnerBadges => _getShowOwnerBadges();
    public IReadOnlySet<Guid> PendingTransferRecordIds => _getPendingTransferRecordIds();

    public FinanceViewModel(
        FinanceService financeService,
        TimeProvider timeProvider,
        ActionExecutionGate? actionGate = null,
        Action<string>? setStatus = null,
        Func<Task>? refreshPendingTransfers = null,
        Func<IEnumerable<PaymentAccount>, IEnumerable<PaymentAccount>>? filterPaymentAccounts = null,
        Func<OwnerSelection?>? getCreationOwnerSelection = null,
        Func<bool>? canAutoReloadOnSearch = null,
        Action<bool>? openBalanceIncomeModal = null,
        Action? openNewAccountModal = null,
        Func<Task>? openNewPurchaseModal = null,
        Action<PaymentAccount?>? requestDeletePaymentAccount = null,
        Action<FinancialObligation?>? requestDeleteObligation = null,
        Func<object?, Task>? requestTransferRecord = null,
        Func<bool>? getShowOwnerBadges = null,
        ObservableCollection<ConnectedAccount>? connectedAccounts = null,
        Func<IReadOnlySet<Guid>>? getPendingTransferRecordIds = null)
    {
        _financeService = financeService;
        _timeProvider = timeProvider;
        _actionGate = actionGate ?? new ActionExecutionGate();
        _setStatus = setStatus ?? (_ => { });
        _refreshPendingTransfers = refreshPendingTransfers ?? (() => Task.CompletedTask);
        _filterPaymentAccounts = filterPaymentAccounts ?? (items => items);
        _getCreationOwnerSelection = getCreationOwnerSelection ?? (() => null);
        _canAutoReloadOnSearch = canAutoReloadOnSearch ?? (() => false);
        _openBalanceIncomeModal = openBalanceIncomeModal;
        _openNewAccountModal = openNewAccountModal;
        _openNewPurchaseModal = openNewPurchaseModal;
        _requestDeletePaymentAccount = requestDeletePaymentAccount;
        _requestDeleteObligation = requestDeleteObligation;
        _requestTransferRecord = requestTransferRecord;
        _getShowOwnerBadges = getShowOwnerBadges ?? (() => false);
        ConnectedAccounts = connectedAccounts ?? [];
        _getPendingTransferRecordIds = getPendingTransferRecordIds ?? (() => new HashSet<Guid>());

        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        SelectedYear = today.Year;
        SelectedMonth = today.Month;
    }

    public string DefaultExportFileName => $"meridian-financeiro-{SelectedYear}-{SelectedMonth:D2}.csv";

    public void NotifyShellBindingsChanged()
    {
        OnPropertyChanged(nameof(ShowOwnerBadges));
        OnPropertyChanged(nameof(PendingTransferRecordIds));
    }

    public void ClearSensitiveState()
    {
        Groups.Clear();
        DailyBars.Clear();
        PaymentAccounts.Clear();
    }

    partial void OnIncludeExpectedIncomesChanged(bool value)
    {
        ExpectedIncomesToggleLabel = value ? Strings.VM_PromisesIncluded : Strings.VM_PromisesHidden;
    }

    partial void OnSearchChanged(string value)
    {
        if (_canAutoReloadOnSearch())
        {
            _ = LoadAsync();
        }
    }

    public async Task LoadAsync()
    {
        var accounts = _filterPaymentAccounts(await _financeService.GetPaymentAccountsAsync());
        PaymentAccounts.Clear();
        foreach (var account in accounts)
            PaymentAccounts.Add(account);

        var report = await _financeService.BuildMonthlyProjectionAsync(
            SelectedYear, SelectedMonth, IncludeExpectedIncomes, Search);

        AvailableBalanceDisplay = DomainPrimitives.FormatCurrency(report.AvailableBalanceCents);
        OverdueDisplay = DomainPrimitives.FormatCurrency(report.OverdueCents);
        ExpectedIncomeDisplay = DomainPrimitives.FormatCurrency(report.ExpectedIncomeCents);
        ObligationsDisplay = DomainPrimitives.FormatCurrency(report.TotalObligationsCents);
        ProjectedEndDisplay = DomainPrimitives.FormatCurrency(report.ProjectedEndBalanceCents);
        LowestBalanceDisplay = DomainPrimitives.FormatCurrency(report.LowestProjectedBalanceCents);
        HasInsufficiencyWarning = report.FirstInsufficientDate.HasValue;
        InsufficiencyWarning = report.FirstInsufficientDate.HasValue
            ? Strings.Format(Strings.VM_CashAlertFormat, report.FirstInsufficientDate.Value, DomainPrimitives.FormatCurrency(report.FirstInsufficientDeficitCents))
            : Strings.VM_CashBalanced;

        CoverageSummary = report.FirstInsufficientDate.HasValue
            ? Strings.Format(Strings.VM_OverdraftRiskFormat, report.FirstInsufficientDate.Value, DomainPrimitives.FormatCurrency(report.FirstInsufficientDeficitCents))
            : report.TotalObligationsCents > 0
                ? Strings.Format(Strings.VM_FullCoverageFormat, DomainPrimitives.FormatCurrency(report.LowestProjectedBalanceCents))
                : Strings.VM_NoDueDatesThisMonth;

        DailyBars.Clear();
        var maxVol = report.DailyTimeline.Count == 0
            ? 1L
            : Math.Max(1L, report.DailyTimeline.Max(d => Math.Max(d.OutflowCents, d.InflowCents)));
        HasActivityInMonth = report.DailyTimeline.Any(d => d.OutflowCents > 0 || d.InflowCents > 0);

        foreach (var pt in report.DailyTimeline)
        {
            var outH = pt.OutflowCents > 0 ? Math.Max(6.0, (double)pt.OutflowCents / maxVol * 64.0) : 0.0;
            var inH = pt.InflowCents > 0 ? Math.Max(6.0, (double)pt.InflowCents / maxVol * 64.0) : 0.0;
            var tip = Strings.Format(
                Strings.VM_CashBarTooltipFormat,
                pt.Date,
                DomainPrimitives.FormatCurrency(pt.InflowCents),
                DomainPrimitives.FormatCurrency(pt.OutflowCents),
                DomainPrimitives.FormatCurrency(pt.RunningBalanceCents));
            DailyBars.Add(new FinanceCashFlowDayBar(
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

        Groups.Clear();
        foreach (var group in report.GroupedByCollector)
            Groups.Add(group);
        await _refreshPendingTransfers();
    }

    [RelayCommand]
    public async Task PreviousMonthAsync()
    {
        var d = new DateOnly(SelectedYear, SelectedMonth, 1).AddMonths(-1);
        SelectedYear = d.Year;
        SelectedMonth = d.Month;
        await LoadAsync();
    }

    [RelayCommand]
    public async Task NextMonthAsync()
    {
        var d = new DateOnly(SelectedYear, SelectedMonth, 1).AddMonths(1);
        SelectedYear = d.Year;
        SelectedMonth = d.Month;
        await LoadAsync();
    }

    [RelayCommand]
    public async Task ToggleIncludeExpectedIncomesAsync()
    {
        IncludeExpectedIncomes = !IncludeExpectedIncomes;
        await LoadAsync();
    }

    [RelayCommand]
    public Task SettleObligationFullAsync(Guid obligationId) =>
        _actionGate.TryRunAsync($"finance:settle:{obligationId:N}", async () =>
        {
            var res = await _financeService.SettleObligationFullAsync(
                obligationId,
                DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime));
            _setStatus(res.IsSuccess ? Strings.Mod_SettlementRecorded : (res.ErrorMessage ?? Strings.Error_UnexpectedOperation));
            await LoadAsync();
        });

    [RelayCommand]
    public Task SettleAccountGroupFullAsync(AccountGroupSummary group)
    {
        var ids = group.Obligations.Where(o => !o.IsSettled).Select(o => o.Id).ToList();
        if (ids.Count == 0 || group.TotalRemainingCents <= 0)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"finance:settle-group:{group.PaymentAccountId:N}", async () =>
        {
            var res = await _financeService.SettleInvoiceBatchAsync(
                ids,
                group.TotalRemainingCents,
                DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime),
                Strings.Format(Strings.Mod_InvoicePaymentNoteFormat, group.AccountName));
            _setStatus(res.IsSuccess ? Strings.Format(Strings.Mod_InvoiceSettledStatusFormat, group.AccountName) : (res.ErrorMessage ?? Strings.Error_UnexpectedOperation));
            await LoadAsync();
        });
    }

    [RelayCommand]
    public async Task<Result<FinanceExportResult>> ExportPeriodAsync(string? csvDestinationPath)
    {
        if (string.IsNullOrWhiteSpace(csvDestinationPath))
            return Result<FinanceExportResult>.Fail(Strings.Finance_ExportInvalidPath);

        Result<FinanceExportResult> result = Result<FinanceExportResult>.Fail(Strings.Finance_ExportWriteFailed);
        var started = await _actionGate.TryRunAsync("finance:export", async () =>
        {
            result = await _financeService.ExportPeriodToFilesAsync(SelectedYear, SelectedMonth, csvDestinationPath);
            _setStatus(result.IsSuccess ? Strings.MainWin_CsvJsonExported : (result.ErrorMessage ?? Strings.Finance_ExportWriteFailed));
        });

        if (!started)
            return Result<FinanceExportResult>.Fail(Strings.Finance_ExportWriteFailed);

        return result;
    }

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
            Description = Strings.Common_Preview,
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
            ? Strings.Format(Strings.Mod_FirstInstallmentFormat, DomainPrimitives.FormatCurrency(first.AmountCents), first.DueDate, DomainPrimitives.FormatCurrency(last.AmountCents), last.DueDate)
            : Strings.Format(Strings.Mod_FirstChargeFormat, DomainPrimitives.FormatCurrency(first.AmountCents), first.DueDate);
    }

    public async Task AddPaymentAccountAsync(
        string name,
        PaymentAccountKind kind,
        int dueDay,
        ClosingRuleKind closingRule,
        int closingValue,
        ClosingDayPurchaseRule closingDayBehavior)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        var acc = await _financeService.CreatePaymentAccountAsync(
            name, kind, dueDay, closingRule, closingValue, closingDayBehavior, _getCreationOwnerSelection());

        var cycles = BillingCycleCalculator.PreviewNextCycles(acc, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime), 3);
        CyclePreviewText = Strings.Modal_NextCyclesPrefix + string.Join(" | ", cycles.Select(c => Strings.Format(Strings.Modal_CycleCloseDueFormat, c.ClosingDate, c.DueDate)));

        await LoadAsync();
        _setStatus(Strings.Format(Strings.Mod_AccountCreatedFormat, acc.Name));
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
        if (string.IsNullOrWhiteSpace(description) || totalCents <= 0)
            return;
        await _financeService.CreatePurchaseAsync(
            description, totalCents, purchaseDate, vendorName, accountId, modality, installments,
            explicitSingleDueDate: explicitDueDate);
        await LoadAsync();
        _setStatus(Strings.Mod_PurchaseRecorded);
    }

    public async Task SetInitialBalanceAsync(long amountCents, DateOnly asOfDate)
    {
        await _financeService.RecordInitialBalanceAsync(amountCents, asOfDate, _getCreationOwnerSelection());
        await LoadAsync();
        _setStatus(Strings.Mod_OpeningBalanceRecorded);
    }

    public async Task AddExpectedIncomeAsync(string description, long amountCents, DateOnly expectedDate)
    {
        if (string.IsNullOrWhiteSpace(description) || amountCents <= 0)
            return;
        await _financeService.AddExpectedIncomeAsync(description, amountCents, expectedDate, _getCreationOwnerSelection());
        await LoadAsync();
        _setStatus(Strings.Mod_ExpectedIncomeSaved);
    }

    public async Task AdjustObligationDueDateAsync(Guid obligationId, DateOnly newDueDate)
    {
        var res = await _financeService.AdjustObligationDatesAsync(obligationId, newDueDate);
        _setStatus(res.IsSuccess ? Strings.Format(Strings.Mod_DueDateAdjustedFormat, newDueDate) : (res.ErrorMessage ?? Strings.Error_UnexpectedOperation));
        await LoadAsync();
    }

    [RelayCommand]
    private void OpenBalanceIncomeModal(bool asIncome = false) => _openBalanceIncomeModal?.Invoke(asIncome);

    [RelayCommand]
    private void OpenNewAccountModal() => _openNewAccountModal?.Invoke();

    [RelayCommand]
    private Task OpenNewPurchaseModalAsync() => _openNewPurchaseModal?.Invoke() ?? Task.CompletedTask;

    [RelayCommand]
    private void RequestDeletePaymentAccount(PaymentAccount? account) => _requestDeletePaymentAccount?.Invoke(account);

    [RelayCommand]
    private void RequestDeleteObligation(FinancialObligation? obligation) => _requestDeleteObligation?.Invoke(obligation);

    [RelayCommand]
    private Task RequestTransferRecordAsync(object? item) => _requestTransferRecord?.Invoke(item) ?? Task.CompletedTask;
}
