using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class FinanceSubscriptionsNotesTests
{
    private static async Task<(VaultSessionService Session, VaultPaths Paths, FakeTimeProvider Time)> CreateVaultAsync(DateTimeOffset startUtc)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_fin_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(startUtc);
        var session = new VaultSessionService(time, paths);
        var res = await session.CreateVaultAsync("SenhaFin1", Argon2Parameters.FastForTests);
        Assert.IsTrue(res.IsSuccess, res.ErrorMessage);
        return (session, paths, time);
    }

    [TestMethod]
    public async Task Notes_AllContextRejectsCrossOwnerGroupsAndCountsGroupNotesByOwner()
    {
        var (session, paths, time) = await CreateVaultAsync(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var ownerA = Guid.NewGuid();
            var ownerB = Guid.NewGuid();
            var groupA = new NoteGroup { OwnerAccountId = ownerA, Name = "A" };
            var groupB = new NoteGroup { OwnerAccountId = ownerB, Name = "B" };
            var noteA = new NoteItem { OwnerAccountId = ownerA, GroupId = groupA.Id, Title = "A", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() };
            // Deliberately seed a corrupt cross-owner association to verify group deletion counts only its owner.
            var foreignNote = new NoteItem { OwnerAccountId = ownerB, GroupId = groupA.Id, Title = "B", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(
                    new ConnectedAccount { Id = ownerA, ExternalAccountId = "owner-a", Email = "a@example.com" },
                    new ConnectedAccount { Id = ownerB, ExternalAccountId = "owner-b", Email = "b@example.com" });
                db.NoteGroups.AddRange(groupA, groupB);
                db.Notes.AddRange(noteA, foreignNote);
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            await contexts.SetCurrentAsync(OwnerContext.All);
            var service = new NotesService(session, time, contexts);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateNoteAsync("Tentativa", "cross owner", groupB.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveAndReorderNoteAsync(noteA.Id, groupB.Id, 0));

            Assert.IsTrue((await service.DeleteNoteAsync(noteA.Id)).IsSuccess);
            var delete = await service.DeleteGroupAsync(groupA.Id);
            Assert.IsTrue(delete.IsSuccess, delete.ErrorMessage);
            await using (var db = session.CreateDbContext())
            {
                Assert.IsFalse(await db.NoteGroups.AnyAsync(g => g.Id == groupA.Id));
                Assert.IsTrue(await db.Notes.AnyAsync(n => n.Id == foreignNote.Id));
            }
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task Notes_UnavailableContextCannotCreateLocalRecordsWhenLocalIsDisabled()
    {
        var (session, paths, time) = await CreateVaultAsync(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var contexts = new ContextService(session);
            await contexts.SetLocalEnabledAsync(false);
            Assert.AreEqual(OwnerContextKind.Unavailable, contexts.CurrentContext.Kind);
            var service = new NotesService(session, time, contexts);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateGroupAsync("Não deve criar"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateNoteAsync("Não deve criar", "corpo"));
            await using var db = session.CreateDbContext();
            Assert.AreEqual(0, await db.NoteGroups.CountAsync());
            Assert.AreEqual(0, await db.Notes.CountAsync());
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    private static void Cleanup(VaultSessionService session, VaultPaths paths)
    {
        session.Dispose();
        var root = Directory.GetParent(paths.DataDirectory)?.FullName;
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void SplitInstallments_DistributesResidualCentFirst()
    {
        var parts = DomainPrimitives.SplitInstallments(10000, 3);
        CollectionAssert.AreEqual(new long[] { 3334, 3333, 3333 }, parts.ToArray());
        Assert.AreEqual(10000, parts.Sum());
    }

    [TestMethod]
    public async Task MonthlyProjection_DetectsFirstInsufficientDateEvenWithPositiveEndBalance()
    {
        // Acceptance example: R$ 300 available, R$ 500 due day 10, R$ 400 promised day 15
        var (session, paths, time) = await CreateVaultAsync(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            Guid accountId;
            await using (var db = session.CreateDbContext())
            {
                var acc = new PaymentAccount { Name = "Conta Corrente", Kind = PaymentAccountKind.StandaloneAccount, DueDayOfMonth = 10 };
                db.PaymentAccounts.Add(acc);
                db.BalanceSnapshots.Add(new BalanceSnapshot
                {
                    AsOfDate = new DateOnly(2026, 11, 1),
                    AmountCents = 30000,
                    CreatedAtUtc = time.GetUtcNow()
                });
                db.ExpectedIncomes.Add(new ExpectedIncome
                {
                    Description = "Freela",
                    ExpectedDate = new DateOnly(2026, 11, 15),
                    AmountCents = 40000
                });
                await db.SaveChangesAsync();
                accountId = acc.Id;
            }

            var fin = new FinanceService(session, time);
            await fin.CreatePurchaseAsync(
                "Aluguel", 50000, new DateOnly(2026, 11, 1), "Imobiliaria",
                accountId, PurchaseModality.CashOrSingle, explicitSingleDueDate: new DateOnly(2026, 11, 10));

            var withPromises = await fin.BuildMonthlyProjectionAsync(2026, 11, includeExpectedIncomes: true);
            Assert.AreEqual(30000, withPromises.AvailableBalanceCents);
            Assert.AreEqual(20000, withPromises.ProjectedEndBalanceCents); // +R$ 200 end of month
            Assert.AreEqual(new DateOnly(2026, 11, 10), withPromises.FirstInsufficientDate);
            Assert.AreEqual(20000, withPromises.FirstInsufficientDeficitCents); // -R$ 200 on day 10!

            var cashOnly = await fin.BuildMonthlyProjectionAsync(2026, 11, includeExpectedIncomes: false);
            Assert.AreEqual(-20000, cashOnly.ProjectedEndBalanceCents);
            Assert.AreEqual(new DateOnly(2026, 11, 10), cashOnly.FirstInsufficientDate);
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task MonthlyProjection_AllContextUsesEachOwnersOwnBalanceSnapshotAndSettlements()
    {
        var (session, paths, time) = await CreateVaultAsync(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var ownerA = Guid.NewGuid();
            var ownerB = Guid.NewGuid();
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(
                    new ConnectedAccount { Id = ownerA, ExternalAccountId = "a", Email = "a@example.com" },
                    new ConnectedAccount { Id = ownerB, ExternalAccountId = "b", Email = "b@example.com" });
                db.BalanceSnapshots.AddRange(
                    new BalanceSnapshot { OwnerAccountId = ownerA, AsOfDate = new DateOnly(2026, 11, 1), AmountCents = 10_000 },
                    new BalanceSnapshot { OwnerAccountId = ownerB, AsOfDate = new DateOnly(2026, 11, 10), AmountCents = 20_000 });
                db.SettlementEntries.AddRange(
                    new SettlementEntry { OwnerAccountId = ownerA, Kind = SettlementKind.ObligationPayment, SettledDate = new DateOnly(2026, 11, 2), AmountCents = 3_000 },
                    new SettlementEntry { OwnerAccountId = ownerB, Kind = SettlementKind.ObligationPayment, SettledDate = new DateOnly(2026, 11, 5), AmountCents = 9_000 },
                    new SettlementEntry { OwnerAccountId = ownerB, Kind = SettlementKind.IncomeReceipt, SettledDate = new DateOnly(2026, 11, 11), AmountCents = 5_000 });
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            await contexts.SetCurrentAsync(OwnerContext.All);
            var finance = new FinanceService(session, time, contexts);
            Assert.AreEqual(32_000, (await finance.BuildMonthlyProjectionAsync(2026, 11)).AvailableBalanceCents);

            await contexts.SetCurrentAsync(OwnerContext.ForAccount(ownerA));
            Assert.AreEqual(7_000, (await finance.BuildMonthlyProjectionAsync(2026, 11)).AvailableBalanceCents);
            await contexts.SetCurrentAsync(OwnerContext.ForAccount(ownerB));
            Assert.AreEqual(25_000, (await finance.BuildMonthlyProjectionAsync(2026, 11)).AvailableBalanceCents);
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task SevenInstallmentsPlusCash_CollectorGrouping_February_PartialBatchSettlement_AndExport()
    {
        var (session, paths, time) = await CreateVaultAsync(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        try
        {
            Guid nubankId;
            Guid vivoId;
            await using (var db = session.CreateDbContext())
            {
                var nubank = new PaymentAccount
                {
                    Name = "Nubank",
                    Kind = PaymentAccountKind.CreditCard,
                    DueDayOfMonth = 31, // Tests Feb clamping (28/29)
                    ClosingRuleKind = ClosingRuleKind.DaysBeforeDueDate,
                    ClosingDayOrOffset = 7
                };
                var vivo = new PaymentAccount
                {
                    Name = "Vivo",
                    Kind = PaymentAccountKind.CompanyDirect,
                    DueDayOfMonth = 15
                };
                db.PaymentAccounts.AddRange(nubank, vivo);
                await db.SaveChangesAsync();
                nubankId = nubank.Id;
                vivoId = vivo.Id;
            }

            var fin = new FinanceService(session, time);
            // 1st purchase: Phone bought at Vivo, paid via Nubank (12x)
            await fin.CreatePurchaseAsync("Celular", 120000, new DateOnly(2026, 12, 5), "Vivo", nubankId, PurchaseModality.Installments, 12);
            // 6 more installment purchases on Nubank + 1 cash purchase on Nubank
            for (var i = 2; i <= 7; i++)
            {
                await fin.CreatePurchaseAsync($"Compra Parcelada {i}", 30000, new DateOnly(2026, 12, 5), $"Loja {i}", nubankId, PurchaseModality.Installments, 3);
            }
            await fin.CreatePurchaseAsync("Cafe", 2500, new DateOnly(2026, 12, 6), "Padaria", nubankId, PurchaseModality.CashOrSingle);
            // Direct Vivo bill
            await fin.CreatePurchaseAsync("Plano Fibra", 9900, new DateOnly(2026, 12, 5), "Vivo", vivoId, PurchaseModality.CashOrSingle, explicitSingleDueDate: new DateOnly(2026, 12, 15));

            // Search "Vivo" finds both the phone on Nubank and direct Vivo bill
            var searchVivo = await fin.BuildMonthlyProjectionAsync(2026, 12, searchText: "Vivo");
            Assert.HasCount(2, searchVivo.GroupedByCollector);

            // Check February 2027 clamping (DueDayOfMonth 31 -> 2027-02-28)
            var febReport = await fin.BuildMonthlyProjectionAsync(2027, 2);
            var nubankFeb = febReport.GroupedByCollector.Single(g => g.PaymentAccountId == nubankId);
            Assert.HasCount(7, nubankFeb.Obligations);
            Assert.IsTrue(nubankFeb.Obligations.All(o => o.DueDate == new DateOnly(2027, 2, 28)));

            // Adjust closing/due date manually for one obligation
            var firstOb = nubankFeb.Obligations[0];
            var adjRes = await fin.AdjustObligationDatesAsync(firstOb.Id, new DateOnly(2027, 3, 1));
            Assert.IsTrue(adjRes.IsSuccess);

            // Partial batch payment on December Nubank invoice
            var decReport = await fin.BuildMonthlyProjectionAsync(2026, 12);
            var nubankDec = decReport.GroupedByCollector.Single(g => g.PaymentAccountId == nubankId);
            var decIds = nubankDec.Obligations.Select(o => o.Id).ToList();
            var payRes = await fin.SettleInvoiceBatchAsync(decIds, 15000, new DateOnly(2026, 12, 28));
            Assert.IsTrue(payRes.IsSuccess);

            var decAfterPay = await fin.BuildMonthlyProjectionAsync(2026, 12);
            var nubankDecAfter = decAfterPay.GroupedByCollector.Single(g => g.PaymentAccountId == nubankId);
            Assert.AreEqual(nubankDec.TotalRemainingCents - 15000, nubankDecAfter.TotalRemainingCents);

            var (csv, json) = await fin.ExportPeriodAsync(2026, 12);
            Assert.Contains("Nubank", csv);
            Assert.Contains("legíveis", json);
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task SubscriptionsAndNotes_PersistGroupsOrderingAndThirdPartyRules()
    {
        var (session, paths, time) = await CreateVaultAsync(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var subs = new SubscriptionService(session, time);

            // A subscription is a reminder only and stays independent from financial projections.
            var thirdPartySub = await subs.CreateSubscriptionAsync(
                "Streaming Familia", "Irmao", isPaidBySelf: false, 4590, new DateOnly(2026, 11, 20), RecurrenceUnit.Months, 1);

            // A self-paid subscription is still not linked to finance automatically.
            var selfSub = await subs.CreateSubscriptionAsync(
                "Nuvem", "Eu", isPaidBySelf: true, 2990, new DateOnly(2026, 11, 20), RecurrenceUnit.Months, 1, initialNote: "Plano 200GB");
            using (var db = session.CreateDbContext())
            {
                Assert.AreEqual(0, await db.Purchases.CountAsync());
                Assert.AreEqual(0, await db.FinancialObligations.CountAsync());
                Assert.IsFalse(typeof(SubscriptionItem).GetProperties().Any(p => p.Name == "LinkedPurchaseId"));
            }

            // Notes: create groups, create notes, move and reorder
            var notes = new NotesService(session, time);
            var g1 = await notes.CreateGroupAsync("Trabalho");
            var g2 = await notes.CreateGroupAsync("Pessoal");

            var n1 = await notes.CreateNoteAsync("Nota A", "Corpo A", g1.Id);
            var n2 = await notes.CreateNoteAsync("Nota B", "Corpo B", g1.Id);
            await notes.MoveAndReorderNoteAsync(n2.Id, g2.Id, 0);
            await notes.UpdateNoteAsync(n2.Id, "Nota B Editada", "Corpo B atualizado");

            // Reopen vault to confirm persistence
            session.CloseVault();
            var reopen = await session.UnlockWithPasswordAsync("SenhaFin1");
            Assert.IsTrue(reopen.IsSuccess, reopen.ErrorMessage);

            var notesAfter = new NotesService(session, time);
            var g2Notes = await notesAfter.SearchAsync(null, g2.Id);
            Assert.HasCount(1, g2Notes);
            Assert.AreEqual("Nota B Editada", g2Notes[0].Title);
            Assert.AreEqual(0, g2Notes[0].SortOrder);
        }
        finally
        {
            Cleanup(session, paths);
        }
    }
}
