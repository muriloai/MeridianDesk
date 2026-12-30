using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Finance;

public sealed record FinanceExportResult(string CsvPath, string JsonPath);

public sealed record DailyCashFlowPoint(
    DateOnly Date,
    int DayNumber,
    long OutflowCents,
    long InflowCents,
    long RunningBalanceCents,
    bool IsDeficit);

public sealed record AccountGroupSummary(
    Guid PaymentAccountId,
    string AccountName,
    PaymentAccountKind Kind,
    long TotalRemainingCents,
    IReadOnlyList<FinancialObligation> Obligations);

public sealed record MonthlyProjectionReport(
    int Year,
    int Month,
    long AvailableBalanceCents,
    long OverdueCents,
    long ExpectedIncomeCents,
    long TotalObligationsCents,
    long ProjectedEndBalanceCents,
    long LowestProjectedBalanceCents,
    DateOnly? FirstInsufficientDate,
    long FirstInsufficientDeficitCents,
    bool IncludedExpectedIncomes,
    IReadOnlyList<AccountGroupSummary> GroupedByCollector,
    IReadOnlyList<DailyCashFlowPoint> DailyTimeline);

public sealed class FinanceService(
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    IContextService? contexts = null,
    AccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? mutationCoordinator = null)
{
    private readonly SessionLockCoordinators _locks = new(operationCoordinator, mutationCoordinator);
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;

    private static async Task<HashSet<Guid>> CollectTransferAccountIdsAsync(
        MeridianDeskDbContext db, IReadOnlyCollection<Guid> recordIds, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid>();
        if (recordIds.Count == 0)
            return ids;
        var active = await db.RecordTransferOperations.AsNoTracking()
            .Where(op => op.RecordKind == TransferRecordKind.Finance && recordIds.Contains(op.RecordId) &&
                         op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
            .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
            .ToListAsync(cancellationToken);
        foreach (var item in active)
        {
            if (item.SourceAccountId is Guid source)
                ids.Add(source);
            if (item.DestinationAccountId is Guid dest)
                ids.Add(dest);
        }
        return ids;
    }

    private Task<IAsyncDisposable> AcquireFinanceRecordMutationAsync(Guid obligationId, CancellationToken cancellationToken) =>
        _locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var owner = await db.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == obligationId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(ct);
                var accounts = await CollectTransferAccountIdsAsync(db, [obligationId], ct);
                if (owner is Guid ownerId)
                    accounts.Add(ownerId);
                return new MutationLockPlan<bool>(accounts, [(TransferRecordKind.Finance, obligationId)], true);
            },
            (expected, current) => current.AccountIds.IsSubsetOf(expected.AccountIds),
            MeridianDesk.Core.Resources.Strings.Finance_ObligationOwnerChanged,
            cancellationToken: cancellationToken);

    private Task<IAsyncDisposable> AcquireExpectedIncomeMutationAsync(Guid expectedIncomeId, CancellationToken cancellationToken) =>
        _locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var owner = await db.ExpectedIncomes.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == expectedIncomeId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(ct);
                HashSet<Guid> accounts = owner is Guid id ? [id] : [];
                return new MutationLockPlan<Guid?>(accounts, [(TransferRecordKind.Finance, expectedIncomeId)], owner);
            },
            (expected, current) => expected.Snapshot == current.Snapshot,
            MeridianDesk.Core.Resources.Strings.Finance_IncomeOwnerChanged,
            cancellationToken: cancellationToken);

    private Task<IAsyncDisposable> AcquirePaymentAccountMutationAsync(Guid paymentAccountId, CancellationToken cancellationToken) =>
        _locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var owner = await db.PaymentAccounts.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == paymentAccountId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(ct);
                var obligationIds = await db.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => item.PaymentAccountId == paymentAccountId).Select(item => item.Id)
                    .OrderBy(id => id).ToListAsync(ct);
                HashSet<Guid> accounts = owner is Guid id ? [id] : [];
                var keys = obligationIds.Append(paymentAccountId)
                    .Select(id => (TransferRecordKind.Finance, id)).ToArray();
                return new MutationLockPlan<(Guid? Owner, List<Guid> ObligationIds)>(accounts, keys, (owner, obligationIds));
            },
            (expected, current) =>
                expected.Snapshot.Owner == current.Snapshot.Owner &&
                expected.Snapshot.ObligationIds.SequenceEqual(current.Snapshot.ObligationIds),
            MeridianDesk.Core.Resources.Strings.Finance_PaymentAccountChanged,
            cancellationToken: cancellationToken);

    private Task<IAsyncDisposable> AcquireFinanceBatchMutationAsync(IReadOnlyCollection<Guid> obligationIds, CancellationToken cancellationToken) =>
        _locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var owners = await db.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => obligationIds.Contains(item.Id))
                    .ToDictionaryAsync(item => item.Id, item => item.OwnerAccountId, ct);
                var accounts = owners.Values.OfType<Guid>().ToHashSet();
                var keys = obligationIds.Select(id => (TransferRecordKind.Finance, id)).ToArray();
                return new MutationLockPlan<Dictionary<Guid, Guid?>>(accounts, keys, owners);
            },
            (expected, current) =>
                expected.Snapshot.Count == current.Snapshot.Count &&
                expected.Snapshot.All(pair =>
                    current.Snapshot.TryGetValue(pair.Key, out var owner) && owner == pair.Value),
            MeridianDesk.Core.Resources.Strings.Finance_BatchOwnerChanged,
            cancellationToken: cancellationToken);
    public async Task<Purchase> CreatePurchaseAsync(
        string description,
        long totalAmountCents,
        DateOnly purchaseDate,
        string? vendorName,
        Guid paymentAccountId,
        PurchaseModality modality,
        int installmentCount = 1,
        RecurrenceUnit? recurrenceUnit = null,
        int? recurrenceInterval = null,
        DateOnly? recurrenceEndDate = null,
        DateOnly? explicitSingleDueDate = null,
        CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquirePaymentAccountMutationAsync(paymentAccountId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var account = await db.PaymentAccounts.InContext(Scope).FirstOrDefaultAsync(a => a.Id == paymentAccountId, cancellationToken)
            ?? throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Finance_AccountOrMethodNotFound);

        account.LastUsedAtUtc = now;

        var purchase = new Purchase
        {
            Description = description.Trim(),
            OwnerAccountId = account.OwnerAccountId,
            VendorName = string.IsNullOrWhiteSpace(vendorName) ? null : vendorName.Trim(),
            PaymentAccountId = paymentAccountId,
            TotalAmountCents = totalAmountCents,
            PurchaseDate = purchaseDate,
            Modality = modality,
            InstallmentCount = installmentCount,
            RecurrenceUnit = recurrenceUnit,
            RecurrenceInterval = recurrenceInterval,
            RecurrenceEndDate = recurrenceEndDate,
            CreatedAtUtc = now
        };
        db.Purchases.Add(purchase);

        var obligations = BillingCycleCalculator.BuildObligationsForPurchase(purchase, account, explicitSingleDueDate);
        foreach (var obligation in obligations)
            obligation.OwnerAccountId = purchase.OwnerAccountId;
        db.FinancialObligations.AddRange(obligations);

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return purchase;
    }

    public async Task<Result> AdjustObligationDatesAsync(
        Guid obligationId,
        DateOnly newDueDate,
        DateOnly? newClosingDate = null,
        bool confirmCycle = true,
        CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireFinanceRecordMutationAsync(obligationId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var ob = await db.FinancialObligations.InContext(Scope).FirstOrDefaultAsync(o => o.Id == obligationId, cancellationToken);
        if (ob is null)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_ObligationNotFound);

        ob.DueDate = newDueDate;
        ob.InvoiceReferenceMonth = new DateOnly(newDueDate.Year, newDueDate.Month, 1);
        if (newClosingDate.HasValue)
            ob.CycleClosingDate = newClosingDate;
        ob.IsProjectedDate = false;
        ob.IsCycleConfirmed = confirmCycle;
        ob.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> SettleObligationAsync(
        Guid obligationId,
        long paidAmountCents,
        DateOnly settledDate,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (paidAmountCents <= 0)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_PaidAmountPositive);

        await using var mutation = await AcquireFinanceRecordMutationAsync(obligationId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var ob = await db.FinancialObligations.InContext(Scope).FirstOrDefaultAsync(o => o.Id == obligationId, cancellationToken);
        if (ob is null)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_ObligationNotFound);
        if (paidAmountCents > ob.RemainingCents)
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_AmountExceedsRemaining);
        }

        ob.PaidAmountCents += paidAmountCents;
        ob.UpdatedAtUtc = timeProvider.GetUtcNow();
        db.SettlementEntries.Add(new SettlementEntry
        {
            OwnerAccountId = ob.OwnerAccountId,
            Kind = SettlementKind.ObligationPayment,
            FinancialObligationId = ob.Id,
            SettledDate = settledDate,
            AmountCents = paidAmountCents,
            Note = note,
            CreatedAtUtc = timeProvider.GetUtcNow()
        });

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> SettleInvoiceBatchAsync(
        IReadOnlyList<Guid> obligationIds,
        long totalPaymentCents,
        DateOnly settledDate,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (totalPaymentCents <= 0)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_PaidAmountPositive);

        await using var mutation = await AcquireFinanceBatchMutationAsync(obligationIds, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var obligations = await db.FinancialObligations.InContext(Scope)
            .Where(o => obligationIds.Contains(o.Id) && !o.IsCancelled)
            .OrderBy(o => o.DueDate)
            .ThenBy(o => o.InstallmentNumber)
            .ToListAsync(cancellationToken);

        if (obligations.Count == 0)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_NoObligationSelected);

        var batchId = Guid.NewGuid();
        var remainingToApply = totalPaymentCents;
        var now = timeProvider.GetUtcNow();

        foreach (var ob in obligations)
        {
            if (remainingToApply <= 0)
                break;
            var open = ob.RemainingCents;
            if (open <= 0)
                continue;

            var apply = Math.Min(open, remainingToApply);
            ob.PaidAmountCents += apply;
            ob.UpdatedAtUtc = now;
            remainingToApply -= apply;

            db.SettlementEntries.Add(new SettlementEntry
            {
                OwnerAccountId = ob.OwnerAccountId,
                Kind = SettlementKind.ObligationPayment,
                FinancialObligationId = ob.Id,
                BatchInvoicePaymentId = batchId,
                SettledDate = settledDate,
                AmountCents = apply,
                Note = note ?? MeridianDesk.Core.Resources.Strings.Finance_InvoicePaymentNote,
                CreatedAtUtc = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ReceiveIncomeAsync(
        Guid expectedIncomeId,
        long receivedAmountCents,
        DateOnly settledDate,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (receivedAmountCents <= 0)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_ReceivedAmountPositive);

        await using var mutation = await AcquireExpectedIncomeMutationAsync(expectedIncomeId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var income = await db.ExpectedIncomes.InContext(Scope).FirstOrDefaultAsync(i => i.Id == expectedIncomeId, cancellationToken);
        if (income is null)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_ExpectedIncomeNotFound);

        income.ReceivedAmountCents += receivedAmountCents;
        db.SettlementEntries.Add(new SettlementEntry
        {
            OwnerAccountId = income.OwnerAccountId,
            Kind = SettlementKind.IncomeReceipt,
            ExpectedIncomeId = income.Id,
            SettledDate = settledDate,
            AmountCents = receivedAmountCents,
            Note = note,
            CreatedAtUtc = timeProvider.GetUtcNow()
        });

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<MonthlyProjectionReport> BuildMonthlyProjectionAsync(
        int year,
        int month,
        bool includeExpectedIncomes = true,
        string? searchText = null,
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        var periodStart = new DateOnly(year, month, 1);
        var periodEnd = new DateOnly(year, month, DateTime.DaysInMonth(year, month));

        using var db = vaultSession.CreateDbContext();
        var accounts = await db.PaymentAccounts.InContext(Scope).AsNoTracking().ToDictionaryAsync(a => a.Id, cancellationToken);
        var snapshots = await db.BalanceSnapshots.InContext(Scope).AsNoTracking().OrderByDescending(s => s.AsOfDate).ToListAsync(cancellationToken);
        var settlements = await db.SettlementEntries.InContext(Scope).AsNoTracking().ToListAsync(cancellationToken);
        var allObligations = await db.FinancialObligations.InContext(Scope).AsNoTracking().Where(o => !o.IsCancelled).ToListAsync(cancellationToken);
        var allIncomes = await db.ExpectedIncomes.InContext(Scope).AsNoTracking().Where(i => !i.IsCancelled).ToListAsync(cancellationToken);

        // Each owner has an independent balance baseline. A snapshot in one Google
        // account must never suppress settlements belonging to another account.
        var balanceOwners = snapshots.Select(s => s.OwnerAccountId)
            .Concat(settlements.Select(s => s.OwnerAccountId))
            .Distinct();
        var availableBalance = balanceOwners.Sum(ownerId =>
        {
            var latestSnapshot = snapshots
                .Where(s => s.OwnerAccountId == ownerId && s.AsOfDate <= periodEnd)
                .OrderByDescending(s => s.AsOfDate)
                .FirstOrDefault();
            var baseDate = latestSnapshot?.AsOfDate ?? DateOnly.MinValue;
            var ownerSettlements = settlements.Where(s => s.OwnerAccountId == ownerId &&
                s.SettledDate >= baseDate && s.SettledDate <= periodEnd);
            var realizedIn = ownerSettlements
                .Where(s => s.Kind == SettlementKind.IncomeReceipt)
                .Sum(s => s.AmountCents);
            var realizedOut = ownerSettlements
                .Where(s => s.Kind == SettlementKind.ObligationPayment)
                .Sum(s => s.AmountCents);
            return (latestSnapshot?.AmountCents ?? 0) + realizedIn - realizedOut;
        });

        var periodObligations = allObligations
            .Where(o => o.DueDate >= periodStart && o.DueDate <= periodEnd)
            .Where(o => string.IsNullOrWhiteSpace(searchText) ||
                        o.Description.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                        (o.VendorName?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(o => o.DueDate)
            .ThenBy(o => o.InstallmentNumber)
            .ToList();

        var overdueCents = allObligations
            .Where(o => !o.IsSettled && o.DueDate < today)
            .Sum(o => o.RemainingCents);

        var periodExpectedIncomes = allIncomes
            .Where(i => !i.IsCancelled && i.ExpectedDate >= periodStart && i.ExpectedDate <= periodEnd && i.RemainingCents > 0)
            .ToList();

        var expectedIncomeTotal = includeExpectedIncomes ? periodExpectedIncomes.Sum(i => i.RemainingCents) : 0;
        var totalObligationsRemaining = periodObligations.Sum(o => o.RemainingCents);

        // Daily cash-flow simulation to find insufficiency dates and build daily chart series
        var runningBalance = availableBalance;
        var lowestBalance = availableBalance;
        DateOnly? firstInsufficientDate = null;
        long firstDeficit = 0;
        var dailyTimeline = new List<DailyCashFlowPoint>(periodEnd.Day);

        for (var day = periodStart; day <= periodEnd; day = day.AddDays(1))
        {
            var inflow = includeExpectedIncomes
                ? periodExpectedIncomes.Where(i => i.ExpectedDate == day).Sum(i => i.RemainingCents)
                : 0L;
            var outflow = periodObligations.Where(o => o.DueDate == day).Sum(o => o.RemainingCents);

            runningBalance += inflow;
            runningBalance -= outflow;

            if (runningBalance < lowestBalance)
            {
                lowestBalance = runningBalance;
            }

            if (runningBalance < 0 && firstInsufficientDate is null)
            {
                firstInsufficientDate = day;
                firstDeficit = Math.Abs(runningBalance);
            }

            dailyTimeline.Add(new DailyCashFlowPoint(
                day,
                day.Day,
                outflow,
                inflow,
                runningBalance,
                runningBalance < 0));
        }

        var grouped = periodObligations
            .GroupBy(o => o.PaymentAccountId)
            .Select(g =>
            {
                accounts.TryGetValue(g.Key, out var acc);
                return new AccountGroupSummary(
                    g.Key,
                    acc?.Name ?? "Conta",
                    acc?.Kind ?? PaymentAccountKind.StandaloneAccount,
                    g.Sum(x => x.RemainingCents),
                    g.ToList());
            })
            .OrderByDescending(g => g.TotalRemainingCents)
            .ToList();

        return new MonthlyProjectionReport(
            year,
            month,
            availableBalance,
            overdueCents,
            expectedIncomeTotal,
            totalObligationsRemaining,
            runningBalance,
            lowestBalance,
            firstInsufficientDate,
            firstDeficit,
            includeExpectedIncomes,
            grouped,
            dailyTimeline);
    }

    public async Task<(string Csv, string Json)> ExportPeriodAsync(
        int year,
        int month,
        CancellationToken cancellationToken = default)
    {
        var report = await BuildMonthlyProjectionAsync(year, month, includeExpectedIncomes: true, cancellationToken: cancellationToken);
        var sb = new StringBuilder();
        sb.AppendLine(MeridianDesk.Core.Resources.Strings.Finance_ExportCsvWarning);
        sb.AppendLine(MeridianDesk.Core.Resources.Strings.Finance_ExportCsvHeader);

        foreach (var group in report.GroupedByCollector)
        {
            foreach (var ob in group.Obligations)
            {
                var amount = (ob.AmountCents / 100m).ToString("F2", CultureInfo.InvariantCulture);
                var paid = (ob.PaidAmountCents / 100m).ToString("F2", CultureInfo.InvariantCulture);
                var rem = (ob.RemainingCents / 100m).ToString("F2", CultureInfo.InvariantCulture);
                var line = MeridianDesk.Infrastructure.DataTransfer.CsvCodec.Write(
                    [],
                    [[group.AccountName, ob.Description, ob.VendorName ?? string.Empty, ob.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), amount, paid, rem]],
                    delimiter: ';');
                // CsvCodec.Write writes header line first; take only the data line.
                var dataLine = line.TrimStart('\r', '\n').TrimEnd('\r', '\n');
                sb.AppendLine(dataLine);
            }
        }

        var json = JsonSerializer.Serialize(new
        {
            Warning = MeridianDesk.Core.Resources.Strings.Finance_ExportJsonWarning,
            report.Year,
            report.Month,
            report.AvailableBalanceCents,
            report.ProjectedEndBalanceCents,
            report.FirstInsufficientDate,
            report.FirstInsufficientDeficitCents,
            Groups = report.GroupedByCollector
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        return (sb.ToString(), json);
    }

    public async Task<IReadOnlyList<PaymentAccount>> GetPaymentAccountsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.PaymentAccounts.InContext(Scope)
            .AsNoTracking()
            .OrderBy(a => a.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<PaymentAccount> CreatePaymentAccountAsync(
        string name,
        PaymentAccountKind kind,
        int dueDay,
        ClosingRuleKind closingRule,
        int closingValue,
        ClosingDayPurchaseRule closingDayBehavior,
        OwnerSelection? ownerSelection = null,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var ownerId = contexts is null ? null : await contexts.GetCreationOwnerAsync(ownerSelection, cancellationToken);
        var account = new PaymentAccount
        {
            OwnerAccountId = ownerId,
            Name = name.Trim(),
            Kind = kind,
            DueDayOfMonth = Math.Clamp(dueDay, 1, 31),
            ClosingRuleKind = closingRule,
            ClosingDayOrOffset = Math.Clamp(closingValue, 1, 31),
            ClosingDayBehavior = closingDayBehavior
        };
        db.PaymentAccounts.Add(account);
        await db.SaveChangesAsync(cancellationToken);
        return account;
    }

    public async Task RecordInitialBalanceAsync(
        long amountCents,
        DateOnly asOfDate,
        OwnerSelection? ownerSelection = null,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var ownerId = contexts is null ? null : await contexts.GetCreationOwnerAsync(ownerSelection, cancellationToken);
        db.BalanceSnapshots.Add(new BalanceSnapshot
        {
            OwnerAccountId = ownerId,
            AsOfDate = asOfDate,
            AmountCents = amountCents,
            CreatedAtUtc = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task AddExpectedIncomeAsync(
        string description,
        long amountCents,
        DateOnly expectedDate,
        OwnerSelection? ownerSelection = null,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var ownerId = contexts is null ? null : await contexts.GetCreationOwnerAsync(ownerSelection, cancellationToken);
        db.ExpectedIncomes.Add(new ExpectedIncome
        {
            OwnerAccountId = ownerId,
            Description = description.Trim(),
            AmountCents = amountCents,
            ExpectedDate = expectedDate
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Result> SettleObligationFullAsync(
        Guid obligationId,
        DateOnly settlementDate,
        CancellationToken cancellationToken = default)
    {
        long remaining;
        using (var db = vaultSession.CreateDbContext())
        {
            var ob = await db.FinancialObligations.InContext(Scope)
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == obligationId, cancellationToken);
            if (ob is null || ob.RemainingCents <= 0)
            {
                return Result.Fail(Strings.Finance_EntryNotFound);
            }
            remaining = ob.RemainingCents;
        }

        return await SettleObligationAsync(obligationId, remaining, settlementDate, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Generates CSV and JSON for the period, stages both in temporary files, and publishes them together.
    /// Rolls back or restores the first file if publishing the second fails.
    /// </summary>
    public async Task<Result<FinanceExportResult>> ExportPeriodToFilesAsync(
        int year,
        int month,
        string csvDestinationPath,
        bool overwriteExisting = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(csvDestinationPath))
        {
            return Result<FinanceExportResult>.Fail(Strings.Finance_ExportInvalidPath);
        }

        var csvPath = Path.GetFullPath(csvDestinationPath);
        var jsonPath = Path.ChangeExtension(csvPath, ".json");
        if (string.Equals(csvPath, jsonPath, StringComparison.OrdinalIgnoreCase))
        {
            jsonPath = csvPath + ".json";
        }

        if (!overwriteExisting && (File.Exists(csvPath) || File.Exists(jsonPath)))
        {
            return Result<FinanceExportResult>.Fail(Strings.Finance_ExportDestinationExists);
        }

        string csvContent;
        string jsonContent;
        try
        {
            (csvContent, jsonContent) = await ExportPeriodAsync(year, month, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("FinanceExport", "GenerateContent", ex);
            return Result<FinanceExportResult>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Finance_ExportWriteFailed));
        }

        var targetDir = Path.GetDirectoryName(csvPath);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return Result<FinanceExportResult>.Fail(Strings.Finance_ExportInvalidPath);
        }

        var token = Guid.NewGuid().ToString("N");
        var csvTempPath = Path.Combine(targetDir, $"{Path.GetFileName(csvPath)}.tmp-{token}");
        var jsonTempPath = Path.Combine(targetDir, $"{Path.GetFileName(jsonPath)}.tmp-{token}");
        var csvBackupPath = Path.Combine(targetDir, $"{Path.GetFileName(csvPath)}.bak-{token}");
        var jsonBackupPath = Path.Combine(targetDir, $"{Path.GetFileName(jsonPath)}.bak-{token}");

        var hadCsvBefore = false;
        var hadJsonBefore = false;
        var csvPublished = false;

        try
        {
            Directory.CreateDirectory(targetDir);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(csvTempPath, csvContent, utf8NoBom, cancellationToken);
            await File.WriteAllTextAsync(jsonTempPath, jsonContent, utf8NoBom, cancellationToken);

            if (!overwriteExisting && (File.Exists(csvPath) || File.Exists(jsonPath)))
            {
                return Result<FinanceExportResult>.Fail(Strings.Finance_ExportDestinationExists);
            }

            if (File.Exists(csvPath))
            {
                File.Copy(csvPath, csvBackupPath, overwrite: true);
                hadCsvBefore = true;
            }
            if (File.Exists(jsonPath))
            {
                File.Copy(jsonPath, jsonBackupPath, overwrite: true);
                hadJsonBefore = true;
            }

            File.Move(csvTempPath, csvPath, overwrite: overwriteExisting);
            csvPublished = true;
            File.Move(jsonTempPath, jsonPath, overwrite: overwriteExisting);

            return Result<FinanceExportResult>.Ok(new FinanceExportResult(csvPath, jsonPath));
        }
        catch (OperationCanceledException)
        {
            RollbackPartialPublish(csvPath, jsonPath, csvBackupPath, jsonBackupPath, hadCsvBefore, hadJsonBefore, csvPublished);
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("FinanceExport", "PublishFiles", ex);
            RollbackPartialPublish(csvPath, jsonPath, csvBackupPath, jsonBackupPath, hadCsvBefore, hadJsonBefore, csvPublished);
            return Result<FinanceExportResult>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Finance_ExportWriteFailed));
        }
        finally
        {
            TryDeleteQuietly(csvTempPath);
            TryDeleteQuietly(jsonTempPath);
            TryDeleteQuietly(csvBackupPath);
            TryDeleteQuietly(jsonBackupPath);
        }
    }

    private static void RollbackPartialPublish(
        string csvPath,
        string jsonPath,
        string csvBackupPath,
        string jsonBackupPath,
        bool hadCsvBefore,
        bool hadJsonBefore,
        bool csvPublished)
    {
        if (csvPublished)
        {
            try
            {
                if (hadCsvBefore && File.Exists(csvBackupPath))
                    File.Move(csvBackupPath, csvPath, overwrite: true);
                else if (!hadCsvBefore && File.Exists(csvPath))
                    File.Delete(csvPath);
            }
            catch (Exception rollbackEx)
            {
                AppDiagnosticLog.Default.RecordException("FinanceExport", "RollbackCsv", rollbackEx);
            }
        }

        if (hadJsonBefore && File.Exists(jsonBackupPath) && !File.Exists(jsonPath))
        {
            try { File.Move(jsonBackupPath, jsonPath, overwrite: true); }
            catch (Exception rollbackEx) { AppDiagnosticLog.Default.RecordException("FinanceExport", "RollbackJson", rollbackEx); }
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public async Task<Result> DeleteObligationAsync(Guid obligationId, CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireFinanceRecordMutationAsync(obligationId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var ob = await db.FinancialObligations.InContext(Scope).FirstOrDefaultAsync(o => o.Id == obligationId, cancellationToken);
        if (ob is null)
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_EntryNotFound);
        }

        var settlements = await db.SettlementEntries.InContext(Scope)
            .Where(s => s.FinancialObligationId == obligationId)
            .ToListAsync(cancellationToken);
        if (settlements.Count > 0)
        {
            db.SettlementEntries.RemoveRange(settlements);
        }

        var alerts = await db.AlertItems.InContext(Scope)
            .Where(a => a.SourceKind == Core.Alerts.AlertSourceKind.FinanceObligation && a.SourceEntityId == obligationId)
            .ToListAsync(cancellationToken);
        if (alerts.Count > 0)
        {
            db.AlertItems.RemoveRange(alerts);
        }

        var purchaseId = ob.PurchaseId;
        db.FinancialObligations.Remove(ob);
        await db.SaveChangesAsync(cancellationToken);

        var hasRemaining = await db.FinancialObligations.InContext(Scope).AnyAsync(o => o.PurchaseId == purchaseId, cancellationToken);
        if (!hasRemaining)
        {
            var purchase = await db.Purchases.InContext(Scope).FirstOrDefaultAsync(p => p.Id == purchaseId, cancellationToken);
            if (purchase is not null)
            {
                db.Purchases.Remove(purchase);
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        await tx.CommitAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> DeletePaymentAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquirePaymentAccountMutationAsync(accountId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var acc = await db.PaymentAccounts.InContext(Scope).FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (acc is null)
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Finance_AccountOrCardNotFound);
        }

        var inUse = await db.FinancialObligations.InContext(Scope).AnyAsync(o => o.PaymentAccountId == accountId, cancellationToken)
            || await db.Purchases.InContext(Scope).AnyAsync(p => p.PaymentAccountId == accountId, cancellationToken);
        if (inUse)
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Finance_AccountHasLinkedEntries, acc.Name));
        }

        db.PaymentAccounts.Remove(acc);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }
}
