using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class ActionIdempotencyTests
{
    private sealed class DelayedFakeGoogleAuthPort(TimeSpan delay) : IGoogleAuthPort
    {
        public int AuthorizeCalls;

        public Task<OAuthTokenResult> AuthorizeInteractiveAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default) =>
            AuthorizeInteractiveAsync(scopes, null, cancellationToken);

        public async Task<OAuthTokenResult> AuthorizeInteractiveAsync(
            IReadOnlyList<string> scopes,
            GoogleOAuthClientCredentials? credentialOverride,
            CancellationToken cancellationToken = default)
        {
            var seq = Interlocked.Increment(ref AuthorizeCalls);
            await Task.Delay(delay, cancellationToken);
            return new OAuthTokenResult(
                $"ext-{seq}",
                $"user{seq}@example.invalid",
                $"User {seq}",
                $"acc-{seq}",
                $"ref-{seq}",
                DateTimeOffset.UtcNow.AddHours(1),
                string.Join(' ', scopes));
        }

        public Task<OAuthTokenResult> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default) =>
            RefreshTokenAsync(refreshToken, null, cancellationToken);

        public Task<OAuthTokenResult> RefreshTokenAsync(
            string refreshToken,
            GoogleOAuthClientCredentials? credentialOverride,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [TestMethod]
    public async Task ActionExecutionGate_BlocksConcurrentTriggersAndRapidIdenticalRetries()
    {
        var gate = new ActionExecutionGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;

        var first = gate.TryRunAsync("test:single-flight", async () =>
        {
            Interlocked.Increment(ref executions);
            started.SetResult();
            await release.Task;
        });

        await started.Task;
        var secondConcurrent = await gate.TryRunAsync("test:single-flight", () =>
        {
            Interlocked.Increment(ref executions);
            return Task.CompletedTask;
        });

        Assert.IsFalse(secondConcurrent);
        release.SetResult();
        Assert.IsTrue(await first);
        Assert.AreEqual(1, executions);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        var committedWrites = 0;

        Assert.IsFalse(await gate.TryRunIdempotentAsync("dock:create", "local|Nota A", () => Task.FromResult(false), clock));
        Assert.IsTrue(await gate.TryRunIdempotentAsync("dock:create", "local|Nota A", () =>
        {
            committedWrites++;
            return Task.FromResult(true);
        }, clock));
        Assert.IsFalse(await gate.TryRunIdempotentAsync("dock:create", "local|Nota A", () =>
        {
            committedWrites++;
            return Task.FromResult(true);
        }, clock));
        Assert.IsTrue(await gate.TryRunIdempotentAsync("dock:create", "local|Nota B", () =>
        {
            committedWrites++;
            return Task.FromResult(true);
        }, clock));

        clock.SetUtcNow(clock.GetUtcNow().AddSeconds(2));
        Assert.IsTrue(await gate.TryRunIdempotentAsync("dock:create", "local|Nota B", () =>
        {
            committedWrites++;
            return Task.FromResult(true);
        }, clock));

        Assert.AreEqual(3, committedWrites);
    }

    [TestMethod]
    public async Task MainViewModel_ConcurrentAndRepeatedModalSaves_CreateOnlyOneRecord()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_idem_modal_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        try
        {
            var contexts = new ContextService(session);
            var alertEngine = new AlertEngineService(session, time, contexts: contexts);
            var today = new TodayQueryService(session, time, contexts);
            var import = new ContactImportService(session, time, contexts);
            var finance = new FinanceService(session, time, contexts);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var google = new GoogleSyncOrchestrator(session, new DelayedFakeGoogleAuthPort(TimeSpan.FromMilliseconds(80)), new FakeGoogleSyncPort(), time);
            var router = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, router, time, contexts);

            var created = await vm.CreateVaultAsync("SenhaIdem123", "SenhaIdem123", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            await vm.OpenNewNoteModalAsync();
            // Failed validation leaves modal usable without consuming token
            await vm.RequestModalPrimaryActionAsync();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.IsFalse(vm.IsSubmittingModal);

            vm.ModalNoteTitle = "Ata única";
            vm.ModalNoteBody = "Corpo";

            // Rapid simultaneous double triggers on the same opened modal
            var t1 = vm.SaveActiveModalAsync();
            var t2 = vm.RequestModalPrimaryActionAsync();
            await Task.WhenAll(t1, t2);
            // Queued post-close call against consumed modal must also be ignored
            await vm.SaveActiveModalAsync();

            using var db = session.CreateDbContext();
            var savedNotes = await db.Notes.AsNoTracking().Where(n => n.Title == "Ata única").ToListAsync();
            Assert.HasCount(1, savedNotes);
        }
        finally
        {
            session.CloseVault();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task MainViewModel_RapidDoubleClickOnConnectGoogleAndSettle_DispatchesOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_idem_actions_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        try
        {
            var auth = new DelayedFakeGoogleAuthPort(TimeSpan.FromMilliseconds(100));
            var contexts = new ContextService(session);
            var alertEngine = new AlertEngineService(session, time, contexts: contexts);
            var today = new TodayQueryService(session, time, contexts);
            var import = new ContactImportService(session, time, contexts);
            var finance = new FinanceService(session, time, contexts);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var google = new GoogleSyncOrchestrator(session, auth, new FakeGoogleSyncPort(), time);
            var router = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, router, time, contexts);

            var created = await vm.CreateVaultAsync("SenhaDouble123", "SenhaDouble123", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            await Task.WhenAll(vm.ConnectGoogleAccountAsync(), vm.ConnectGoogleAccountAsync());
            Assert.AreEqual(1, auth.AuthorizeCalls);

            using (var checkDb = session.CreateDbContext())
            {
                Assert.AreEqual(1, await checkDb.ConnectedAccounts.CountAsync());
            }

            var paymentAccount = new PaymentAccount
            {
                Name = "Carteira",
                Kind = PaymentAccountKind.StandaloneAccount,
                DueDayOfMonth = 10,
                ClosingRuleKind = ClosingRuleKind.FixedDayOfMonth,
                ClosingDayOrOffset = 5,
                ClosingDayBehavior = ClosingDayPurchaseRule.CurrentCycle
            };
            using (var accDb = session.CreateDbContext())
            {
                accDb.PaymentAccounts.Add(paymentAccount);
                await accDb.SaveChangesAsync();
            }
            await finance.CreatePurchaseAsync("Compra teste", 5000, new DateOnly(2026, 12, 4), null, paymentAccount.Id, PurchaseModality.Installments, 1);
            Guid obligationId;
            using (var obDb = session.CreateDbContext())
            {
                obligationId = await obDb.FinancialObligations.Select(o => o.Id).SingleAsync();
            }

            await Task.WhenAll(vm.SettleObligationFullAsync(obligationId), vm.SettleObligationFullAsync(obligationId));
            using var afterDb = session.CreateDbContext();
            Assert.AreEqual(1, await afterDb.SettlementEntries.CountAsync());
        }
        finally
        {
            session.CloseVault();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
