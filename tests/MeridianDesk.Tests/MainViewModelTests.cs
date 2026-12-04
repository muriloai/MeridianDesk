using MeridianDesk.App.Converters;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class MainViewModelTests
{
    private static (MainViewModel Vm, VaultSessionService Session, string Root) CreateVm(
        DateTimeOffset nowUtc,
        FakeGoogleAuthPort? authPort = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(nowUtc);
        var session = new VaultSessionService(time, paths);

        var alertEngine = new AlertEngineService(session, time);
        var today = new TodayQueryService(session, time);
        var import = new ContactImportService(session, time);
        var finance = new FinanceService(session, time);
        var subs = new SubscriptionService(session, time);
        var notes = new NotesService(session, time);
        var google = new GoogleSyncOrchestrator(session, authPort ?? new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);

        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, google, time);
        return (vm, session, root);
    }

    [TestMethod]
    public async Task MainViewModel_CreateUnlockAddPersonNavigateAndLockWorks()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        try
        {
            Assert.IsTrue(vm.IsLocked);
            Assert.IsFalse(vm.VaultExists);

            var createRes = await vm.CreateVaultAsync("SenhaVm123", "SenhaVm123", Argon2Parameters.FastForTests);
            Assert.IsTrue(createRes.IsSuccess, createRes.ErrorMessage);
            Assert.IsTrue(vm.AwaitingRecoveryConfirmation);
            Assert.IsFalse(string.IsNullOrWhiteSpace(vm.PendingRecoveryKey));
            Assert.IsTrue(vm.IsLocked);

            // Cannot enter without confirming recovery key saved
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsLocked);

            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            Assert.IsFalse(vm.AwaitingRecoveryConfirmation);
            Assert.IsFalse(vm.IsLocked);
            Assert.IsTrue(vm.VaultExists);
            Assert.AreEqual("Local", vm.SelectedDefaultOwnerChoice?.Label);
            Assert.AreEqual("Local", vm.SelectedCreationOwnerChoice?.Label);

            await vm.NavigateAsync(AppSection.People);
            await vm.AddQuickPersonAsync("Lucas Pereira", "+5511977776666", 30, 11);
            Assert.HasCount(1, vm.PeopleList);

            vm.SelectedPerson = vm.PeopleList[0];
            var waRes = vm.TryGetSelectedWhatsAppUri();
            Assert.IsTrue(waRes.IsSuccess);
            Assert.AreEqual("https://wa.me/5511977776666", waRes.Value!.ToString());

            await vm.NavigateAsync(AppSection.Today);
            Assert.HasCount(1, vm.TodayBirthdays);
            Assert.IsTrue(vm.TodayBirthdays[0].IsToday);

            vm.Lock();
            Assert.IsTrue(vm.IsLocked);
            Assert.IsEmpty(vm.PeopleList);

            var unlockRes = await vm.UnlockVaultAsync("SenhaVm123");
            Assert.IsTrue(unlockRes.IsSuccess);
            Assert.IsFalse(vm.IsLocked);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task TaskEditorWithStaleSnapshotKeepsDraftAndDoesNotOverwriteNewerRecord()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaStaleTask1", "SenhaStaleTask1", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            vm.OpenNewTaskModal();
            vm.ModalTaskTitle = "Original";
            await vm.SaveActiveModalAsync();
            var task = vm.TasksList.Single();

            vm.OpenEditTaskModal(task);
            vm.ModalTaskTitle = "Rascunho do formulário";
            using (var db = session.CreateDbContext())
            {
                var current = await db.TodoTasks.SingleAsync(item => item.Id == task.Id);
                current.Title = "Alteração concorrente";
                current.UpdatedAtUtc = current.UpdatedAtUtc.AddMinutes(1);
                await db.SaveChangesAsync();
            }

            await vm.SaveActiveModalAsync();

            Assert.AreEqual(ActiveModalKind.TaskForm, vm.ActiveModal);
            Assert.Contains("alterada depois", vm.ModalErrorMessage);
            Assert.AreEqual("Rascunho do formulário", vm.ModalTaskTitle);
            using var verify = session.CreateDbContext();
            Assert.AreEqual("Alteração concorrente", (await verify.TodoTasks.SingleAsync(item => item.Id == task.Id)).Title);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ContactAndEventEditorsRejectStaleSnapshotsWithoutLosingDrafts()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaStaleRecords1", "SenhaStaleRecords1", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            await vm.AddQuickPersonAsync("Contato original", "+5511999990000", null, null);
            var person = vm.PeopleList.Single();
            vm.OpenEditPersonModal(person);
            vm.ModalPersonNickname = "Rascunho do contato";
            using (var db = session.CreateDbContext())
            {
                var current = await db.People.SingleAsync(item => item.Id == person.Id);
                current.Nickname = "Alteração concorrente";
                current.UpdatedAtUtc = current.UpdatedAtUtc.AddMinutes(1);
                await db.SaveChangesAsync();
            }
            await vm.SaveActiveModalAsync();
            Assert.AreEqual(ActiveModalKind.PersonForm, vm.ActiveModal);
            Assert.Contains("alterado depois", vm.ModalErrorMessage);
            Assert.AreEqual("Rascunho do contato", vm.ModalPersonNickname);
            using (var verify = session.CreateDbContext())
                Assert.AreEqual("Alteração concorrente", (await verify.People.SingleAsync(item => item.Id == person.Id)).Nickname);

            vm.CloseModal();
            await vm.AddEventAsync("Evento original", new DateOnly(2026, 12, 4), new TimeOnly(14, 0), false);
            var ev = vm.EventsList.Single();
            vm.OpenEditEventModal(ev);
            vm.ModalEventTitle = "Rascunho do evento";
            using (var db = session.CreateDbContext())
            {
                var current = await db.ScheduleEvents.SingleAsync(item => item.Id == ev.Id);
                current.Title = "Evento alterado em outra tela";
                current.UpdatedAtUtc = current.UpdatedAtUtc.AddMinutes(1);
                await db.SaveChangesAsync();
            }
            await vm.SaveActiveModalAsync();
            Assert.AreEqual(ActiveModalKind.EventForm, vm.ActiveModal);
            Assert.Contains("alterado depois", vm.ModalErrorMessage);
            Assert.AreEqual("Rascunho do evento", vm.ModalEventTitle);
            using var finalVerify = session.CreateDbContext();
            Assert.AreEqual("Evento alterado em outra tela", (await finalVerify.ScheduleEvents.SingleAsync(item => item.Id == ev.Id)).Title);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task NoteEditorWithStaleSnapshotKeepsDraftAndDoesNotOverwriteNewerRecord()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaStaleNote1", "SenhaStaleNote1", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            await vm.AddNoteAsync("Nota original", "Texto original", null);
            var note = vm.SelectedNote!;
            note.Title = "Rascunho da nota";

            using (var db = session.CreateDbContext())
            {
                var current = await db.Notes.SingleAsync(item => item.Id == note.Id);
                current.Title = "Alteração concorrente";
                current.Body = "Texto concorrente";
                current.UpdatedAtUtc = current.UpdatedAtUtc.AddMinutes(1);
                await db.SaveChangesAsync();
            }

            await vm.SaveSelectedNoteAsync();

            Assert.Contains("alterada desde que foi carregada", vm.StatusMessage ?? string.Empty);
            Assert.AreEqual("Rascunho da nota", vm.SelectedNote!.Title);
            using var verify = session.CreateDbContext();
            var stored = await verify.Notes.SingleAsync(item => item.Id == note.Id);
            Assert.AreEqual("Alteração concorrente", stored.Title);
            Assert.AreEqual("Texto concorrente", stored.Body);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SubscriptionEditorWithStaleSnapshotKeepsDraftAndDoesNotOverwriteNewerRecord()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaStaleSub1", "SenhaStaleSub1", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            await vm.AddSubscriptionAsync("Serviço original", "Eu", true, 1200, new DateOnly(2026, 12, 15));
            var subscription = vm.SubscriptionsList.Single();
            vm.OpenEditSubscriptionModal(subscription);
            vm.ModalSubService = "Rascunho da assinatura";

            using (var db = session.CreateDbContext())
            {
                var current = await db.Subscriptions.SingleAsync(item => item.Id == subscription.Id);
                current.ServiceName = "Alteração concorrente";
                current.UpdatedAtUtc = current.UpdatedAtUtc.AddMinutes(1);
                await db.SaveChangesAsync();
            }

            await vm.SaveActiveModalAsync();

            Assert.AreEqual(ActiveModalKind.SubscriptionForm, vm.ActiveModal);
            Assert.Contains("alterada depois", vm.ModalErrorMessage ?? string.Empty);
            Assert.AreEqual("Rascunho da assinatura", vm.ModalSubService);
            using var verify = session.CreateDbContext();
            Assert.AreEqual("Alteração concorrente", (await verify.Subscriptions.SingleAsync(item => item.Id == subscription.Id)).ServiceName);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SyncGoogleNow_UsesSelectedOwnerAndDoesNotSyncLocalContext()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_scope_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        try
        {
            var created = await session.CreateVaultAsync("SenhaScope123", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
            var auth = new FakeGoogleAuthPort();
            var syncPort = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, syncPort, time);
            var contexts = new ContextService(session);
            var alertEngine = new AlertEngineService(session, time);
            var today = new TodayQueryService(session, time);
            var import = new ContactImportService(session, time, contexts);
            var finance = new FinanceService(session, time, contexts);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, orchestrator, time, contexts);
            Assert.IsTrue((await vm.UnlockVaultAsync("SenhaScope123")).IsSuccess);

            var accountA = (await orchestrator.ConnectAccountAsync(["contacts", "calendar", "tasks"])).Value!;
            var accountB = (await orchestrator.ConnectAccountAsync(["contacts", "calendar", "tasks"])).Value!;
            var tokenA = session.UnprotectSecret(accountA.EncryptedAccessToken, MeridianDesk.Core.Vault.VaultCrypto.GoogleAccountAccessTokenPurpose)!;
            var tokenB = session.UnprotectSecret(accountB.EncryptedAccessToken, MeridianDesk.Core.Vault.VaultCrypto.GoogleAccountAccessTokenPurpose)!;

            await contexts.SetCurrentAsync(OwnerContext.ForAccount(accountA.Id));
            await vm.RefreshOwnerContextsAsync();
            await vm.SyncGoogleNowAsync();
            CollectionAssert.AreEqual(new[] { tokenA }, syncPort.FetchedContactTokens);

            syncPort.FetchedContactTokens.Clear();
            await contexts.SetCurrentAsync(OwnerContext.Local);
            await vm.RefreshOwnerContextsAsync();
            await vm.SyncGoogleNowAsync();
            Assert.AreEqual(0, syncPort.FetchedContactTokens.Count);

            await contexts.SetCurrentAsync(OwnerContext.All);
            await vm.RefreshOwnerContextsAsync();
            await vm.SyncGoogleNowAsync();
            CollectionAssert.AreEquivalent(new[] { tokenA, tokenA, tokenB, tokenB }, syncPort.FetchedContactTokens);
        }
        finally
        {
            session.CloseVault();
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DisconnectGoogleAccountShowsImpactModalAndRemovesOnlyAfterConfirmation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_remove_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        FocusDockService? focus = null;
        try
        {
            var created = await session.CreateVaultAsync("SenhaRemove789", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
            var alertEngine = new AlertEngineService(session, time);
            var today = new TodayQueryService(session, time);
            var import = new ContactImportService(session, time);
            var finance = new FinanceService(session, time);
            var subscriptions = new SubscriptionService(session, time);
            var notes = new NotesService(session, time);
            var contexts = new ContextService(session);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);
            focus = new FocusDockService(session, time);
            await focus.ActivateAsync();
            var removal = new GoogleAccountRemovalService(session, focus);
            var vm = new MainViewModel(session, today, alertEngine, import, finance, subscriptions, notes,
                google, time, contexts, accountRemovalService: removal);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            var account = vm.ConnectedAccounts.Single();
            using (var db = session.CreateDbContext())
            {
                db.Subscriptions.Add(new SubscriptionItem
                {
                    OwnerAccountId = account.Id,
                    ServiceName = "Assinatura pendente",
                    NextRenewalDate = new DateOnly(2026, 12, 1)
                });
                await db.SaveChangesAsync();
            }

            await vm.RequestDisconnectGoogleAccountAsync(account);

            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.IsTrue(vm.ConfirmActionIsDanger);
            Assert.IsTrue(vm.ConfirmActionBulletPoints.Any(line => line.Contains("pendente", StringComparison.OrdinalIgnoreCase)));
            Assert.AreEqual("Remover e descartar pendências", vm.ModalPrimaryActionText);
            using (var before = session.CreateDbContext())
                Assert.IsTrue(await before.ConnectedAccounts.AnyAsync(item => item.Id == account.Id));

            await vm.RequestModalPrimaryActionAsync();

            using var after = session.CreateDbContext();
            Assert.IsFalse(await after.ConnectedAccounts.AnyAsync(item => item.Id == account.Id));
            Assert.IsFalse(await after.Subscriptions.AnyAsync(item => item.ServiceName == "Assinatura pendente"));
        }
        finally
        {
            focus?.Dispose();
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task MainViewModel_FinancePreviewPurchaseNotesReorderAndMergeReviewWork()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaVm456", "SenhaVm456", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // Finance: add card, preview 3x R$100,00, create purchase, settle obligation
            await vm.NavigateAsync(AppSection.Finance);
            await vm.AddPaymentAccountAsync("Nubank", PaymentAccountKind.CreditCard, 10, ClosingRuleKind.DaysBeforeDueDate, 7, ClosingDayPurchaseRule.NextCycle);
            Assert.HasCount(1, vm.PaymentAccounts);
            Assert.Contains("Próximos ciclos:", vm.CyclePreviewText);

            var accId = vm.PaymentAccounts[0].Id;
            vm.UpdatePurchasePreview(10000, new DateOnly(2026, 11, 5), accId, PurchaseModality.Installments, 3);
            Assert.Contains("33,34", vm.PurchasePreviewText);
            Assert.Contains("33,33", vm.PurchasePreviewText);

            await vm.AddPurchaseAsync("Fone", 10000, new DateOnly(2026, 11, 5), "Loja", accId, PurchaseModality.Installments, 3);
            await vm.NextFinanceMonthAsync(); // Dec 2026
            Assert.HasCount(1, vm.FinanceGroups);
            await vm.SettleAccountGroupFullCommand.ExecuteAsync(vm.FinanceGroups[0]);
            Assert.AreEqual(0, vm.FinanceGroups[0].TotalRemainingCents);

            // Connect Google account from ViewModel command
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            Assert.HasCount(1, vm.ConnectedAccounts);

            // Notes: create group, 2 notes, reorder
            await vm.NavigateAsync(AppSection.Notes);
            await vm.AddNoteGroupAsync("Ideias");
            var groupId = vm.NoteGroups[0].Id;
            await vm.AddNoteAsync("Primeira", "Texto 1", groupId);
            await vm.AddNoteAsync("Segunda", "Texto 2", groupId);
            Assert.HasCount(2, vm.NotesList);
            var secondId = vm.NotesList[1].Id;
            await vm.MoveNoteUpCommand.ExecuteAsync(secondId);
            Assert.AreEqual(secondId, vm.NotesList[0].Id);

            // Alerts: open task alert origin -> selects task in Schedule and updates it
            await vm.AddQuickTaskAsync("Revisar contrato", new DateOnly(2026, 11, 5));
            await vm.NavigateAsync(AppSection.Alerts);
            Assert.IsFalse(vm.ShowAlertHistory);
            vm.ShowHistoryAlertsTabCommand.Execute(null);
            Assert.IsTrue(vm.ShowAlertHistory);
            vm.ShowActiveAlertsTabCommand.Execute(null);
            Assert.IsFalse(vm.ShowAlertHistory);

            var taskAlert = vm.ActiveAlerts.FirstOrDefault(a => a.SourceKind == MeridianDesk.Core.Alerts.AlertSourceKind.Task);
            Assert.IsNotNull(taskAlert);
            await vm.OpenAlertCommand.ExecuteAsync(taskAlert);
            Assert.AreEqual(AppSection.Schedule, vm.CurrentSection);
            Assert.IsNotNull(vm.SelectedTask);
            vm.SelectedTask!.Title = "Revisar contrato assinado";
            await vm.SaveSelectedTaskCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.TasksList.Any(t => t.Title == "Revisar contrato assinado"));

            // Meta import review & merge
            var jsonPath = Path.Combine(root, "friends.json");
            await File.WriteAllTextAsync(jsonPath, """{"friends_v2":[{"name":"Ana Costa","timestamp":1700000000}]}""");
            await vm.NavigateAsync(AppSection.People);
            await vm.AddQuickPersonAsync("Ana Costa", "+5511966665555", 10, 8);
            await vm.EvaluateMetaImportForReviewAsync(jsonPath);
            Assert.HasCount(1, vm.PendingImportEvaluations);
            await vm.MergeSelectedImportCommand.ExecuteAsync(null);
            Assert.IsEmpty(vm.PendingImportEvaluations);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SubscriptionModal_PaidBySelf_Intelligence_TodayHorizon_And_FinanceChart_Work()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaModal123", "SenhaModal123", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // 1. Modal Assinatura: valor vazio, "Pago por mim" ligado trava "Quem paga" em "Eu"
            vm.OpenNewSubscriptionModal();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.AreEqual(ActiveModalKind.SubscriptionForm, vm.ActiveModal);
            Assert.AreEqual(string.Empty, vm.ModalSubAmount);
            Assert.IsTrue(vm.ModalSubIsPaidBySelf);
            Assert.AreEqual("Eu", vm.ModalSubPaidBy);
            Assert.IsFalse(vm.IsModalSubPaidByEditable);

            // Desmarcar "Pago por mim" limpa "Eu" e destrava o campo "Quem paga"
            vm.ModalSubIsPaidBySelf = false;
            Assert.AreEqual(string.Empty, vm.ModalSubPaidBy);
            Assert.IsTrue(vm.IsModalSubPaidByEditable);

            vm.ModalSubService = "Figma Team";
            vm.ModalSubAmount = "79,00";
            vm.ModalSubPaidBy = "Empresa";
            await vm.SaveActiveModalAsync();

            Assert.IsFalse(vm.IsModalOpen);
            Assert.HasCount(1, vm.SubscriptionsList);
            Assert.AreEqual("Empresa", vm.SubscriptionsList[0].PaidBy);
            Assert.IsFalse(vm.SubscriptionsList[0].IsPaidBySelf);

            // 2. Horizonte Hoje: 7 -> 15 -> 30 dias + navegação por dias
            await vm.SetTodayHorizonDaysAsync("15");
            await vm.LoadTodayAsync();
            Assert.AreEqual(15, vm.Settings.TodayHorizonDays);
            Assert.AreEqual("15 dias", vm.DashboardPeriodTabLabel);
            Assert.IsTrue(vm.CanNavigateDashboardNext);

            await vm.NextDashboardDayAsync();
            Assert.IsFalse(vm.IsDashboardOnToday);
            Assert.IsTrue(vm.CanNavigateDashboardPrev);
            await vm.ResetDashboardDayToTodayAsync();
            Assert.IsTrue(vm.IsDashboardOnToday);

            // 3. Financeiro: gráfico diário registra entradas e obrigações
            await vm.SetInitialBalanceAsync(100_000, new DateOnly(2026, 11, 1));
            await vm.AddPaymentAccountAsync("Corporativo", PaymentAccountKind.CreditCard, 25, ClosingRuleKind.DaysBeforeDueDate, 7, ClosingDayPurchaseRule.NextCycle);
            await vm.AddExpectedIncomeAsync("Repasse", 250_000, new DateOnly(2026, 11, 20));
            await vm.AddPurchaseAsync("Equipamento", 120_000, new DateOnly(2026, 11, 10), "Dell", vm.PaymentAccounts[0].Id, PurchaseModality.CashOrSingle, 1);
            await vm.LoadFinanceAsync();

            Assert.IsGreaterThanOrEqualTo(28, vm.FinanceDailyBars.Count);
            Assert.IsTrue(vm.HasFinanceActivityInMonth);
            Assert.IsTrue(vm.FinanceDailyBars.Any(b => b.InflowCents == 250_000 && b.Date.Day == 20));
            Assert.IsTrue(vm.FinanceDailyBars.Any(b => b.OutflowCents == 120_000));
            Assert.IsFalse(vm.HasInsufficiencyWarning);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task MainWindow_And_FloatingBannerWindow_CanBeInstantiatedAndRenderedAcrossAllSections()
    {
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaUi789", "SenhaUi789", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            await vm.AddQuickPersonAsync("Beatriz Almeida", "+5511988887777", 15, 11);
            await vm.AddQuickTaskAsync("Revisar balancete", new DateOnly(2026, 11, 15));
            await vm.AddEventAsync("Reunião Diretoria", new DateOnly(2026, 11, 15), new TimeOnly(10, 0), false);
            await vm.AddEventAsync("Almoço executivo", new DateOnly(2026, 11, 18), new TimeOnly(12, 30), false);
            await vm.AddPaymentAccountAsync("Itaú", PaymentAccountKind.CreditCard, 25, ClosingRuleKind.DaysBeforeDueDate, 7, ClosingDayPurchaseRule.NextCycle);
            await vm.SetInitialBalanceAsync(150_000, new DateOnly(2026, 11, 1));
            await vm.AddExpectedIncomeAsync("Recebimento projeto", 300_000, new DateOnly(2026, 11, 20));
            await vm.AddPurchaseAsync("Servidores Nuvem", 180_000, new DateOnly(2026, 11, 10), "CloudCorp", vm.PaymentAccounts[0].Id, PurchaseModality.CashOrSingle, 1);
            await vm.AddSubscriptionAsync("GitHub Copilot", "Eu", true, 5500, new DateOnly(2026, 12, 15));
            await vm.AddNoteGroupAsync("Estratégia");
            await vm.AddNoteAsync("Plano Anual", "Metas consolidadas", vm.NoteGroups[0].Id);

            Exception? threadEx = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var app = System.Windows.Application.Current ?? new System.Windows.Application();
                    var themeUri = new Uri("pack://application:,,,/MeridianDesk;component/Resources/Theme.xaml", UriKind.Absolute);
                    if (!app.Resources.MergedDictionaries.Any(d => d.Source == themeUri))
                    {
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = themeUri });
                    }

                    var screenshotDir = Environment.GetEnvironmentVariable("MERIDIAN_SCREENSHOT_DIR");
                    var window = new MeridianDesk.App.MainWindow(vm, () => false);

                    static void Capture(System.Windows.Window win, string? dir, string fileName)
                    {
                        win.Measure(new System.Windows.Size(1340, 860));
                        win.Arrange(new System.Windows.Rect(0, 0, 1340, 860));
                        win.UpdateLayout();

                        if (win.Content is System.Windows.FrameworkElement rootEl)
                        {
                            rootEl.Width = 1340;
                            rootEl.Height = 860;
                            rootEl.Measure(new System.Windows.Size(1340, 860));
                            rootEl.Arrange(new System.Windows.Rect(0, 0, 1340, 860));
                            rootEl.UpdateLayout();

                            if (!string.IsNullOrWhiteSpace(dir))
                            {
                                Directory.CreateDirectory(dir);
                                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(1340, 860, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                                rtb.Render(rootEl);
                                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                                using var fs = File.Create(Path.Combine(dir, fileName));
                                enc.Save(fs);
                            }
                        }
                    }

                    foreach (var section in Enum.GetValues<AppSection>())
                    {
                        vm.NavigateAsync(section).GetAwaiter().GetResult();
                        if (section == AppSection.People && vm.PeopleList.Count > 0)
                        {
                            vm.SelectedPerson = vm.PeopleList[0];
                        }
                        if (section == AppSection.Notes && vm.NotesList.Count > 0)
                        {
                            vm.SelectedNote = vm.NotesList[0];
                        }
                        Capture(window, screenshotDir, $"section_{section}.png");
                    }

                    // Capturas adicionais de subabas e modal desfocado
                    vm.NavigateAsync(AppSection.Today).GetAwaiter().GetResult();
                    vm.ShowPeriodOverviewTab = true;
                    Capture(window, screenshotDir, "section_Today_Period.png");
                    vm.ShowPeriodOverviewTab = false;

                    vm.NavigateAsync(AppSection.Schedule).GetAwaiter().GetResult();
                    vm.ShowTasksTabInSchedule = true;
                    if (vm.TasksList.Count > 0) vm.SelectedTask = vm.TasksList[0];
                    Capture(window, screenshotDir, "section_Schedule_Tasks.png");

                    vm.OpenNewTaskModal();
                    vm.ModalTaskListName = "Trabalho";
                    vm.ModalTaskIsStarred = true;
                    vm.SetModalTaskDuePreset("Tomorrow");
                    vm.ModalTaskReminderTime = "14:30";
                    vm.ModalTaskRecurrence = MeridianDesk.Core.Schedule.TaskRecurrenceKind.Weekly;
                    vm.ModalNewSubtaskTitle = "Consolidar números da diretoria";
                    vm.AddModalTaskSubtask();
                    Capture(window, screenshotDir, "modal_Task.png");
                    vm.CloseModal();
                    vm.ShowTasksTabInSchedule = false;

                    vm.NavigateAsync(AppSection.Subscriptions).GetAwaiter().GetResult();
                    vm.OpenNewSubscriptionModal();
                    Capture(window, screenshotDir, "modal_Subscription.png");
                    vm.CloseModal();

                    vm.NavigateAsync(AppSection.Alerts).GetAwaiter().GetResult();
                    if (vm.ActiveAlerts.Count > 0)
                    {
                        var firstAlert = vm.ActiveAlerts[0];
                        vm.OpenConfirmRemoveAlertModal(firstAlert);
                        Capture(window, screenshotDir, "modal_ConfirmRemoveAlert.png");
                        vm.SaveActiveModalAsync().GetAwaiter().GetResult();
                    }
                    vm.ShowHistoryAlertsTab();
                    Capture(window, screenshotDir, "section_Alerts_History.png");
                    vm.ShowActiveAlertsTab();

                    vm.NavigateAsync(AppSection.Settings).GetAwaiter().GetResult();
                    vm.IsGoogleOAuthPanelExpanded = true;
                    Capture(window, screenshotDir, "section_Settings_ExpandedOAuth.png");
                    vm.IsGoogleOAuthPanelExpanded = false;
                    vm.ConnectGoogleAccountCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                    vm.NavigateAsync(AppSection.Settings).GetAwaiter().GetResult();
                    vm.ToggleAccountContactsSyncAsync(vm.ConnectedAccounts.Single()).GetAwaiter().GetResult();
                    Capture(window, screenshotDir, "modal_DisableContacts.png");
                    vm.CloseModal();

                    // Verificar alinhamento pixel-a-pixel entre o cursor real (index 0) e o placeholder do TextBox
                    vm.NavigateAsync(AppSection.People).GetAwaiter().GetResult();
                    Capture(window, screenshotDir, "section_People_Check.png");
                    var tb = (System.Windows.Controls.TextBox)window.FindName("PeopleSearchBox");
                    var watermark = (System.Windows.Controls.TextBlock)tb.Template.FindName("watermark", tb);
                    var caretRect = tb.GetRectFromCharacterIndex(0);
                    var wmOrigin = watermark.TransformToAncestor(tb).Transform(new System.Windows.Point(0, 0));
                    var wmTextStartX = wmOrigin.X + watermark.Padding.Left;
                    Assert.IsLessThanOrEqualTo(2.0, Math.Abs(caretRect.Left - wmTextStartX),
                        $"Real caret Left={caretRect.Left:F2} drifted from watermark text start X={wmTextStartX:F2}");

                    var alert = new MeridianDesk.Core.Alerts.AlertItem { Title = "Título", Subtitle = "Mensagem" };
                    var banner = new MeridianDesk.App.FloatingBannerWindow(alert, false, _ => { });
                    banner.Measure(new System.Windows.Size(400, 120));
                    banner.Arrange(new System.Windows.Rect(0, 0, 400, 120));
                    banner.UpdateLayout();
                }
                catch (Exception ex)
                {
                    threadEx = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (threadEx != null)
            {
                Assert.Fail($"Window layout/render threw exception: {threadEx}");
            }
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task GoogleTasks_Lists_Starred_Unscheduled_Recurrence_And_Subtasks_Work()
    {
        var fakeAuth = new FakeGoogleAuthPort();
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero), fakeAuth);
        using var focusDock = new FocusDockService(session, new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero)));
        var accountRemoval = new GoogleAccountRemovalService(session, focusDock);
        try
        {
            await vm.CreateVaultAsync("SenhaTasks123", "SenhaTasks123", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // 1. Nova tarefa abre sem prazo obrigatório, lista padrão "Minhas tarefas"
            vm.OpenNewTaskModal();
            Assert.AreEqual(string.Empty, vm.ModalTaskDueDate);
            Assert.AreEqual("Minhas tarefas", vm.ModalTaskListName);

            vm.ModalTaskTitle = "Estudar arquitetura";
            vm.ModalTaskListName = "Pessoal";
            vm.ModalTaskIsStarred = true;
            await vm.SaveActiveModalAsync();

            // Filtro "Com estrela" e "Sem prazo" encontram a tarefa mesmo sem DueDate fixo
            vm.SetTasksFilter("Starred");
            Assert.HasCount(1, vm.FilteredTasksList);
            Assert.IsNull(vm.FilteredTasksList[0].DueDate);

            vm.SetTasksFilter("Unscheduled");
            Assert.HasCount(1, vm.FilteredTasksList);

            // 2. Tarefa recorrente semanal com subtarefas e lembrete
            vm.OpenNewTaskModal();
            vm.ModalTaskTitle = "Revisão semanal";
            vm.ModalTaskListName = "Trabalho";
            vm.SetModalTaskDuePreset("Today");
            vm.ModalTaskReminderTime = "09:30";
            vm.ModalTaskRecurrence = MeridianDesk.Core.Schedule.TaskRecurrenceKind.Weekly;
            vm.ModalNewSubtaskTitle = "Checar pendências";
            vm.AddModalTaskSubtask();
            vm.ModalTaskSubtasks[0].IsDone = true;
            await vm.SaveActiveModalAsync();

            var recurring = vm.TasksList.Single(t => t.Title == "Revisão semanal");
            Assert.AreEqual(new DateOnly(2026, 11, 15), recurring.DueDate);
            Assert.AreEqual(new TimeOnly(9, 30), recurring.LocalReminderTime);
            Assert.AreEqual("Trabalho", recurring.ListName);

            // Ao concluir tarefa recorrente, avança +7 dias e reseta subtarefas para o próximo ciclo
            await vm.ToggleTaskCompletedAsync(recurring.Id);
            var advanced = vm.TasksList.Single(t => t.Id == recurring.Id);
            Assert.IsFalse(advanced.IsCompleted);
            Assert.AreEqual(new DateOnly(2026, 11, 22), advanced.DueDate);
            var parsedSubs = MeridianDesk.Core.Schedule.TodoTaskHelper.ParseSubtasks(advanced.SubtasksJson);
            Assert.HasCount(1, parsedSubs);
            Assert.IsFalse(parsedSubs[0].IsDone);

            // Filtro por lista
            vm.SetTasksFilter("Pending");
            vm.SetTaskListFilter("Trabalho");
            Assert.HasCount(1, vm.FilteredTasksList);
            Assert.AreEqual("Revisão semanal", vm.FilteredTasksList[0].Title);

            // 3. Configuração segura de credencial OAuth Google: rascunho oculto, aviso ao sair, auto-save criptografado somente no sucesso e remoção
            var sampleJson = """{"installed":{"client_id":"12345.apps.googleusercontent.com","client_secret":"sec-abc"}}""";
            Assert.IsTrue(GoogleOAuthDesktopAdapter.TryParseClientSecretsJson(sampleJson, out var parsedId, out var parsedSecret));
            Assert.AreEqual("12345.apps.googleusercontent.com", parsedId);
            Assert.AreEqual("sec-abc", parsedSecret);

            await vm.NavigateAsync(AppSection.Settings);
            var tempJsonPath = Path.Combine(root, "client_secret_test.json");
            await File.WriteAllTextAsync(tempJsonPath, sampleJson);
            await vm.ImportGoogleOAuthJsonAsync(tempJsonPath);

            // Rascunho carregado ainda NÃO é salvo no cofre antes da conexão
            Assert.IsTrue(vm.HasPendingGoogleOAuthDraft);
            Assert.IsFalse(vm.HasSavedGoogleOAuthCredentials);
            Assert.IsFalse(vm.IsGoogleOAuthConfigured);

            // Tentar sair de Configurações com credencial não conectada exige confirmação de descarte
            await vm.NavigateAsync(AppSection.Today);
            Assert.AreEqual(AppSection.Settings, vm.CurrentSection);
            Assert.IsTrue(vm.IsModalOpen);
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            vm.CloseModal(); // Cancela saída -> permanece em Configurações com rascunho preservado
            Assert.IsTrue(vm.HasPendingGoogleOAuthDraft);

            // Falha na conexão OAuth NÃO deve salvar a credencial no banco
            fakeAuth.SimulateAuthorizeFailure = true;
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            fakeAuth.SimulateAuthorizeFailure = false;
            Assert.IsFalse(vm.HasSavedGoogleOAuthCredentials);
            Assert.IsTrue(vm.HasPendingGoogleOAuthDraft);

            // Conexão OAuth com sucesso salva automaticamente a credencial criptografada e limpa o rascunho e os segredos da UI
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            Assert.IsFalse(vm.HasPendingGoogleOAuthDraft);
            Assert.IsTrue(vm.HasSavedGoogleOAuthCredentials);
            Assert.IsTrue(vm.IsGoogleOAuthConfigured);
            Assert.IsNull(vm.Settings.EncryptedGoogleOAuthClientId);
            Assert.IsNull(vm.Settings.EncryptedGoogleOAuthClientSecret);
            Assert.IsNull(vm.ConnectedAccounts.Single().EncryptedAccessToken);

            await using (var dbSec = session.CreateDbContext())
            {
                var persistedProfile = await dbSec.GoogleOAuthProfiles.AsNoTracking().SingleAsync();
                Assert.StartsWith(VaultCrypto.SecretCipherPrefix, persistedProfile.EncryptedClientId);
                Assert.DoesNotContain("12345.apps.googleusercontent.com", persistedProfile.EncryptedClientId);
                Assert.AreEqual("12345.apps.googleusercontent.com",
                    session.UnprotectSecret(persistedProfile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose));
                Assert.AreEqual("sec-abc",
                    session.UnprotectSecret(persistedProfile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose));
            }

            // Substituição (overwrite) funciona apenas preenchendo nova credencial completa e conectando novamente
            vm.StageGoogleOAuthDraft(null, "apenas-segredo-sem-id");
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            Assert.Contains("Client ID", vm.StatusMessage ?? string.Empty);

            vm.StageGoogleOAuthDraft("99999.apps.googleusercontent.com", "sec-xyz");
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            await using (var dbReplaced = session.CreateDbContext())
            {
                var replacedProfiles = await dbReplaced.GoogleOAuthProfiles.AsNoTracking().ToListAsync();
                Assert.IsTrue(replacedProfiles.Any(profile =>
                    session.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose) == "99999.apps.googleusercontent.com" &&
                    session.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose) == "sec-xyz"));
            }

            // 4. Barra rápida oculta em Configurações e Sobre
            await vm.NavigateAsync(AppSection.Settings);
            Assert.IsFalse(vm.ShowQuickActionBar);
            await vm.NavigateAsync(AppSection.About);
            Assert.IsFalse(vm.ShowQuickActionBar);
            await vm.NavigateAsync(AppSection.Today);
            Assert.IsTrue(vm.ShowQuickActionBar);

            // 5. Confirmação de remoção de alerta, histórico legível e restauração idempotente
            await vm.LoadAlertsAsync();
            var targetAlert = vm.ActiveAlerts.First();
            vm.OpenConfirmRemoveAlertModal(targetAlert);
            Assert.IsTrue(vm.IsModalOpen);
            Assert.AreEqual(ActiveModalKind.ConfirmRemoveAlert, vm.ActiveModal);

            vm.ModalRemoveAlertReason = "Teste de confirmação";
            await vm.SaveActiveModalAsync();
            Assert.IsFalse(vm.IsModalOpen);
            Assert.IsFalse(vm.ActiveAlerts.Any(a => a.Id == targetAlert.Id));

            var removedEntry = vm.AlertHistoryDisplay.First(h => h.AlertItemId == targetAlert.Id && h.ActionLabel == "Removido");
            Assert.AreEqual(targetAlert.Title, removedEntry.AlertTitle);
            Assert.IsTrue(removedEntry.CanRestore);
            Assert.AreEqual(1, vm.AlertHistoryDisplay.Count(h => h.AlertItemId == targetAlert.Id && h.CanRestore));

            // Restaurar devolve à lista ativa e desabilita restauração repetida
            await vm.UndismissAlertAsync(targetAlert.Id);
            Assert.IsTrue(vm.ActiveAlerts.Any(a => a.Id == targetAlert.Id));
            Assert.IsTrue(vm.AlertHistoryDisplay.Where(h => h.AlertItemId == targetAlert.Id).All(h => !h.CanRestore));

            // 6. Remover credencial OAuth salva (com confirmação) limpa cofre e GoogleOAuthDesktopAdapter sem credencial orienta o usuário
            await vm.NavigateAsync(AppSection.Settings);
            vm.RequestRemoveGoogleOAuthCredential();
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.IsTrue(vm.ConfirmActionIsInfoOnly);
            await vm.SaveActiveModalAsync();
            foreach (var account in vm.ConnectedAccounts.ToList())
            {
                var removalResult = await accountRemoval.RemoveLocallyAsync(account.Id, discardPending: true);
                Assert.IsTrue(removalResult.Removed, removalResult.Message);
            }
            await vm.LoadSettingsAsync();
            Assert.IsFalse(vm.HasSavedGoogleOAuthCredentials);
            Assert.IsFalse(vm.IsGoogleOAuthConfigured);
            Assert.IsEmpty(vm.ConnectedAccounts);

            // Confirmar descarte ao sair de Configurações com rascunho não conectado
            vm.StageGoogleOAuthDraft("temp-discard.apps.googleusercontent.com", "temp-sec");
            await vm.NavigateAsync(AppSection.Today);
            Assert.AreEqual(AppSection.Settings, vm.CurrentSection);
            await vm.SaveActiveModalAsync(); // Confirma "Descartar e sair"
            Assert.AreEqual(AppSection.Today, vm.CurrentSection);
            Assert.IsFalse(vm.HasPendingGoogleOAuthDraft);

            using var http = new System.Net.Http.HttpClient();
            var oauthAdapter = new GoogleOAuthDesktopAdapter(
                new GoogleOAuthClientOptions(""),
                http,
                openBrowser: _ => { },
                vaultSession: session);
            var oauthEx = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                oauthAdapter.AuthorizeInteractiveAsync(["openid"]));
            Assert.Contains("credencial OAuth", oauthEx.Message);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UxFlows_SelectionReset_NoteGroupSafety_Deletions_MultiPhone_And_GoogleContactsSyncManager_Work()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_ux_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var alertEngine = new AlertEngineService(session, time);
        var today = new TodayQueryService(session, time);
        var import = new ContactImportService(session, time);
        var finance = new FinanceService(session, time);
        var subs = new SubscriptionService(session, time);
        var notes = new NotesService(session, time);
        var fakeAuth = new FakeGoogleAuthPort();
        var fakeSync = new FakeGoogleSyncPort();
        var google = new GoogleSyncOrchestrator(session, fakeAuth, fakeSync, time);
        var contexts = new ContextService(session);
        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, google, time, contexts);

        try
        {
            await vm.CreateVaultAsync("SenhaUx123", "SenhaUx123", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // 1. Multi-phone contact (Celular + Fixo) + Birthday
            vm.OpenNewPersonModal();
            vm.ModalPersonFullName = "Empresa Alfa";
            vm.ModalPersonBirthday = "15/08/1995";
            vm.ModalPersonPhones[0].Label = "Celular";
            vm.ModalPersonPhones[0].Number = "(11) 98888-7777";
            vm.ModalPersonPhones[0].IsWhatsApp = true;
            vm.AddModalPersonPhone();
            vm.ModalPersonPhones[1].Label = "Fixo";
            vm.ModalPersonPhones[1].Number = "(11) 3333-4444";
            await vm.SaveActiveModalAsync();

            Assert.HasCount(1, vm.PeopleList);
            Assert.HasCount(2, vm.PeopleList[0].Phones);
            Assert.IsTrue(vm.PeopleList[0].Phones.Any(p => p.Label == "Fixo" && !p.IsWhatsApp));
            Assert.IsTrue(vm.PeopleList[0].Phones.Any(p => p.Label == "Celular" && p.IsWhatsApp));

            // 2. Navigating sections clears previous selection so nothing stays open unnecessarily
            await vm.NavigateAsync(AppSection.Notes);
            Assert.IsNull(vm.SelectedPerson);
            Assert.IsNull(vm.SelectedNote);

            // 3. Notes: group editor sync + confirmation on move/clear + blocking delete on non-empty group
            await vm.AddNoteGroupAsync("Dev");
            var devGroup = vm.NoteGroups.Single(g => g.Name == "Dev");
            await vm.AddNoteAsync("Atualizar NetStatAnalyzer", "- ajustar comandos", devGroup.Id);

            // Selecting note syncs SelectedNoteEditorGroup & SelectedNoteCurrentGroupName, keeping Expander closed
            vm.SelectedNote = vm.NotesList.Single();
            Assert.IsNotNull(vm.SelectedNoteEditorGroup);
            Assert.AreEqual(devGroup.Id, vm.SelectedNoteEditorGroup!.Id);
            Assert.AreEqual("Dev", vm.SelectedNoteCurrentGroupName);
            Assert.IsFalse(vm.IsNoteGroupManagerExpanded);

            // Cannot delete non-empty group
            await vm.SetNotesGroupFilterAsync(devGroup.Id);
            await vm.RequestDeleteSelectedNoteGroupAsync();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.IsTrue(vm.ConfirmActionIsInfoOnly);
            await vm.SaveActiveModalAsync(); // "Entendi"
            Assert.HasCount(1, vm.NoteGroups);

            // Clear note group with confirmation -> moves to Sem grupo -> now Dev is empty and can be deleted
            vm.SelectedNote = vm.NotesList.Single();
            vm.RequestClearSelectedNoteGroup();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.IsNotEmpty(vm.ConfirmActionBulletPoints);
            await vm.SaveActiveModalAsync();
            Assert.AreEqual("Sem grupo", vm.SelectedNoteCurrentGroupName);

            await vm.RequestDeleteSelectedNoteGroupAsync();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.IsFalse(vm.ConfirmActionIsInfoOnly);
            Assert.IsTrue(vm.ConfirmActionIsDanger);
            await vm.SaveActiveModalAsync();
            Assert.IsEmpty(vm.NoteGroups);

            // Delete note with confirmation
            vm.RequestDeleteNote(vm.NotesList.Single());
            Assert.IsTrue(vm.IsModalOpen);
            await vm.SaveActiveModalAsync();
            Assert.IsEmpty(vm.NotesList);

            // 4. Delete flows for Event, Task, Finance Obligation, and Subscription
            await vm.AddEventAsync("Reunião", new DateOnly(2026, 11, 20), new TimeOnly(14, 0), false);
            await vm.AddQuickTaskAsync("Tarefa temporária", new DateOnly(2026, 11, 20));
            await vm.AddPaymentAccountAsync("Cartão Teste", PaymentAccountKind.CreditCard, 10, ClosingRuleKind.DaysBeforeDueDate, 7, ClosingDayPurchaseRule.NextCycle);
            await vm.AddPurchaseAsync("Item teste", 5000, new DateOnly(2026, 11, 5), null, vm.PaymentAccounts[0].Id, PurchaseModality.CashOrSingle, 1);
            await vm.AddSubscriptionAsync("Streaming", "Eu", true, 3990, new DateOnly(2026, 12, 1));

            await vm.LoadScheduleAsync();
            vm.RequestDeleteEvent(vm.EventsList.Single());
            await vm.SaveActiveModalAsync();
            Assert.IsEmpty(vm.EventsList);

            vm.RequestDeleteTask(vm.TasksList.Single());
            await vm.SaveActiveModalAsync();
            Assert.IsEmpty(vm.TasksList);

            await vm.NextFinanceMonthAsync();
            var ob = vm.FinanceGroups.SelectMany(g => g.Obligations).Single();
            vm.RequestDeleteObligation(ob);
            await vm.SaveActiveModalAsync();
            Assert.IsEmpty(vm.FinanceGroups);

            await vm.LoadSubscriptionsAsync();
            vm.RequestDeleteSubscription(vm.SubscriptionsList.Single());
            await vm.SaveActiveModalAsync();
            Assert.IsEmpty(vm.SubscriptionsList);

            // 5. Google Contacts account selection & service toggles
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsGoogleContactsSyncAvailable);

            await vm.NavigateAsync(AppSection.Settings);
            await vm.ToggleAccountContactsSyncAsync(vm.ConnectedAccounts.Single());
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.IsTrue(vm.ConfirmActionIsDanger);
            Assert.IsTrue(string.Join(" ", vm.ConfirmActionBulletPoints).Contains("preservados", StringComparison.OrdinalIgnoreCase));
            await vm.RequestModalPrimaryActionAsync();
            Assert.IsFalse(vm.IsGoogleContactsSyncAvailable); // Disabled via service toggle

            await vm.ToggleAccountContactsSyncAsync(vm.ConnectedAccounts.Single());
            Assert.IsTrue(vm.IsGoogleContactsSyncAvailable); // Re-enabled via service toggle

            // Seed one remote Google contact ready to pull
            Guid connectedId = vm.ConnectedAccounts.Single().Id;
            await vm.SetOwnerContextAsync(vm.ContextChoices.Single(choice => choice.AccountId == connectedId));
            string accToken;
            await using (var dbTok = session.CreateDbContext())
            {
                var dbAcc = await dbTok.ConnectedAccounts.AsNoTracking().SingleAsync(a => a.Id == connectedId);
                accToken = session.UnprotectSecret(dbAcc.EncryptedAccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose)!;
            }
            fakeSync.ContactsByToken[accToken] =
            [
                new RemoteContactPayload("people/g-1", "etag-g-1", "Carlos Google", "Carlinhos", 4, 12, 1990,
                    [("+5511977771111", "Celular")], [("carlos@gmail.com", "Pessoal")], [], "Importado")
            ];

            await vm.NavigateAsync(AppSection.People);
            await vm.OpenGoogleContactsManagerAsync();
            Assert.IsTrue(vm.IsManagingGoogleContacts);

            // Pull from Google with confirmation bullet points
            vm.RequestPullGoogleContacts();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.IsNotEmpty(vm.ConfirmActionBulletPoints);
            await vm.SaveActiveModalAsync();

            // A tela da conta Google trabalha apenas com registros pertencentes a ela; Empresa Alfa continua local.
            Assert.AreEqual(1, vm.GoogleContactsTotalCount);
            Assert.AreEqual(1, vm.GoogleContactsSyncedCount);
            Assert.AreEqual(0, vm.GoogleContactsUnsyncedCount);
            Assert.IsTrue(vm.GoogleContactSyncItems.Any(i => i.FullName == "Carlos Google" && i.Status == GoogleContactSyncStatus.Synced));
            Assert.IsFalse(vm.GoogleContactSyncItems.Any(i => i.FullName == "Empresa Alfa"));

            // Editing Carlos Google locally marks him as UnsyncedModified
            await vm.CloseGoogleContactsManagerAsync();
            var carlos = vm.PeopleList.Single(p => p.FullName == "Carlos Google");
            vm.SelectedPerson = carlos;
            vm.SelectedPerson.Nickname = "Carlão";
            await vm.SaveSelectedPersonAsync();

            await vm.OpenGoogleContactsManagerAsync();
            Assert.AreEqual(1, vm.GoogleContactsUnsyncedCount);
            Assert.AreEqual(0, vm.GoogleContactsSyncedCount);
            Assert.IsTrue(vm.GoogleContactSyncItems.Any(i => i.FullName == "Carlos Google" && i.Status == GoogleContactSyncStatus.UnsyncedModified));

            // Sync all pending with confirmation bullet points -> pushes the selected owner's contact and marks it Synced
            vm.RequestSyncAllPendingContacts();
            Assert.IsTrue(vm.IsModalOpen);
            Assert.IsGreaterThanOrEqualTo(3, vm.ConfirmActionBulletPoints.Count);
            await vm.SaveActiveModalAsync();

            Assert.AreEqual(1, vm.GoogleContactsSyncedCount);
            Assert.AreEqual(0, vm.GoogleContactsUnsyncedCount);
            Assert.HasCount(1, fakeSync.UpsertedContacts);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void InputMasks_Format_Dates_Times_And_Phones_Correctly()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dateBox = new System.Windows.Controls.TextBox();
                MaskAssist.SetMask(dateBox, InputMaskKind.Date);
                dateBox.Text = "15081990";
                Assert.AreEqual("15/08/1990", dateBox.Text);

                var timeBox = new System.Windows.Controls.TextBox();
                MaskAssist.SetMask(timeBox, InputMaskKind.Time);
                timeBox.Text = "1430";
                Assert.AreEqual("14:30", timeBox.Text);

                var mobileBox = new System.Windows.Controls.TextBox();
                MaskAssist.SetPhoneType(mobileBox, "Celular");
                MaskAssist.SetMask(mobileBox, InputMaskKind.Phone);
                mobileBox.Text = "11999998888";
                Assert.AreEqual("(11) 99999-8888", mobileBox.Text);

                var landlineBox = new System.Windows.Controls.TextBox();
                MaskAssist.SetPhoneType(landlineBox, "Fixo");
                MaskAssist.SetMask(landlineBox, InputMaskKind.Phone);
                landlineBox.Text = "08001234567";
                Assert.AreEqual("08001234567", landlineBox.Text);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
        {
            Assert.Fail($"InputMasks test failed: {threadEx}");
        }
    }

    [TestMethod]
    public async Task ContactsAutoFilter_ServiceSelection_3WayAuditDiff_And_BlockingConflictResolution_Work()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_audit_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var alertEngine = new AlertEngineService(session, time);
        var today = new TodayQueryService(session, time);
        var import = new ContactImportService(session, time);
        var finance = new FinanceService(session, time);
        var subs = new SubscriptionService(session, time);
        var notes = new NotesService(session, time);
        var fakeAuth = new FakeGoogleAuthPort();
        var fakeSync = new FakeGoogleSyncPort();
        var google = new GoogleSyncOrchestrator(session, fakeAuth, fakeSync, time);
        var contexts = new ContextService(session);
        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, google, time, contexts);

        try
        {
            await vm.CreateVaultAsync("SenhaAudit123", "SenhaAudit123", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // 1. Auto-filtragem de Contatos (maiúsculas, acentos, Começa com, Termina com, Qualquer parte e letra inicial normalizada)
            await vm.NavigateAsync(AppSection.People);
            await vm.AddQuickPersonAsync("Álvaro Costa", "+5511999991111", 10, 4);
            await vm.AddQuickPersonAsync("Marina Costa Silva", "+5511999992222", 20, 6);
            await vm.AddQuickPersonAsync("Empresa Horizonte Ltda", "+551133334444", null, null);
            await vm.AddQuickPersonAsync("JOÃO MENDES", "+5511999993333", 5, 9);

            Assert.AreEqual("A", PhoneNormalizer.GetInitialGroupLetter("Álvaro Costa"));
            Assert.HasCount(4, vm.PeopleList);

            // Auto-filtro imediato em maiúsculo/sem acento sem precisar clicar em botão Pesquisar
            vm.PeopleSearch = "JOAO";
            Assert.HasCount(1, vm.PeopleList);
            Assert.AreEqual("JOÃO MENDES", vm.PeopleList[0].FullName);

            vm.PeopleSearch = "alvaro";
            Assert.HasCount(1, vm.PeopleList);
            Assert.AreEqual("Álvaro Costa", vm.PeopleList[0].FullName);

            // Modo Começa com
            vm.SetPeopleSearchMatchMode("StartsWith");
            vm.PeopleSearch = "MARINA";
            Assert.HasCount(1, vm.PeopleList);
            vm.PeopleSearch = "SILVA";
            Assert.IsEmpty(vm.PeopleList);

            // Modo Termina com
            vm.SetPeopleSearchMatchMode("EndsWith");
            vm.PeopleSearch = "SILVA";
            Assert.HasCount(1, vm.PeopleList);
            Assert.AreEqual("Marina Costa Silva", vm.PeopleList[0].FullName);

            vm.PeopleSearch = "ltda";
            Assert.HasCount(1, vm.PeopleList);
            Assert.AreEqual("Empresa Horizonte Ltda", vm.PeopleList[0].FullName);

            vm.ClearPeopleSearch();
            vm.SetPeopleSearchMatchMode("Contains");
            Assert.HasCount(4, vm.PeopleList);

            // 2. Conectar conta Google inicialmente apenas com Agenda ("às vezes quero só Agenda")
            await vm.NavigateAsync(AppSection.Settings);
            vm.ConnectGoogleScopeContacts = false;
            vm.ConnectGoogleScopeCalendar = true;
            vm.ConnectGoogleScopeTasks = false;
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);

            var acc = vm.ConnectedAccounts.Single();
            Assert.IsFalse(acc.EnableContactsSync);
            Assert.IsTrue(acc.EnableCalendarSync);
            Assert.IsFalse(acc.EnableTasksSync);

            await vm.SetOwnerContextAsync(vm.ContextChoices.Single(choice => choice.AccountId == acc.Id));
            await vm.NavigateAsync(AppSection.SyncAudit);
            var contactsRowDisabled = vm.SyncModuleSummaries.Single(r => r.Domain == SyncAuditDomainKind.Contact);
            var calendarRowEnabled = vm.SyncModuleSummaries.Single(r => r.Domain == SyncAuditDomainKind.Event);
            Assert.IsFalse(contactsRowDisabled.IsServiceEnabled);
            Assert.IsTrue(calendarRowEnabled.IsServiceEnabled);
            Assert.AreEqual(0, contactsRowDisabled.TotalReadyToPush);

            // 3. Habilitar Contatos para a conta (atualizando escopos de teste) e testar Auditoria Base vs Local
            await using (var dbScopes = session.CreateDbContext())
            {
                var dbAcc = await dbScopes.ConnectedAccounts.SingleAsync();
                dbAcc.GrantedScopes = "openid email profile https://www.googleapis.com/auth/contacts https://www.googleapis.com/auth/calendar https://www.googleapis.com/auth/tasks";
                await dbScopes.SaveChangesAsync();
            }
            await vm.NavigateAsync(AppSection.Settings);
            await vm.ToggleAccountContactsSyncAsync(vm.ConnectedAccounts.Single());
            Assert.IsTrue(vm.ConnectedAccounts.Single().EnableContactsSync);

            var accountId = vm.ConnectedAccounts.Single().Id;
            await vm.SetOwnerContextAsync(vm.ContextChoices.Single(choice => choice.AccountId == accountId));

            // O contexto da conta exclui os contatos locais desta sincronização.

            string accToken;
            await using (var dbTok2 = session.CreateDbContext())
            {
                var dbAcc2 = await dbTok2.ConnectedAccounts.AsNoTracking().SingleAsync();
                accToken = session.UnprotectSecret(dbAcc2.EncryptedAccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose)!;
            }
            fakeSync.ContactsByToken[accToken] =
            [
                new RemoteContactPayload(
                    "people/g-audit-1",
                    "etag-base-1",
                    "Roberto Mendes",
                    "Beto",
                    8, 22, 1988,
                    [("+5511988881234", "Celular")],
                    [("roberto@empresa.com", "Trabalho")],
                    [],
                    "Nota original do Google")
            ];

            // Verificar nuvem (puxa Roberto Mendes e grava BaseSnapshotJson)
            await vm.NavigateAsync(AppSection.SyncAudit);
            await vm.CheckGoogleCloudUpdatesAsync();
            Assert.AreEqual(0, vm.SyncAuditConflictCount);
            Assert.AreEqual(0, vm.SyncAuditReadyCount);
            Assert.AreEqual(1, vm.SyncAuditSyncedCount);

            // Editar Roberto Mendes offline localmente
            await vm.NavigateAsync(AppSection.People);
            var roberto = vm.PeopleList.Single(p => p.FullName == "Roberto Mendes");
            vm.SelectedPerson = roberto;
            vm.SelectedPerson.Nickname = "Roberto Diretoria";
            vm.SelectedPerson.Notes = "Atualizado offline com novo cargo";
            await vm.SaveSelectedPersonAsync();

            // Na tela Sincronização e Auditoria, deve listar Roberto Mendes como Pronto para subir mostrando Base vs Local!
            await vm.NavigateAsync(AppSection.SyncAudit);
            Assert.AreEqual(1, vm.SyncAuditReadyCount);
            Assert.AreEqual("1", vm.SyncAuditBadge);
            var auditEntry = vm.FilteredSyncAuditEntries.Single(e => e.Title == "Roberto Mendes");
            Assert.AreEqual(SyncAuditItemState.PendingUpdate, auditEntry.State);
            Assert.IsTrue(auditEntry.CanRevertToGoogleBase);

            var nickDiff = auditEntry.FieldDiffs.Single(d => d.FieldName == "Apelido");
            Assert.AreEqual("Beto", nickDiff.BaseValue);
            Assert.AreEqual("Roberto Diretoria", nickDiff.LocalValue);

            var notesDiff = auditEntry.FieldDiffs.Single(d => d.FieldName == "Observações");
            Assert.AreEqual("Nota original do Google", notesDiff.BaseValue);
            Assert.AreEqual("Atualizado offline com novo cargo", notesDiff.LocalValue);

            // Testar reversão para o dado original do Google e depois reeditar
            vm.RequestRevertAuditItem(auditEntry);
            Assert.IsTrue(vm.IsModalOpen);
            await vm.SaveActiveModalAsync();
            Assert.AreEqual(0, vm.SyncAuditReadyCount);

            await vm.NavigateAsync(AppSection.People);
            roberto = vm.PeopleList.Single(p => p.FullName == "Roberto Mendes");
            Assert.AreEqual("Beto", roberto.Nickname);
            vm.SelectedPerson = roberto;
            vm.SelectedPerson.Nickname = "Roberto Diretoria";
            vm.SelectedPerson.Notes = "Nota editada localmente";
            await vm.SaveSelectedPersonAsync();

            // 4. Simular conflito estilo Git Merge: outra alteração concorrente ocorreu na nuvem Google (etag-cloud-2) antes do usuário baixar!
            fakeSync.ContactsByToken[accToken] =
            [
                new RemoteContactPayload(
                    "people/g-audit-1",
                    "etag-cloud-2",
                    "Roberto Mendes",
                    "Beto Cloud Mobile",
                    8, 22, 1988,
                    [("+5511988881234", "Celular"), ("+5511977779999", "Trabalho")],
                    [("roberto@empresa.com", "Trabalho")],
                    [],
                    "Nota salva pelo celular na nuvem")
            ];

            // Clicar no botão superior "Sincronizar Google": DEVE BARRAR o envio e apontar o conflito!
            fakeSync.UpsertedContacts.Clear();
            await vm.SyncGoogleNowCommand.ExecuteAsync(null);

            Assert.IsEmpty(fakeSync.UpsertedContacts); // NADA foi enviado para sobrescrever a nuvem!
            Assert.IsTrue(vm.HasSyncConflicts);
            Assert.AreEqual(1, vm.SyncAuditConflictCount);
            Assert.AreEqual("! 1", vm.SyncAuditBadge);
            Assert.IsTrue(vm.IsModalOpen); // Modal de bloqueio aberto oferecendo ir para Auditoria

            // Confirmar ida para a Auditoria de Conflitos pelo modal
            await vm.SaveActiveModalAsync();
            Assert.AreEqual(AppSection.SyncAudit, vm.CurrentSection);
            Assert.IsNotNull(vm.SelectedSyncAuditEntry);
            Assert.IsTrue(vm.SelectedSyncAuditEntry!.IsConflict);

            var conflictNick = vm.SelectedSyncAuditEntry.FieldDiffs.Single(d => d.FieldName == "Apelido");
            Assert.IsTrue(conflictNick.IsConflictingPoint);
            Assert.AreEqual("Beto", conflictNick.BaseValue);
            Assert.AreEqual("Roberto Diretoria", conflictNick.LocalValue);
            Assert.AreEqual("Beto Cloud Mobile", conflictNick.RemoteValue);

            // Tentar clicar novamente em "Sincronizar Google" enquanto o conflito continua aberto -> continua BARRADO!
            await vm.SyncGoogleNowCommand.ExecuteAsync(null);
            Assert.IsEmpty(fakeSync.UpsertedContacts);
            vm.CloseModal();

            // 5. Resolver rapidamente com "Mesclar dados (Unir ambos)" -> une o 2º telefone da nuvem + observações locais e da nuvem, destrava o conflito e envia!
            await vm.ResolveConflictMergeCommand.ExecuteAsync(vm.SelectedSyncAuditEntry);
            Assert.IsFalse(vm.HasSyncConflicts);
            Assert.AreEqual(0, vm.SyncAuditConflictCount);
            Assert.AreEqual(1, vm.SyncAuditReadyCount);

            // Agora sem conflitos, "Sincronizar Google" envia com sucesso e grava status OK em Configurações!
            fakeSync.ContactsByToken[accToken] = []; // Nenhuma nova alteração concorrente na nuvem
            await vm.SyncGoogleNowCommand.ExecuteAsync(null);

            Assert.HasCount(1, fakeSync.UpsertedContacts);
            Assert.HasCount(2, fakeSync.UpsertedContacts[0].Phones); // Uniu o celular local + telefone trabalho da nuvem!
            Assert.Contains("Nota salva pelo celular na nuvem", fakeSync.UpsertedContacts[0].Notes!);
            Assert.AreEqual(0, vm.SyncAuditReadyCount);
            Assert.AreEqual(0, vm.SyncAuditConflictCount);

            await vm.NavigateAsync(AppSection.Settings);
            Assert.AreEqual(SyncOutcomeKind.Success, vm.ConnectedAccounts.Single().LastSyncOutcome);
            Assert.Contains("Sucesso", vm.ConnectedAccounts.Single().LastSyncSummary!);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CurrencyBrlMask_SubscriptionModalities_And_FullContactEditing_Work()
    {
        // 1. Máscara BRL estilo caixa eletrônico (empurra da direita para a esquerda) e leitura em centavos
        Assert.AreEqual("0,02", MaskAssist.FormatCurrencyBrl("2"));
        Assert.AreEqual("0,23", MaskAssist.FormatCurrencyBrl("23"));
        Assert.AreEqual("2,39", MaskAssist.FormatCurrencyBrl("239"));
        Assert.AreEqual("23,99", MaskAssist.FormatCurrencyBrl("2399"));
        Assert.AreEqual("1.234,56", MaskAssist.FormatCurrencyBrl("123456"));

        Assert.IsTrue(MainViewModel.TryParseBrlToCents("23,99", out var c1) && c1 == 2399);
        Assert.IsTrue(MainViewModel.TryParseBrlToCents("1.234,56", out var c2) && c2 == 123456);
        Assert.IsTrue(MainViewModel.TryParseBrlToCents("R$ 0,02", out var c3) && c3 == 2);
        Assert.IsTrue(MainViewModel.TryParseBrlToCents("79.50", out var c4) && c4 == 7950);

        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        try
        {
            await vm.CreateVaultAsync("SenhaFull123", "SenhaFull123", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // 2. Assinatura com modalidade Anual e edição para Personalizada
            vm.OpenNewSubscriptionModal();
            vm.ModalSubService = "Google AI Pro";
            vm.ModalSubAmount = "239,90";
            vm.ModalSubBillingOption = vm.SubscriptionBillingOptions.First(o => o.Key == "Annual");
            await vm.SaveActiveModalAsync();

            Assert.HasCount(1, vm.SubscriptionsList);
            var sub = vm.SubscriptionsList[0];
            Assert.AreEqual(23990, sub.InformativeAmountCents);
            Assert.AreEqual(RecurrenceUnit.Years, sub.PeriodUnit);
            Assert.AreEqual(1, sub.PeriodInterval);
            Assert.AreEqual(1999, MainViewModel.ComputeMonthlyEquivalentCents(sub));

            vm.OpenEditSubscriptionModal(sub);
            Assert.AreEqual("Annual", vm.ModalSubBillingOption?.Key);
            vm.ModalSubBillingOption = vm.SubscriptionBillingOptions.First(o => o.IsCustom);
            Assert.IsTrue(vm.IsModalSubCustomBilling);
            vm.ModalSubCustomInterval = "4";
            vm.ModalSubCustomUnit = RecurrenceUnit.Months;
            await vm.SaveActiveModalAsync();

            Assert.AreEqual(RecurrenceUnit.Months, vm.SubscriptionsList[0].PeriodUnit);
            Assert.AreEqual(4, vm.SubscriptionsList[0].PeriodInterval);

            // 3. Contato com edição completa de todos os campos
            vm.OpenNewPersonModal();
            vm.ModalPersonFullName = "Marina Silva";
            vm.ModalPersonNickname = "Mari";
            vm.ModalPersonBirthday = "15/08/1992";
            vm.ModalPersonPhones[0].Number = "(11) 98888-7777";
            vm.ModalPersonEmails[0].Email = "marina@pessoal.com";
            vm.AddModalPersonEmail();
            vm.ModalPersonEmails[1].Label = "Trabalho";
            vm.ModalPersonEmails[1].Email = "marina@empresa.com";
            vm.AddModalPersonAddress();
            vm.ModalPersonAddresses[0].Label = "Casa";
            vm.ModalPersonAddresses[0].AddressText = "Av. Paulista, 1000";
            vm.AddModalPersonSocialProfile();
            vm.ModalPersonSocialProfiles[0].Platform = "Instagram";
            vm.ModalPersonSocialProfiles[0].HandleOrUrl = "@marina.silva";
            vm.ModalPersonExcludeFromGoogleSync = true;
            vm.ModalPersonNotes = "Contato completo";
            await vm.SaveActiveModalAsync();

            Assert.HasCount(1, vm.PeopleList);
            var saved = vm.PeopleList[0];
            Assert.AreEqual(15, saved.BirthdayDay);
            Assert.AreEqual(8, saved.BirthdayMonth);
            Assert.AreEqual(1992, saved.BirthdayYear);
            Assert.IsTrue(saved.ExcludeFromGoogleSync);
            Assert.HasCount(2, saved.Emails);
            Assert.HasCount(1, saved.Addresses);
            Assert.AreEqual("Av. Paulista, 1000", saved.Addresses[0].AddressText);
            Assert.HasCount(1, saved.SocialProfiles);
            Assert.AreEqual("@marina.silva", saved.SocialProfiles[0].HandleOrUrl);

            vm.OpenEditPersonModal(saved);
            Assert.IsTrue(vm.IsModalPersonEdit);
            Assert.AreEqual("15/08/1992", vm.ModalPersonBirthday);
            Assert.HasCount(2, vm.ModalPersonEmails);
            Assert.HasCount(1, vm.ModalPersonAddresses);
            Assert.HasCount(1, vm.ModalPersonSocialProfiles);
            Assert.IsTrue(vm.ModalPersonExcludeFromGoogleSync);
            vm.CloseModal();
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PersonConfirmSave_AutoSaveCheckboxes_Converters_And_IndependentDomainSync_Work()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_ux_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var alertEngine = new AlertEngineService(session, time);
        var today = new TodayQueryService(session, time);
        var import = new ContactImportService(session, time);
        var finance = new FinanceService(session, time);
        var subs = new SubscriptionService(session, time);
        var notes = new NotesService(session, time);
        var fakeAuth = new FakeGoogleAuthPort();
        var fakeSync = new FakeGoogleSyncPort();
        var google = new GoogleSyncOrchestrator(session, fakeAuth, fakeSync, time);
        var contexts = new ContextService(session);
        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, google, time, contexts);
        try
        {
            await vm.CreateVaultAsync("SenhaUX123", "SenhaUX123", Argon2Parameters.FastForTests);
            vm.HasConfirmedRecoverySaved = true;
            await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);

            // 1. Confirmação Sim/Não ao salvar contato pelo fluxo primário do modal
            vm.OpenNewPersonModal();
            vm.ModalPersonFullName = "José Silva";
            vm.ModalPersonBirthday = "10/04/1985";
            await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsPersonSaveConfirmOpen);
            Assert.IsTrue(vm.IsModalOpen);

            // Escolher "Não" preserva os campos digitados sem fechar o modal
            vm.CancelPersonSave();
            Assert.IsFalse(vm.IsPersonSaveConfirmOpen);
            Assert.IsTrue(vm.IsModalOpen);
            Assert.AreEqual("José Silva", vm.ModalPersonFullName);

            // Escolher "Sim" grava o contato
            await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
            await vm.ConfirmPersonSaveCommand.ExecuteAsync(null);
            Assert.IsFalse(vm.IsModalOpen);
            Assert.HasCount(1, vm.PeopleList);

            // 2. Auto-save dos checkboxes na ficha sem botão "Salvar alterações"
            vm.SelectedPerson = vm.PeopleList[0];
            vm.SelectedPerson.MuteBirthdays = true;
            await vm.ToggleSelectedPersonMuteBirthdaysCommand.ExecuteAsync(null);
            vm.SelectedPerson.ExcludeFromGoogleSync = true;
            await vm.ToggleSelectedPersonExcludeGoogleSyncCommand.ExecuteAsync(null);

            await vm.LoadPeopleAsync();
            var reloadedPerson = vm.PeopleList.Single(p => p.FullName == "José Silva");
            Assert.IsTrue(reloadedPerson.MuteBirthdays);
            Assert.IsTrue(reloadedPerson.ExcludeFromGoogleSync);

            // 3. Conversores: PersonSummaryConv não repete "Registro local" vazio; SubscriptionRenewalBadgeConv avisa renovação
            var summaryConv = new MeridianDesk.App.Converters.PersonSummaryConverter();
            var emptyPerson = new Person { FullName = "Sem Extras" };
            Assert.AreEqual(string.Empty, summaryConv.Convert(emptyPerson, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture));

            var renewalConv = new MeridianDesk.App.Converters.SubscriptionRenewalBadgeConverter();
            var todayLocal = DateOnly.FromDateTime(DateTime.Now);
            var subToday = new SubscriptionItem { ServiceName = "Hoje", NextRenewalDate = todayLocal };
            var subFuture = new SubscriptionItem { ServiceName = "Longe", NextRenewalDate = todayLocal.AddDays(90) };
            Assert.AreEqual("Renova hoje", renewalConv.Convert(subToday, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture));
            Assert.AreEqual(string.Empty, renewalConv.Convert(subFuture, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture));

            // 4. Sincronização por aba/domínio independente: Tarefas sincroniza mesmo com conflito em Contatos
            await vm.NavigateAsync(AppSection.Settings);
            vm.ConnectGoogleScopeContacts = true;
            vm.ConnectGoogleScopeCalendar = true;
            vm.ConnectGoogleScopeTasks = true;
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            var acc = vm.ConnectedAccounts.Single();
            await vm.SetOwnerContextAsync(vm.ContextChoices.Single(choice => choice.AccountId == acc.Id));

            using (var db = session.CreateDbContext())
            {
                var contact = new Person { OwnerAccountId = acc.Id, FullName = "Conflito Contato", Nickname = "LocalEdit" };
                contact.Provenances.Add(new PersonProvenance
                {
                    SourceKind = ContactSourceKind.GooglePeople,
                    ExternalAccountId = acc.Id.ToString(),
                    ExternalRecordId = "people/c-conflict",
                    SyncState = SyncState.NeedsAttention
                });
                db.People.Add(contact);

                var taskList = new TaskListSource
                {
                    ConnectedAccountId = acc.Id,
                    ExternalTaskListId = "@default",
                    Name = "Minhas tarefas"
                };
                db.TaskListSources.Add(taskList);
                db.TodoTasks.Add(new TodoTask
                {
                    OwnerAccountId = acc.Id,
                    TaskListSourceId = taskList.Id,
                    Title = "Tarefa livre para subir",
                    SyncState = SyncState.Pending,
                    IsStarred = true
                });
                await db.SaveChangesAsync();
            }

            await vm.NavigateAsync(AppSection.SyncAudit);
            Assert.AreEqual("! 1", vm.SyncAuditContactsBadgeCount);
            Assert.AreEqual("1", vm.SyncAuditTasksBadgeCount);
            Assert.IsTrue(vm.ActiveDomainHasConflicts); // Na aba Contatos há conflito

            // Trocar para aba Tarefas -> não bloqueado por Contatos e sincroniza Tarefas!
            vm.SetSyncAuditDomainFilter("Task");
            Assert.IsFalse(vm.ActiveDomainHasConflicts);
            await vm.SyncActiveAuditDomainCommand.ExecuteAsync(null);

            Assert.HasCount(1, fakeSync.UpsertedTasks);
            Assert.AreEqual("Tarefa livre para subir", fakeSync.UpsertedTasks[0].Title);
            Assert.AreEqual(string.Empty, vm.SyncAuditTasksBadgeCount);
            Assert.AreEqual("! 1", vm.SyncAuditContactsBadgeCount); // Conflito de Contato intacto e isolado
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
