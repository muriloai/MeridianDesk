using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Finance;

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
    private readonly AccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();
    private readonly RecordMutationCoordinator _mutationCoordinator = mutationCoordinator ?? new RecordMutationCoordinator();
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

    private async Task<IAsyncDisposable> AcquireFinanceRecordMutationAsync(Guid obligationId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            HashSet<Guid> expectedAccounts;
            using (var lookup = vaultSession.CreateDbContext())
            {
                var expectedOwner = await lookup.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == obligationId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                expectedAccounts = await CollectTransferAccountIdsAsync(lookup, [obligationId], cancellationToken);
                if (expectedOwner is Guid owner)
                    expectedAccounts.Add(owner);
            }

            var accounts = await _operationCoordinator.AcquireAsync(expectedAccounts, cancellationToken);
            try
            {
                var record = await _mutationCoordinator.AcquireAsync(TransferRecordKind.Finance, obligationId, cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwner = await verify.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == obligationId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                var currentAccounts = await CollectTransferAccountIdsAsync(verify, [obligationId], cancellationToken);
                if (currentOwner is Guid ownerId)
                    currentAccounts.Add(ownerId);
                if (currentAccounts.IsSubsetOf(expectedAccounts))
                    return new MutationLease(accounts, record);
                await record.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Finance_ObligationOwnerChanged);
    }

    private async Task<IAsyncDisposable> AcquireExpectedIncomeMutationAsync(Guid expectedIncomeId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Guid? expectedOwner;
            using (var lookup = vaultSession.CreateDbContext())
                expectedOwner = await lookup.ExpectedIncomes.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == expectedIncomeId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);

            var accounts = await _operationCoordinator.AcquireAsync(
                expectedOwner is Guid owner ? [owner] : [], cancellationToken);
            try
            {
                var record = await _mutationCoordinator.AcquireAsync(TransferRecordKind.Finance, expectedIncomeId, cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwner = await verify.ExpectedIncomes.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == expectedIncomeId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                if (expectedOwner == currentOwner)
                    return new MutationLease(accounts, record);
                await record.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Finance_IncomeOwnerChanged);
    }

    private async Task<IAsyncDisposable> AcquirePaymentAccountMutationAsync(Guid paymentAccountId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Guid? expectedOwner;
            List<Guid> expectedObligationIds;
            using (var lookup = vaultSession.CreateDbContext())
            {
                expectedOwner = await lookup.PaymentAccounts.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == paymentAccountId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                expectedObligationIds = await lookup.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => item.PaymentAccountId == paymentAccountId).Select(item => item.Id)
                    .OrderBy(id => id).ToListAsync(cancellationToken);
            }
            var accounts = await _operationCoordinator.AcquireAsync(
                expectedOwner is Guid owner ? [owner] : [], cancellationToken);
            try
            {
                var records = await _mutationCoordinator.AcquireManyAsync(
                    expectedObligationIds.Append(paymentAccountId).Select(id => (TransferRecordKind.Finance, id)), cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwner = await verify.PaymentAccounts.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == paymentAccountId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                var currentObligationIds = await verify.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => item.PaymentAccountId == paymentAccountId).Select(item => item.Id)
                    .OrderBy(id => id).ToListAsync(cancellationToken);
                if (expectedOwner == currentOwner && expectedObligationIds.SequenceEqual(currentObligationIds))
                    return new MutationLease(accounts, records);
                await records.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Finance_PaymentAccountChanged);
    }

    private async Task<IAsyncDisposable> AcquireFinanceBatchMutationAsync(IReadOnlyCollection<Guid> obligationIds, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Dictionary<Guid, Guid?> expectedOwners;
            using (var lookup = vaultSession.CreateDbContext())
                expectedOwners = await lookup.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => obligationIds.Contains(item.Id))
                    .ToDictionaryAsync(item => item.Id, item => item.OwnerAccountId, cancellationToken);

            var accounts = await _operationCoordinator.AcquireAsync(expectedOwners.Values.OfType<Guid>(), cancellationToken);
            try
            {
                var records = await _mutationCoordinator.AcquireManyAsync(
                    obligationIds.Select(id => (TransferRecordKind.Finance, id)), cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwners = await verify.FinancialObligations.InContext(Scope).AsNoTracking()
                    .Where(item => obligationIds.Contains(item.Id))
                    .ToDictionaryAsync(item => item.Id, item => item.OwnerAccountId, cancellationToken);
                if (expectedOwners.Count == currentOwners.Count && expectedOwners.All(pair =>
                        currentOwners.TryGetValue(pair.Key, out var owner) && owner == pair.Value))
                    return new MutationLease(accounts, records);
                await records.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Finance_BatchOwnerChanged);
    }

    private sealed class MutationLease(IAsyncDisposable accounts, IAsyncDisposable records) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await records.DisposeAsync();
            await accounts.DisposeAsync();
        }
    }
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
                sb.AppendLine($"{group.AccountName};{ob.Description};{ob.VendorName ?? ""};{ob.DueDate:yyyy-MM-dd};{amount};{paid};{rem}");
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
