using System.Globalization;
using System.Windows;
using MeridianDesk.App.Converters;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Accounts;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Deployment;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Focus;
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
public sealed class MainViewModelTests
{
    private static (MainViewModel Vm, VaultSessionService Session, string Root) CreateVm(
        DateTimeOffset nowUtc,
        FakeGoogleAuthPort? authPort = null,
        IVaultSelectionPreferences? vaultSelectionPreferences = null,
        VaultPaths? initialPaths = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_{Guid.NewGuid():N}");
        var paths = initialPaths ?? VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(nowUtc);
        var session = new VaultSessionService(time, paths);

        var alertEngine = new AlertEngineService(session, time);
        var today = new TodayQueryService(session, time);
        var import = new ContactImportService(session, time);
        var finance = new FinanceService(session, time);
        var subs = new SubscriptionService(session, time);
        var notes = new NotesService(session, time);
        var google = new GoogleSyncOrchestrator(session, authPort ?? new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);
        var accountSync = new AccountSyncRouter(session, [google]);

        var vm = new MainViewModel(
            session,
            today,
            alertEngine,
            import,
            finance,
            subs,
            notes,
            accountSync,
            time,
            vaultSelectionPreferences: vaultSelectionPreferences);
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
            Assert.IsFalse(string.IsNullOrWhiteSpace(vm.VaultIdDisplay));
            Assert.IsTrue(vm.IsLocked);

            var sheetText = vm.BuildRecoverySheetText();
            Assert.Contains(vm.VaultIdDisplay, sheetText);
            Assert.Contains(vm.PendingRecoveryKey, sheetText);
            Assert.DoesNotContain("SenhaVm123", sheetText);

            var sheetPath = Path.Combine(root, "ficha-recuperacao.txt");
            var saveSheetRes = await vm.SaveRecoverySheetToFileAsync(sheetPath);
            Assert.IsTrue(saveSheetRes.IsSuccess, saveSheetRes.ErrorMessage);
            var savedSheetContent = await File.ReadAllTextAsync(sheetPath);
            Assert.Contains(vm.VaultIdDisplay, savedSheetContent);
            Assert.Contains(vm.PendingRecoveryKey, savedSheetContent);
            Assert.DoesNotContain("SenhaVm123", savedSheetContent);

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
            await vm.NavigateAsync(AppSection.People);
            await vm.AddQuickPersonAsync("Ana Santos", "+5511977776667", 1, 12);
            await vm.AddQuickPersonAsync("João Lima", "+5511977776668", 15, 5);
            vm.PeopleSearch = "João";
            await vm.NavigateAsync(AppSection.Today);
            await vm.OpenTodayBirthdaysShortcutAsync();
            Assert.IsTrue(vm.ShowingPeriodBirthdays);
            Assert.HasCount(2, vm.PeopleList);
            Assert.IsTrue(vm.PeopleList.All(person => vm.TodayPeriodBirthdays.Any(card => card.PersonId == person.Id)));
            await vm.SetPeopleFilterAsync("All");
            Assert.HasCount(3, vm.PeopleList);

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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CreatingNewVaultSavesItAsPrincipalForTheNextLaunch()
    {
        var setupRoot = Path.Combine(Path.GetTempPath(), $"md_vm_selected_{Guid.NewGuid():N}");
        var dataDirectory = Path.Combine(setupRoot, "vaults");
        var portableDirectory = Path.Combine(setupRoot, "portable");
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(portableDirectory);
        var environment = new AppDeploymentEnvironment(
            Path.Combine(portableDirectory, "MeridianDesk.exe"),
            portableDirectory,
            Path.Combine(setupRoot, "installed"),
            Path.Combine(setupRoot, "local", "vaults"));
        var preferences = new JsonVaultSelectionPreferences(environment);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));

        try
        {
            Guid firstVaultId;
            string firstVaultPath;
            using (var first = new VaultSessionService(time, VaultPaths.CreateDefault(dataDirectory)))
            {
                Assert.IsTrue((await first.CreateVaultAsync("SenhaPrimeiro123", "A", Argon2Parameters.FastForTests)).IsSuccess);
                firstVaultId = first.CurrentMetadata!.VaultId;
                firstVaultPath = first.Paths.VaultFilePath;
                first.CloseVault();
            }
            preferences.SetSelectedVault(new VaultSelectionReference(firstVaultPath, firstVaultId));

            var (vm, session, root) = CreateVm(
                time.GetUtcNow(),
                vaultSelectionPreferences: preferences,
                initialPaths: VaultPaths.CreateDefault(dataDirectory));
            try
            {
                vm.Gate.StartNewVaultCreation();
                vm.Gate.VaultNameInput = "B";
                var created = await vm.CreateVaultAsync("SenhaSegundo123", "SenhaSegundo123", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);

                var selected = preferences.GetSelectedVault();
                Assert.IsNotNull(selected);
                Assert.AreEqual(Path.GetFullPath(session.Paths.VaultFilePath), selected.FilePath);
                Assert.IsFalse(firstVaultId == selected.ExpectedVaultId, "Creating a new vault must assign a new VaultId.");
                Assert.AreEqual(selected.ExpectedVaultId, session.CurrentMetadata!.VaultId);

                vm.HasConfirmedRecoverySaved = true;
                await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
                await session.CloseVaultAsync();

                var reopenedPaths = VaultPaths.ForFile(selected.FilePath);
                using var reopened = new VaultSessionService(time, reopenedPaths);
                var gate = new VaultGateViewModel(reopened, vaultSelectionPreferences: preferences);
                Assert.AreEqual(Path.GetFullPath(selected.FilePath), reopened.Paths.VaultFilePath);
                Assert.IsFalse(gate.HasSelectedVaultIdentityConflict);
                Assert.IsTrue((await gate.TryUnlockOrPrepareUpgradeAsync("SenhaSegundo123")).IsSuccess);
                Assert.AreEqual(selected.ExpectedVaultId, reopened.CurrentMetadata!.VaultId);
            }
            finally
            {
                session.Dispose();
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }
        finally
        {
            if (Directory.Exists(setupRoot))
                Directory.Delete(setupRoot, recursive: true);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var accountSync = new AccountSyncRouter(session, [orchestrator]);
            var contexts = new ContextService(session);
            var alertEngine = new AlertEngineService(session, time);
            var today = new TodayQueryService(session, time);
            var import = new ContactImportService(session, time, contexts);
            var finance = new FinanceService(session, time, contexts);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, accountSync, time, contexts);
            Assert.IsTrue((await vm.UnlockVaultAsync("SenhaScope123")).IsSuccess);

            var accountA = (await orchestrator.ConnectAccountAsync(["contacts", "calendar", "tasks"])).Value!;
            var accountB = (await orchestrator.ConnectAccountAsync(["contacts", "calendar", "tasks"])).Value!;
            var tokenA = session.UnprotectSecret(accountA.EncryptedAccessToken, MeridianDesk.Core.Vault.VaultCrypto.AccountAccessTokenPurpose)!;
            var tokenB = session.UnprotectSecret(accountB.EncryptedAccessToken, MeridianDesk.Core.Vault.VaultCrypto.AccountAccessTokenPurpose)!;

            await contexts.SetCurrentAsync(OwnerContext.ForAccount(accountA.Id));
            await vm.RefreshOwnerContextsAsync();
            await vm.SyncGoogleNowAsync();
            CollectionAssert.AreEqual(new[] { tokenA }, syncPort.FetchedContactTokens);

            syncPort.FetchedContactTokens.Clear();
            await contexts.SetCurrentAsync(OwnerContext.Local);
            await vm.RefreshOwnerContextsAsync();
            await vm.SyncGoogleNowAsync();
            Assert.IsEmpty(syncPort.FetchedContactTokens);

            await contexts.SetCurrentAsync(OwnerContext.All);
            await vm.RefreshOwnerContextsAsync();
            await vm.SyncGoogleNowAsync();
            CollectionAssert.AreEquivalent(new[] { tokenA, tokenA, tokenB, tokenB }, syncPort.FetchedContactTokens);
        }
        finally
        {
            session.CloseVault();
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var accountSync = new AccountSyncRouter(session, [google]);
            focus = new FocusDockService(session, time);
            await focus.ActivateAsync();
            var removal = new AccountRemovalService(session, focus);
            var vm = new MainViewModel(session, today, alertEngine, import, finance, subscriptions, notes,
                accountSync, time, contexts, accountRemovalService: removal);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            Assert.Contains(MeridianDesk.Core.Common.DomainPrimitives.FormatCurrency(3334), vm.PurchasePreviewText);
            Assert.Contains(MeridianDesk.Core.Common.DomainPrimitives.FormatCurrency(3333), vm.PurchasePreviewText);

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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            var start = vm.TodayMinDate.AddDays(1);
            Assert.AreEqual(start.AddDays(14), vm.TodayMaxDate);
            Assert.AreEqual($"{start:d} – {vm.TodayMaxDate:d}", vm.DashboardPeriodRange);
            Assert.AreEqual(MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Today_NextDays, 15), vm.DashboardPeriodTabLabel);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
                    if (vm.TasksList.Count > 0)
                        vm.SelectedTask = vm.TasksList[0];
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
                    foreach (var tab in new[] { "Security", "Transfer", "Google" })
                    {
                        vm.SelectSettingsTabCommand.Execute(tab);
                        Capture(window, screenshotDir, $"section_Settings_{tab}.png");
                    }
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task GoogleTasks_Lists_Starred_Unscheduled_Recurrence_And_Subtasks_Work()
    {
        var fakeAuth = new FakeGoogleAuthPort();
        var (vm, session, root) = CreateVm(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero), fakeAuth);
        using var focusDock = new FocusDockService(session, new FakeTimeProvider(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero)));
        var accountRemoval = new AccountRemovalService(session, focusDock);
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
            Assert.IsNull(vm.ConnectedAccounts.Single().EncryptedAccessToken);

            await using (var dbSec = session.CreateDbContext())
            {
                var persistedProfile = await dbSec.GoogleOAuthProfiles.AsNoTracking().SingleAsync();
                Assert.StartsWith(VaultCrypto.SecretCipherPrefix, persistedProfile.EncryptedClientId);
                Assert.DoesNotContain("12345.apps.googleusercontent.com", persistedProfile.EncryptedClientId);
                Assert.AreEqual("12345.apps.googleusercontent.com",
                    session.UnprotectSecret(persistedProfile.EncryptedClientId, VaultCrypto.OAuthClientIdPurpose));
                Assert.AreEqual("sec-abc",
                    session.UnprotectSecret(persistedProfile.EncryptedClientSecret, VaultCrypto.OAuthClientSecretPurpose));
            }

            // Substituição (overwrite) funciona apenas preenchendo nova credencial completa e conectando novamente
            vm.StageGoogleOAuthDraft(null, "apenas-segredo-sem-id");
            Assert.IsFalse(vm.CanStartGoogleConnection);
            StringAssert.Contains(vm.GoogleConnectionHint, "Client ID");
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            Assert.Contains("Client ID", vm.StatusMessage ?? string.Empty);

            vm.StageGoogleOAuthDraft("99999.apps.googleusercontent.com", "sec-xyz");
            Assert.IsTrue(vm.CanStartGoogleConnection);
            vm.ConnectGoogleScopeContacts = vm.ConnectGoogleScopeCalendar = vm.ConnectGoogleScopeTasks = false;
            Assert.IsFalse(vm.CanStartGoogleConnection);
            Assert.AreEqual(MeridianDesk.Core.Resources.Strings.Mod_SelectOneServiceBeforeConnect, vm.GoogleConnectionHint);
            vm.ConnectGoogleScopeContacts = vm.ConnectGoogleScopeCalendar = vm.ConnectGoogleScopeTasks = true;
            Assert.IsTrue(vm.CanStartGoogleConnection);
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            await using (var dbReplaced = session.CreateDbContext())
            {
                var replacedProfiles = await dbReplaced.GoogleOAuthProfiles.AsNoTracking().ToListAsync();
                Assert.IsTrue(replacedProfiles.Any(profile =>
                    session.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.OAuthClientIdPurpose) == "99999.apps.googleusercontent.com" &&
                    session.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.OAuthClientSecretPurpose) == "sec-xyz"));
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
            Assert.IsEmpty(vm.ConnectedAccounts);
            vm.RequestRemoveGoogleOAuthCredential();
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.IsFalse(vm.ConfirmActionIsInfoOnly);
            await vm.SaveActiveModalAsync();
            Assert.IsFalse(vm.HasSavedGoogleOAuthCredentials);
            Assert.IsFalse(vm.IsGoogleOAuthConfigured);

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
            var oauthEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                oauthAdapter.AuthorizeInteractiveAsync(["openid"]));
            Assert.Contains("credencial OAuth", oauthEx.Message);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UxFlows_SelectionReset_NoteGroupSafety_Deletions_MultiPhone_And_ContactsAudit_Work()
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
        var accountSync = new AccountSyncRouter(session, [google]);
        var contexts = new ContextService(session);
        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, accountSync, time, contexts);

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

            // 5. Google Contacts account service toggles & SyncAudit isolation
            await vm.ConnectGoogleAccountCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.ConnectedAccounts.Single().EnableContactsSync);

            await vm.NavigateAsync(AppSection.Settings);
            await vm.ToggleAccountContactsSyncAsync(vm.ConnectedAccounts.Single());
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.IsTrue(vm.ConfirmActionIsDanger);
            Assert.Contains("preservados", string.Join(" ", vm.ConfirmActionBulletPoints), StringComparison.OrdinalIgnoreCase);
            await vm.RequestModalPrimaryActionAsync();
            Assert.IsFalse(vm.ConnectedAccounts.Single().EnableContactsSync); // Disabled via service toggle

            await vm.ToggleAccountContactsSyncAsync(vm.ConnectedAccounts.Single());
            Assert.IsTrue(vm.ConnectedAccounts.Single().EnableContactsSync); // Re-enabled via service toggle

            // Seed one remote Google contact ready to pull
            Guid connectedId = vm.ConnectedAccounts.Single().Id;
            await vm.SetOwnerContextAsync(vm.ContextChoices.Single(choice => choice.AccountId == connectedId));
            string accToken;
            await using (var dbTok = session.CreateDbContext())
            {
                var dbAcc = await dbTok.ConnectedAccounts.AsNoTracking().SingleAsync(a => a.Id == connectedId);
                accToken = session.UnprotectSecret(dbAcc.EncryptedAccessToken, VaultCrypto.AccountAccessTokenPurpose)!;
            }
            fakeSync.ContactsByToken[accToken] =
            [
                new RemoteContactPayload("people/g-1", "etag-g-1", "Carlos Google", "Carlinhos", 4, 12, 1990,
                    [("+5511977771111", "Celular")], [("carlos@gmail.com", "Pessoal")], [], "Importado")
            ];

            await vm.NavigateAsync(AppSection.SyncAudit);
            vm.SetSyncAuditDomainFilter("Contact");
            await vm.SyncActiveAuditDomainCommand.ExecuteAsync(null);

            // A tela da conta Google trabalha apenas com registros pertencentes a ela; Empresa Alfa continua local.
            await vm.NavigateAsync(AppSection.People);
            Assert.IsTrue(vm.PeopleList.Any(p => p.FullName == "Carlos Google" && p.OwnerAccountId == connectedId));
            Assert.IsFalse(vm.PeopleList.Any(p => p.FullName == "Empresa Alfa"));

            // Editing Carlos Google locally marks him Pending -> SyncAudit pushes update
            var carlos = vm.PeopleList.Single(p => p.FullName == "Carlos Google");
            vm.SelectedPerson = carlos;
            vm.SelectedPerson.Nickname = "Carlão";
            await vm.SaveSelectedPersonAsync();

            await vm.NavigateAsync(AppSection.SyncAudit);
            vm.SetSyncAuditDomainFilter("Contact");
            Assert.IsTrue(vm.FilteredSyncAuditEntries.Any(e => e.Title == "Carlos Google"));
            await vm.SyncActiveAuditDomainCommand.ExecuteAsync(null);

            Assert.HasCount(1, fakeSync.UpsertedContacts);
            Assert.AreEqual("Carlão", fakeSync.UpsertedContacts[0].Nickname);
        }
        finally
        {
            session.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
        var accountSync = new AccountSyncRouter(session, [google]);
        var contexts = new ContextService(session);
        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, accountSync, time, contexts);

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
                accToken = session.UnprotectSecret(dbAcc2.EncryptedAccessToken, VaultCrypto.AccountAccessTokenPurpose)!;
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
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
        var accountSync = new AccountSyncRouter(session, [google]);
        var contexts = new ContextService(session);
        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, accountSync, time, contexts);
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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ContextVmHarness : IDisposable
    {
        public required MainViewModel Vm { get; init; }
        public required VaultSessionService Session { get; init; }
        public required ContextService ContextService { get; init; }
        public required GoogleAccountLifecycleTests.MemoryAppDataDrive Drive { get; init; }
        public required GooglePrivateVaultSyncService PrivateVault { get; init; }
        public required GoogleRecordTransferService TransferService { get; init; }
        public required FakeGoogleSyncPort SyncPort { get; init; }
        public required FakeGoogleAuthPort AuthPort { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required string Root { get; init; }

        public void Dispose()
        {
            Session.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static async Task<ContextVmHarness> CreateContextAwareVmAsync(DateTimeOffset nowUtc)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_ctxvm_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(nowUtc);
        var session = new VaultSessionService(time, paths);
        var createRes = await session.CreateVaultAsync("SenhaCtxVm123", Argon2Parameters.FastForTests);
        Assert.IsTrue(createRes.IsSuccess, createRes.ErrorMessage);

        var authPort = new FakeGoogleAuthPort();
        var syncPort = new FakeGoogleSyncPort();
        var drive = new GoogleAccountLifecycleTests.MemoryAppDataDrive(
            token => token.Contains("acc-b", StringComparison.Ordinal) || token.Contains("work", StringComparison.Ordinal)
                ? "account-b"
                : "account-a");
        var contextService = new ContextService(session);
        var accountCoordinator = new AccountOperationCoordinator();
        var mutationCoordinator = new RecordMutationCoordinator();
        var tokenProvider = new GoogleAccountAccessTokenProvider(session, authPort, time);
        var privateVault = new GooglePrivateVaultSyncService(drive, session, time);
        var transferPort = new GoogleRecordTransferPort(session, syncPort, tokenProvider, privateVault);
        var diagnosticLog = new TransferDiagnosticLog(Path.Combine(root, "diag.log"));
        var transferService = new GoogleRecordTransferService(session, transferPort, time, accountCoordinator, diagnosticLog, mutationCoordinator);
        var focusDock = new FocusDockService(session, time, mutationCoordinator, accountCoordinator);
        var removalService = new AccountRemovalService(session, focusDock, privateVault, accountCoordinator);
        var changeHistory = new ChangeHistoryService(session, time);
        var alertEngine = new AlertEngineService(session, time, null, contextService, accountCoordinator, mutationCoordinator);
        var today = new TodayQueryService(session, time, contextService);
        var import = new ContactImportService(session, time, contextService, accountCoordinator, mutationCoordinator);
        var finance = new FinanceService(session, time, contextService, accountCoordinator, mutationCoordinator);
        var subs = new SubscriptionService(session, time, contextService, accountCoordinator, mutationCoordinator);
        var notes = new NotesService(session, time, contextService, accountCoordinator, mutationCoordinator);
        var google = new GoogleSyncOrchestrator(session, authPort, syncPort, time,
            privateVaultSync: privateVault, operationCoordinator: accountCoordinator, recordMutationCoordinator: mutationCoordinator);
        var accountSync = new AccountSyncRouter(session, [google], accountCoordinator);

        var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, accountSync, time,
            contextService: contextService, accountRemovalService: removalService, changeHistoryService: changeHistory,
            recordTransferService: transferService, recordMutationCoordinator: mutationCoordinator, accountOperationCoordinator: accountCoordinator);
        vm.HasConfirmedRecoverySaved = true;
        await vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null);
        await vm.RefreshOwnerContextsAsync();

        return new ContextVmHarness
        {
            Vm = vm,
            Session = session,
            ContextService = contextService,
            Drive = drive,
            PrivateVault = privateVault,
            TransferService = transferService,
            SyncPort = syncPort,
            AuthPort = authPort,
            Time = time,
            Root = root
        };
    }

    [TestMethod]
    public async Task MultiAccountSources_DefaultIds_ModalScoping_And_CalendarFilters_Work()
    {
        using var harness = await CreateContextAwareVmAsync(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var vm = harness.Vm;

        var accPersonal = new ConnectedAccount
        {
            ExternalAccountId = "acc-a",
            Email = "pessoal@example.test",
            DisplayName = "Pessoal",
            UserLabel = "Pessoal",
            EncryptedAccessToken = "tok-acc-a",
            TokenExpiresAtUtc = harness.Time.GetUtcNow().AddHours(1)
        };
        var accWork = new ConnectedAccount
        {
            ExternalAccountId = "acc-b",
            Email = "trabalho@example.test",
            DisplayName = "Trabalho",
            UserLabel = "Trabalho",
            EncryptedAccessToken = "tok-acc-b",
            TokenExpiresAtUtc = harness.Time.GetUtcNow().AddHours(1)
        };

        var localNoteGroup = new NoteGroup { OwnerAccountId = null, Name = "Grupo Local" };
        var personalNoteGroup = new NoteGroup { OwnerAccountId = accPersonal.Id, Name = "Grupo Pessoal" };
        var workNoteGroup = new NoteGroup { OwnerAccountId = accWork.Id, Name = "Grupo Trabalho" };

        var localPayAcc = new PaymentAccount { OwnerAccountId = null, Name = "Carteira Local", Kind = PaymentAccountKind.StandaloneAccount };
        var workPayAcc = new PaymentAccount { OwnerAccountId = accWork.Id, Name = "Cartão Trabalho", Kind = PaymentAccountKind.CreditCard };

        var personalCal = new CalendarSource { ConnectedAccountId = accPersonal.Id, ExternalCalendarId = "cal-personal", Name = "Agenda Pessoal", ColorHex = "#2563EB", IsDefault = true, IsPrimary = true };
        var workCal = new CalendarSource { ConnectedAccountId = accWork.Id, ExternalCalendarId = "cal-work", Name = "Agenda Trabalho", ColorHex = "#16A34A", IsDefault = true, IsPrimary = true };

        var personalTaskList = new TaskListSource { ConnectedAccountId = accPersonal.Id, ExternalTaskListId = "@default", Name = "Lista Pessoal", IsDefault = true };
        var workTaskList = new TaskListSource { ConnectedAccountId = accWork.Id, ExternalTaskListId = "@default", Name = "Lista Trabalho", IsDefault = true };

        await using (var db = harness.Session.CreateDbContext())
        {
            db.ConnectedAccounts.AddRange(accPersonal, accWork);
            db.NoteGroups.AddRange(localNoteGroup, personalNoteGroup, workNoteGroup);
            db.PaymentAccounts.AddRange(localPayAcc, workPayAcc);
            db.CalendarSources.AddRange(personalCal, workCal);
            db.TaskListSources.AddRange(personalTaskList, workTaskList);
            await db.SaveChangesAsync();
        }

        await vm.RefreshOwnerContextsAsync();
        await vm.SetOwnerContextAsync(vm.ContextChoices.Single(c => c.Context.Kind == OwnerContextKind.All));

        // 1. Scoped Note & Purchase modal collections track SelectedCreationOwnerChoice
        await vm.OpenNewNoteModalCommand.ExecuteAsync(null);
        vm.SelectedCreationOwnerChoice = vm.AvailableOwnerChoices.Single(c => c.AccountId == accWork.Id);
        Assert.HasCount(1, vm.ModalNoteGroups);
        Assert.AreEqual(workNoteGroup.Id, vm.ModalNoteGroups[0].Id);
        vm.RequestModalClose();

        await vm.OpenNewPurchaseModalCommand.ExecuteAsync(null);
        vm.SelectedCreationOwnerChoice = vm.AvailableOwnerChoices.Single(c => c.AccountId == accWork.Id);
        Assert.HasCount(1, vm.ModalPurchaseAccounts);
        Assert.AreEqual(workPayAcc.Id, vm.ModalPurchaseAccounts[0].Id);
        vm.RequestModalClose();

        // 2. AddEventAsync and AddQuickTaskAsync inherit owner's default CalendarSourceId / TaskListSourceId
        vm.SelectedCreationOwnerChoice = vm.AvailableOwnerChoices.Single(c => c.AccountId == accPersonal.Id);
        await vm.AddEventAsync("Dentista", new DateOnly(2026, 12, 4), new TimeOnly(9, 0), false);
        vm.SelectedCreationOwnerChoice = vm.AvailableOwnerChoices.Single(c => c.AccountId == accWork.Id);
        await vm.AddEventAsync("Reunião Trimestral", new DateOnly(2026, 12, 4), new TimeOnly(14, 0), false);
        await vm.AddQuickTaskAsync("Enviar relatório", new DateOnly(2026, 12, 4));

        await using (var verifyDb = harness.Session.CreateDbContext())
        {
            var evPersonal = await verifyDb.ScheduleEvents.SingleAsync(e => e.Title == "Dentista");
            var evWork = await verifyDb.ScheduleEvents.SingleAsync(e => e.Title == "Reunião Trimestral");
            var taskWork = await verifyDb.TodoTasks.SingleAsync(t => t.Title == "Enviar relatório");

            Assert.AreEqual(personalCal.Id, evPersonal.CalendarSourceId);
            Assert.AreEqual(workCal.Id, evWork.CalendarSourceId);
            Assert.AreEqual(workTaskList.Id, taskWork.TaskListSourceId);
            Assert.AreEqual("Lista Trabalho", taskWork.ListName);

            verifyDb.Notes.Add(new NoteItem { OwnerAccountId = accPersonal.Id, GroupId = personalNoteGroup.Id, Title = "Nota Pessoal", Body = "Texto" });
            await verifyDb.SaveChangesAsync();
        }

        // 3. Inline Note editor group selector only offers same-owner groups
        await vm.NavigateAsync(AppSection.Notes);
        vm.SelectedNote = vm.NotesList.Single(n => n.Title == "Nota Pessoal");
        Assert.HasCount(1, vm.InlineNoteEditorGroups);
        Assert.AreEqual(personalNoteGroup.Id, vm.InlineNoteEditorGroups[0].Id);

        // 4. CalendarFilterChoices filters visible events and resets cleanly on section exit
        await vm.NavigateAsync(AppSection.Schedule);
        Assert.IsTrue(vm.ShowCalendarFilters);
        Assert.IsGreaterThanOrEqualTo(2, vm.CalendarFilterChoices.Count);
        Assert.HasCount(2, vm.SelectedDayEvents);

        var personalCalChoice = vm.CalendarFilterChoices.Single(c => c.Id == personalCal.Id);
        personalCalChoice.IsSelected = true;
        await vm.LoadScheduleAsync();

        Assert.HasCount(1, vm.SelectedDayEvents);
        Assert.AreEqual("Dentista", vm.SelectedDayEvents[0].Title);

        await vm.NavigateAsync(AppSection.Today);
        Assert.IsEmpty(vm.CalendarFilterChoices);
        Assert.IsFalse(vm.ShowCalendarFilters);
    }

    [TestMethod]
    public async Task ZeroContextRecovery_OwnerFilterChips_AlertsDedup_And_PendingBadges_Work()
    {
        using var harness = await CreateContextAwareVmAsync(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var vm = harness.Vm;

        // 1. Disabling AllowLocalContext with no Google accounts enters Unavailable recovery state
        vm.Settings.AllowLocalContext = false;
        await vm.SaveSettingsAsync(vm.Settings);
        Assert.IsTrue(vm.HasNoAvailableOwnerContext);
        Assert.IsFalse(vm.CanNavigateWorkspace);
        await vm.NavigateAsync(AppSection.People);
        Assert.AreEqual(AppSection.Settings, vm.CurrentSection);

        await vm.EnableLocalContextRecoveryCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.HasNoAvailableOwnerContext);
        Assert.IsTrue(vm.CanNavigateWorkspace);
        Assert.IsTrue(vm.Settings.AllowLocalContext);

        // 2. OwnerFilterChoices chips, RemoveOwnerFilter, ClearOwnerFilters, and Alert dedup/filtering
        var accA = new ConnectedAccount
        {
            ExternalAccountId = "acc-a",
            Email = "alpha@example.test",
            UserLabel = "Alpha",
            EncryptedAccessToken = "tok-acc-a",
            TokenExpiresAtUtc = harness.Time.GetUtcNow().AddHours(1)
        };
        var accB = new ConnectedAccount
        {
            ExternalAccountId = "acc-b",
            Email = "beta@example.test",
            UserLabel = "Beta",
            EncryptedAccessToken = "tok-acc-b",
            TokenExpiresAtUtc = harness.Time.GetUtcNow().AddHours(1)
        };

        var sharedCalA = new CalendarSource { ConnectedAccountId = accA.Id, ExternalCalendarId = "shared-family@group.calendar.google.com", Name = "Família (Alpha)", ColorHex = "#2563EB" };
        var sharedCalB = new CalendarSource { ConnectedAccountId = accB.Id, ExternalCalendarId = "shared-family@group.calendar.google.com", Name = "Família (Beta)", ColorHex = "#16A34A" };

        var localPerson = new Person { OwnerAccountId = null, FullName = "Pessoa Local" };
        var personA = new Person { OwnerAccountId = accA.Id, FullName = "Pessoa Alpha" };
        var personB = new Person { OwnerAccountId = accB.Id, FullName = "Pessoa Beta" };

        var evLocal = new ScheduleEvent { OwnerAccountId = null, Title = "Lembrete Local", StartAtUtc = new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero), EndAtUtc = new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero) };
        var evSharedA = new ScheduleEvent { OwnerAccountId = accA.Id, CalendarSourceId = sharedCalA.Id, Title = "Daily Time", StartAtUtc = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero), EndAtUtc = new DateTimeOffset(2026, 12, 4, 15, 30, 0, TimeSpan.Zero), ExternalEventId = "shared-evt-1", SyncState = SyncState.Synced };
        var evSharedB = new ScheduleEvent { OwnerAccountId = accB.Id, CalendarSourceId = sharedCalB.Id, Title = "Daily Time", StartAtUtc = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero), EndAtUtc = new DateTimeOffset(2026, 12, 4, 15, 30, 0, TimeSpan.Zero), ExternalEventId = "shared-evt-1", SyncState = SyncState.Synced };

        await using (var db = harness.Session.CreateDbContext())
        {
            db.ConnectedAccounts.AddRange(accA, accB);
            db.CalendarSources.AddRange(sharedCalA, sharedCalB);
            db.People.AddRange(localPerson, personA, personB);
            db.ScheduleEvents.AddRange(evLocal, evSharedA, evSharedB);
            await db.SaveChangesAsync();
        }

        await vm.RefreshOwnerContextsAsync();
        await vm.SetOwnerContextAsync(vm.ContextChoices.Single(c => c.Context.Kind == OwnerContextKind.All));
        await vm.NavigateAsync(AppSection.People);

        await vm.LoadAlertsAsync();
        var dailyAlerts = vm.ActiveAlerts.Where(a => a.Title == "Daily Time").ToList();
        Assert.HasCount(1, dailyAlerts);

        // Apply temporary owner filter for Alpha only
        var alphaFilter = vm.OwnerFilterChoices.Single(o => o.AccountId == accA.Id);
        alphaFilter.IsSelected = true;
        await vm.LoadPeopleAsync();
        await vm.LoadAlertsAsync();

        Assert.IsTrue(vm.HasActiveOwnerFilters);
        Assert.HasCount(1, vm.SelectedOwnerFilterChoices);
        Assert.HasCount(1, vm.PeopleList);
        Assert.AreEqual("Pessoa Alpha", vm.PeopleList[0].FullName);
        Assert.IsFalse(vm.ActiveAlerts.Any(a => a.Title == "Lembrete Local"));

        vm.RemoveOwnerFilter(alphaFilter);
        await vm.LoadPeopleAsync();
        Assert.IsFalse(vm.HasActiveOwnerFilters);
        Assert.HasCount(3, vm.PeopleList);

        vm.OwnerFilterChoices.Single(o => o.AccountId == accB.Id).IsSelected = true;
        Assert.IsTrue(vm.HasActiveOwnerFilters);
        vm.ClearOwnerFilters();
        await vm.LoadPeopleAsync();
        Assert.IsFalse(vm.HasActiveOwnerFilters);
        Assert.HasCount(3, vm.PeopleList);

        // 3. Google -> Local pending transfer populates PendingTransferRecordIds and shows pending badge even on Synced/Local state
        var transferStart = await harness.TransferService.StartDeferredAsync(TransferRecordKind.Contact, personA.Id, null, null);
        Assert.IsTrue(transferStart.Succeeded, transferStart.Message);
        await vm.LoadPeopleAsync();
        Assert.Contains(personA.Id, vm.PendingTransferRecordIds);
        Assert.DoesNotContain(localPerson.Id, vm.PendingTransferRecordIds);

        var statusVisConv = new PendingRecordStatusVisibilityConverter();
        var statusLblConv = new PendingRecordStatusLabelConverter();

        // Clean Local contact remains hidden/clean
        Assert.AreEqual(Visibility.Collapsed, statusVisConv.Convert([SyncState.Synced, localPerson.Id, vm.PendingTransferRecordIds], typeof(Visibility), string.Empty, CultureInfo.InvariantCulture));
        Assert.AreEqual("Sincronizado", statusLblConv.Convert([SyncState.Synced, localPerson.Id, vm.PendingTransferRecordIds], typeof(string), string.Empty, CultureInfo.InvariantCulture));

        // Transferred Google -> Local contact shows "Transferência pendente"
        Assert.AreEqual(Visibility.Visible, statusVisConv.Convert([SyncState.Synced, personA.Id, vm.PendingTransferRecordIds], typeof(Visibility), string.Empty, CultureInfo.InvariantCulture));
        Assert.AreEqual("Transferência pendente", statusLblConv.Convert([SyncState.Synced, personA.Id, vm.PendingTransferRecordIds], typeof(string), string.Empty, CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task AccountBackupConfirmModals_PrivateVaultStatus_InlineDirtyGuard_CancelDiffCopy_And_HistoryFilters_Work()
    {
        using var harness = await CreateContextAwareVmAsync(new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero));
        var vm = harness.Vm;

        var account = new ConnectedAccount
        {
            ExternalAccountId = "acc-a",
            Email = "main@example.test",
            UserLabel = "Principal",
            EncryptedAccessToken = harness.Session.ProtectSecret("tok-acc-a", VaultCrypto.AccountAccessTokenPurpose),
            EncryptedRefreshToken = harness.Session.ProtectSecret("ref-acc-a", VaultCrypto.AccountRefreshTokenPurpose),
            TokenExpiresAtUtc = harness.Time.GetUtcNow().AddHours(2),
            GrantedScopes = "https://www.googleapis.com/auth/drive.appdata https://www.googleapis.com/auth/contacts https://www.googleapis.com/auth/calendar https://www.googleapis.com/auth/tasks",
            EnableMeridianDataBackup = true,
            EnableNotesBackup = true,
            EnableFinanceBackup = true,
            EnableSubscriptionsBackup = true
        };
        var taskOne = new TodoTask { OwnerAccountId = null, Title = "Tarefa Um", Notes = "Original", DueDate = new DateOnly(2026, 12, 5) };
        var noteGroup = new NoteGroup { OwnerAccountId = null, Name = "Geral" };
        var noteOne = new NoteItem { OwnerAccountId = null, GroupId = noteGroup.Id, Title = "Nota Um", Body = "Corpo original" };
        var noteToTransfer = new NoteItem { OwnerAccountId = account.Id, Title = "Nota Migrada", Body = "Versão origem" };
        var subBackedUp = new SubscriptionItem { OwnerAccountId = account.Id, ServiceName = "Assinatura Cofre", InformativeAmountCents = 4200, NextRenewalDate = new DateOnly(2027, 2, 1) };

        await using (var db = harness.Session.CreateDbContext())
        {
            db.ConnectedAccounts.Add(account);
            db.TodoTasks.Add(taskOne);
            db.NoteGroups.Add(noteGroup);
            db.Notes.AddRange(noteOne, noteToTransfer);
            db.Subscriptions.Add(subBackedUp);
            db.ChangeHistoryEntries.AddRange(
                new ChangeHistoryEntry { OccurredAtUtc = new DateTimeOffset(2026, 12, 4, 13, 30, 0, TimeSpan.Zero), ExpiresAtUtc = new DateTimeOffset(2027, 1, 3, 14, 0, 0, TimeSpan.Zero), ChangeKind = ChangeHistoryKind.Created, RecordKind = TransferRecordKind.Note, OwnerAccountId = null, RecordId = noteOne.Id, ChangeOrigin = "Teste", SnapshotJson = "{\"Title\":\"Hoje\"}" },
                new ChangeHistoryEntry { OccurredAtUtc = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), ExpiresAtUtc = new DateTimeOffset(2027, 1, 3, 14, 0, 0, TimeSpan.Zero), ChangeKind = ChangeHistoryKind.Updated, RecordKind = TransferRecordKind.Task, OwnerAccountId = null, RecordId = taskOne.Id, ChangeOrigin = "Teste", SnapshotJson = "{\"Title\":\"Semana\"}" },
                new ChangeHistoryEntry { OccurredAtUtc = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero), ExpiresAtUtc = new DateTimeOffset(2027, 1, 3, 14, 0, 0, TimeSpan.Zero), ChangeKind = ChangeHistoryKind.Transfer, RecordKind = TransferRecordKind.Contact, OwnerAccountId = account.Id, RecordId = Guid.NewGuid(), ChangeOrigin = "Teste", SnapshotJson = "{\"FullName\":\"Antigo\"}" });
            await db.SaveChangesAsync();
        }

        await vm.RefreshOwnerContextsAsync();
        await vm.SetOwnerContextAsync(vm.ContextChoices.Single(c => c.Context.Kind == OwnerContextKind.All));

        // 1. Toggle account Meridian private backup & domain open Meridian confirmation modals instead of mutating silently
        await vm.ToggleAccountMeridianBackupCommand.ExecuteAsync(account);
        Assert.IsTrue(vm.IsModalOpen);
        Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
        Assert.IsTrue(account.EnableMeridianDataBackup);
        await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
        await using (var dbCheck = harness.Session.CreateDbContext())
        {
            var stored = await dbCheck.ConnectedAccounts.SingleAsync(a => a.Id == account.Id);
            Assert.IsFalse(stored.EnableMeridianDataBackup);
        }

        // Re-enable Meridian backup then test private-domain modal toggle on Notes
        await vm.ToggleAccountMeridianBackupCommand.ExecuteAsync(vm.ConnectedAccounts.Single(a => a.Id == account.Id));
        await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
        await vm.ToggleAccountNotesBackupCommand.ExecuteAsync(vm.ConnectedAccounts.Single(a => a.Id == account.Id));
        Assert.IsTrue(vm.IsModalOpen);
        Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
        await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
        await using (var dbCheck2 = harness.Session.CreateDbContext())
        {
            var stored = await dbCheck2.ConnectedAccounts.SingleAsync(a => a.Id == account.Id);
            Assert.IsFalse(stored.EnableNotesBackup);
        }

        // 2. Private vault status card properties & SyncPrivateVaultNowCommand
        vm.SelectedPrivateVaultAccount = vm.ConnectedAccounts.Single(a => a.Id == account.Id);
        await vm.LoadPrivateVaultConflictsCommand.ExecuteAsync(null);
        Assert.IsFalse(string.IsNullOrWhiteSpace(vm.PrivateVaultStatusLabelText));
        Assert.AreNotEqual("Não verificada nesta sessão", vm.PrivateVaultLastVerifiedText);
        await vm.SyncPrivateVaultNowCommand.ExecuteAsync(null);
        Assert.IsTrue(vm.PrivateVaultStatus is { RemoteArchiveExists: true });
        Assert.Contains("(rev ", vm.PrivateVaultRevisionIdentityText, StringComparison.OrdinalIgnoreCase);

        // 3. Inline Task & Note dirty tracking + discard confirmation modal
        await vm.NavigateAsync(AppSection.Schedule);
        vm.SelectedTask = vm.TasksList.Single(t => t.Id == taskOne.Id);
        Assert.IsFalse(vm.CanSaveSelectedTask);
        vm.SelectedTaskTitleDraft = "Tarefa Editada Não Salva";
        Assert.IsTrue(vm.CanSaveSelectedTask);

        // Navigating with unsaved inline edits triggers discard guard ConfirmAction modal
        vm.NavigateCommand.Execute(AppSection.Notes);
        Assert.IsTrue(vm.IsModalOpen);
        Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
        vm.RequestModalClose(); // Cancel discard -> stays in Schedule with draft preserved
        Assert.AreEqual(AppSection.Schedule, vm.CurrentSection);
        Assert.AreEqual("Tarefa Editada Não Salva", vm.SelectedTaskTitleDraft);

        await vm.SaveSelectedTaskCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.CanSaveSelectedTask);

        await vm.NavigateAsync(AppSection.Notes);
        vm.SelectedNote = vm.NotesList.Single(n => n.Id == noteOne.Id);
        Assert.IsFalse(vm.CanSaveSelectedNote);
        vm.SelectedNoteBodyDraft = "Corpo alterado inline";
        Assert.IsTrue(vm.CanSaveSelectedNote);
        await vm.SaveSelectedNoteCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.CanSaveSelectedNote);

        // 4. RequestCancelTransferOperation exposes diff copy text when destination was edited
        var deferredNote = await harness.TransferService.StartDeferredAsync(TransferRecordKind.Note, noteToTransfer.Id, null, noteGroup.Id);
        Assert.IsTrue(deferredNote.Succeeded, deferredNote.Message);
        await using (var editDb = harness.Session.CreateDbContext())
        {
            (await editDb.Notes.SingleAsync(n => n.Id == noteToTransfer.Id)).Body = "Versão editada no destino Local";
            await editDb.SaveChangesAsync();
        }

        await vm.NavigateAsync(AppSection.SyncAudit);
        await vm.ShowTransferOperationsTabCommand.ExecuteAsync(null);
        var displayOp = vm.TransferOperationItems.Single(o => o.Operation.Id == deferredNote.OperationId!.Value);
        await vm.RequestCancelTransferOperationCommand.ExecuteAsync(displayOp);
        Assert.IsTrue(vm.IsModalOpen);
        Assert.IsTrue(vm.CanCopyConfirmActionText);
        Assert.Contains("=== Original ===", vm.ConfirmActionCopyText, StringComparison.Ordinal);
        Assert.Contains("=== Atual (destino local) ===", vm.ConfirmActionCopyText, StringComparison.Ordinal);
        vm.RequestModalClose();

        // 5. ChangeHistory period + action filters
        await vm.ShowChangeHistoryTabCommand.ExecuteAsync(null);
        Assert.HasCount(3, vm.FilteredChangeHistoryItems);

        vm.ChangeHistoryPeriodFilter = "Hoje";
        Assert.HasCount(1, vm.FilteredChangeHistoryItems);
        Assert.AreEqual(ChangeHistoryKind.Created, vm.FilteredChangeHistoryItems[0].Entry.ChangeKind);

        vm.ChangeHistoryPeriodFilter = "Últimos 7 dias";
        Assert.HasCount(2, vm.FilteredChangeHistoryItems);

        vm.ChangeHistoryPeriodFilter = "Todos";
        vm.ChangeHistoryActionFilter = "Transferido";
        Assert.HasCount(1, vm.FilteredChangeHistoryItems);
        Assert.AreEqual(ChangeHistoryKind.Transfer, vm.FilteredChangeHistoryItems[0].Entry.ChangeKind);

        await vm.NavigateAsync(AppSection.Schedule);
        vm.SelectedTask = vm.TasksList.Single(t => t.Id == taskOne.Id);
        vm.SelectedTaskTitleDraft = "Edição que deve ser descartada conscientemente";
        await vm.CloseAndSwitchVaultAsync();
        Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
        Assert.IsTrue(harness.Session.IsVaultOpened);
        vm.RequestModalClose();
        Assert.AreEqual(AppSection.Schedule, vm.CurrentSection);
        Assert.AreEqual("Edição que deve ser descartada conscientemente", vm.SelectedTaskTitleDraft);
        Assert.IsTrue(harness.Session.IsVaultOpened, "Canceling the discard prompt must leave the current vault open.");

        await vm.CloseAndSwitchVaultAsync();
        Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
        Assert.IsNotEmpty(vm.TasksList);
        await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
        Assert.IsFalse(harness.Session.IsVaultOpened);
        Assert.IsTrue(vm.IsLocked);
        Assert.IsNull(vm.SelectedTask);
        Assert.IsEmpty(vm.TasksList);
        Assert.IsEmpty(vm.FilteredTasksList);
        Assert.IsEmpty(vm.EventsList);
        Assert.IsEmpty(vm.SubscriptionsList);
        Assert.IsEmpty(vm.NoteGroups);
        Assert.IsEmpty(vm.AlertHistory);
    }

    [TestMethod]
    public async Task OpenPrivateVaultPreviewAndCancel_LeavesLocalRecordsSyncStateAndDriveUntouched()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        var drive = new GoogleAccountLifecycleTests.MemoryAppDataDrive();
        var seedRoot = Path.Combine(Path.GetTempPath(), $"md_pv_seed_{Guid.NewGuid():N}");
        var uiRoot = Path.Combine(Path.GetTempPath(), $"md_pv_ui_{Guid.NewGuid():N}");
        try
        {
            // Seed remote Drive with one note from another vault using the same Google account
            using (var seedSession = new VaultSessionService(time, VaultPaths.CreateDefault(seedRoot)))
            {
                Assert.IsTrue((await seedSession.CreateVaultAsync("SenhaSeed1", "seed", Argon2Parameters.FastForTests)).IsSuccess);
                Guid seedAccId;
                using (var db = seedSession.CreateDbContext())
                {
                    var acc = new ConnectedAccount
                    {
                        ExternalAccountId = "ui-preview-sub",
                        Email = "preview@example.test",
                        DisplayName = "Preview User",
                        EncryptedAccessToken = seedSession.ProtectSecret("tok-seed", VaultCrypto.AccountAccessTokenPurpose),
                        EncryptedRefreshToken = seedSession.ProtectSecret("ref-seed", VaultCrypto.AccountRefreshTokenPurpose),
                        TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                        GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                        EnableMeridianDataBackup = true,
                        EnableNotesBackup = true
                    };
                    db.ConnectedAccounts.Add(acc);
                    db.Notes.Add(new NoteItem { OwnerAccountId = acc.Id, Title = "Nota Remota Preview", Body = "Conteúdo na nuvem" });
                    await db.SaveChangesAsync();
                    seedAccId = acc.Id;
                }
                var seedSync = new GooglePrivateVaultSyncService(drive, seedSession, time);
                using (var db = seedSession.CreateDbContext())
                {
                    var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == seedAccId);
                    var pushed = await seedSync.SyncAsync(db, acc, "tok-seed", allowUpload: true);
                    Assert.IsFalse(pushed.HasConflicts);
                }
                seedSession.CloseVault();
            }

            var driveFilesBefore = drive.ListNames().ToArray();
            var uploadsBefore = drive.CommitUploadCount;

            using var session = new VaultSessionService(time, VaultPaths.CreateDefault(uiRoot));
            Assert.IsTrue((await session.CreateVaultAsync("SenhaUi1", "ui", Argon2Parameters.FastForTests)).IsSuccess);

            Guid uiAccId;
            using (var db = session.CreateDbContext())
            {
                var acc = new ConnectedAccount
                {
                    ExternalAccountId = "ui-preview-sub",
                    Email = "preview@example.test",
                    DisplayName = "Preview User",
                    EncryptedAccessToken = session.ProtectSecret("tok-ui", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = session.ProtectSecret("ref-ui", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                db.Notes.Add(new NoteItem { OwnerAccountId = acc.Id, Title = "Nota Local Intacta", Body = "Sem aplicar remoto" });
                await db.SaveChangesAsync();
                uiAccId = acc.Id;
            }

            var privateSync = new GooglePrivateVaultSyncService(drive, session, time);
            var contexts = new ContextService(session);
            var today = new TodayQueryService(session, time);
            var alerts = new AlertEngineService(session, time);
            var import = new ContactImportService(session, time);
            var finance = new FinanceService(session, time);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time, privateSync);
            var router = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(session, today, alerts, import, finance, subs, notes, router, time, contexts);

            await vm.LoadSettingsAsync();
            vm.SelectedPrivateVaultAccount = vm.ConnectedAccounts.Single(a => a.Id == uiAccId);

            await vm.OpenPrivateVaultPreviewCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsPrivateVaultPreviewOpen);
            Assert.IsNotNull(vm.PrivateVaultPreview);
            Assert.IsTrue(vm.PrivateVaultPreview.HasRemoteCopy);
            Assert.AreEqual(1, vm.PrivateVaultPreview.LocalRecordCount);
            Assert.AreEqual(1, vm.PrivateVaultPreview.RemoteRecordCount);
            Assert.AreEqual(1, vm.PrivateVaultPreview.RemotePendingApplyCount);
            Assert.AreEqual(1, vm.PrivateVaultPreview.LocalPendingUploadCount);

            vm.CancelPrivateVaultPreviewCommand.Execute(null);
            Assert.IsFalse(vm.IsPrivateVaultPreviewOpen);
            Assert.IsNull(vm.PrivateVaultPreview);

            // Verify local records, PrivateVaultSyncStates, and Drive remained 100% untouched
            using (var db = session.CreateDbContext())
            {
                var localTitles = await db.Notes.Select(n => n.Title).ToListAsync();
                CollectionAssert.AreEquivalent(new[] { "Nota Local Intacta" }, localTitles);
                Assert.IsFalse(await db.PrivateVaultSyncStates.AnyAsync(s => s.ConnectedAccountId == uiAccId));
            }
            CollectionAssert.AreEqual(driveFilesBefore, drive.ListNames().ToArray());
            Assert.AreEqual(uploadsBefore, drive.CommitUploadCount);
        }
        finally
        {
            if (Directory.Exists(seedRoot)) Directory.Delete(seedRoot, recursive: true);
            if (Directory.Exists(uiRoot)) Directory.Delete(uiRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task ManualCloudBackups_CreatePreviewRestoreAndDeleteThroughViewModel_WorksAndClearsOnLock()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.Zero));
        var drive = new GoogleAccountLifecycleTests.MemoryAppDataDrive();
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_manual_bkp_{Guid.NewGuid():N}");
        try
        {
            using var session = new VaultSessionService(time, VaultPaths.CreateDefault(root));
            Assert.IsTrue((await session.CreateVaultAsync("SenhaVmBkp1", "vm-bkp", Argon2Parameters.FastForTests)).IsSuccess);

            Guid accId;
            Guid noteId;
            using (var db = session.CreateDbContext())
            {
                var acc = new ConnectedAccount
                {
                    ExternalAccountId = "vm-manual-sub",
                    Email = "vm-manual@example.test",
                    DisplayName = "VM Manual",
                    EncryptedAccessToken = session.ProtectSecret("tok-vm", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = session.ProtectSecret("ref-vm", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                var note = new NoteItem { OwnerAccountId = acc.Id, Title = "Nota para Backup Manual", Body = "Conteúdo salvo" };
                db.Notes.Add(note);
                await db.SaveChangesAsync();
                accId = acc.Id;
                noteId = note.Id;
            }

            var privateSync = new GooglePrivateVaultSyncService(drive, session, time);
            var contexts = new ContextService(session);
            var today = new TodayQueryService(session, time);
            var alerts = new AlertEngineService(session, time);
            var import = new ContactImportService(session, time);
            var finance = new FinanceService(session, time);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time, privateSync);
            var router = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(session, today, alerts, import, finance, subs, notes, router, time, contexts);

            await vm.LoadSettingsAsync();
            vm.SelectedPrivateVaultAccount = vm.ConnectedAccounts.Single(a => a.Id == accId);

            // 1. Create manual backup through ViewModel command
            await vm.CreateManualCloudBackupCommand.ExecuteAsync(null);
            Assert.HasCount(1, vm.ManualCloudBackups);
            var backupItem = vm.ManualCloudBackups[0];
            Assert.AreEqual(1, backupItem.Info.RecordCount);
            Assert.AreEqual(0, drive.CommitUploadCount, "Manual cloud backup must not alter active stream commits.");

            // 2. Delete local note and preview restore without mutating local DB
            using (var db = session.CreateDbContext())
            {
                db.Notes.Remove(await db.Notes.SingleAsync(n => n.Id == noteId));
                await db.SaveChangesAsync();
            }

            await vm.PreviewManualCloudBackupRestoreCommand.ExecuteAsync(backupItem);
            Assert.IsTrue(vm.IsManualCloudBackupPreviewOpen);
            Assert.IsNotNull(vm.ManualCloudBackupPreview);
            Assert.AreEqual(1, vm.ManualCloudBackupPreview.NewRecordsInBackup);
            using (var db = session.CreateDbContext())
                Assert.IsEmpty(await db.Notes.ToListAsync(), "Restore preview must remain strictly read-only.");

            // 3. Confirm local restore (no Drive upload)
            await vm.ConfirmRestoreManualCloudBackupCommand.ExecuteAsync(null);
            Assert.IsFalse(vm.IsManualCloudBackupPreviewOpen);
            Assert.IsNull(vm.ManualCloudBackupPreview);
            Assert.AreEqual(0, drive.CommitUploadCount);
            using (var db = session.CreateDbContext())
                Assert.AreEqual("Nota para Backup Manual", (await db.Notes.SingleAsync(n => n.Id == noteId)).Title);

            // 4. Delete manual backup through confirmation modal
            vm.RequestDeleteManualCloudBackupCommand.Execute(backupItem);
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            Assert.HasCount(1, vm.ManualCloudBackups, "Backup must remain until confirmation modal is accepted.");
            await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
            Assert.IsEmpty(vm.ManualCloudBackups);

            // 5. Lock clears state cleanly
            vm.Lock();
            Assert.IsFalse(vm.IsPrivateVaultPreviewOpen);
            Assert.IsFalse(vm.IsManualCloudBackupPreviewOpen);
            Assert.IsEmpty(vm.ManualCloudBackups);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DrivePromoteAndFullDeletion_ThroughViewModel_EnforcesConfirmationAndClearsOnLock()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 16, 0, 0, TimeSpan.Zero));
        var drive = new GoogleAccountLifecycleTests.MemoryAppDataDrive();
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_drive_ops_{Guid.NewGuid():N}");
        try
        {
            using var session = new VaultSessionService(time, VaultPaths.CreateDefault(root));
            Assert.IsTrue((await session.CreateVaultAsync("SenhaVmDrive1", "vm-drive", Argon2Parameters.FastForTests)).IsSuccess);

            Guid accId;
            using (var db = session.CreateDbContext())
            {
                var acc = new ConnectedAccount
                {
                    ExternalAccountId = "vm-drive-sub",
                    Email = "driveops@example.test",
                    DisplayName = "Drive Ops",
                    EncryptedAccessToken = session.ProtectSecret("tok-ops", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = session.ProtectSecret("ref-ops", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2),
                    GrantedScopes = "https://www.googleapis.com/auth/drive.appdata",
                    EnableMeridianDataBackup = true,
                    EnableNotesBackup = true
                };
                db.ConnectedAccounts.Add(acc);
                db.Notes.Add(new NoteItem { OwnerAccountId = acc.Id, Title = "Nota V1", Body = "Base" });
                await db.SaveChangesAsync();
                accId = acc.Id;
            }

            var privateSync = new GooglePrivateVaultSyncService(drive, session, time);
            var contexts = new ContextService(session);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time, privateSync);
            var router = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(
                session,
                new TodayQueryService(session, time),
                new AlertEngineService(session, time),
                new ContactImportService(session, time),
                new FinanceService(session, time),
                new SubscriptionService(session, time, contexts),
                new NotesService(session, time, contexts),
                router,
                time,
                contexts);

            await vm.LoadSettingsAsync();
            vm.SelectedPrivateVaultAccount = vm.ConnectedAccounts.Single(a => a.Id == accId);

            // Publish active head and create manual backup
            await vm.SyncPrivateVaultNowCommand.ExecuteAsync(null);
            await vm.CreateManualCloudBackupCommand.ExecuteAsync(null);
            Assert.HasCount(1, vm.ManualCloudBackups);

            // Promote manual backup via ViewModel confirmation modal
            vm.RequestPromoteManualCloudBackupCommand.Execute(vm.ManualCloudBackups[0]);
            Assert.AreEqual(ActiveModalKind.ConfirmAction, vm.ActiveModal);
            await vm.RequestModalPrimaryActionCommand.ExecuteAsync(null);
            Assert.HasCount(2, vm.ManualCloudBackups, "Previous active head must be preserved as a second manual backup.");

            // Open full Drive deletion preview
            await vm.OpenFullDriveDeletionCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsFullDriveDeletionOpen);
            Assert.IsNotNull(vm.FullDriveDeletionPreview);
            Assert.IsGreaterThan(0, vm.FullDriveDeletionPreview.TotalFiles);

            // Wrong phrase must NOT close panel or delete Drive files
            vm.FullDriveDeletionTypedPhrase = "FRASE ERRADA";
            await vm.ConfirmFullDriveDeletionCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.IsFullDriveDeletionOpen);
            Assert.IsNotEmpty(drive.ListNames());

            // Exact phrase deletes all Meridian Drive files and clears UI state
            vm.FullDriveDeletionTypedPhrase = vm.FullDriveDeletionPreview.RequiredConfirmationPhrase;
            await vm.ConfirmFullDriveDeletionCommand.ExecuteAsync(null);
            Assert.IsFalse(vm.IsFullDriveDeletionOpen);
            Assert.IsEmpty(drive.ListNames());
            Assert.IsEmpty(vm.ManualCloudBackups);

            vm.Lock();
            Assert.IsFalse(vm.IsFullDriveDeletionOpen);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task BatchExportImportWithColumnMapping_ThroughViewModel_WorksAndClearsOnLock()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 17, 0, 0, TimeSpan.Zero));
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_batch_{Guid.NewGuid():N}");
        var exportDir = Path.Combine(root, "exports");
        try
        {
            using var session = new VaultSessionService(time, VaultPaths.CreateDefault(root));
            Assert.IsTrue((await session.CreateVaultAsync("SenhaVmBatch1", "vm-batch", Argon2Parameters.FastForTests)).IsSuccess);

            using (var db = session.CreateDbContext())
            {
                db.Notes.Add(new NoteItem { Title = "Nota Exportada", Body = "Conteúdo 000123", ExcludeFromGoogleSync = true });
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);
            var router = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(
                session,
                new TodayQueryService(session, time),
                new AlertEngineService(session, time),
                new ContactImportService(session, time),
                new FinanceService(session, time),
                new SubscriptionService(session, time, contexts),
                new NotesService(session, time, contexts),
                router,
                time,
                contexts);

            await vm.LoadSettingsAsync();
            vm.SelectedBatchDomain = MeridianDesk.Core.Contexts.AppDomainCategory.Notes;
            vm.SelectedBatchFormat = MeridianDesk.Infrastructure.DataTransfer.DataExportFormat.Xlsx;

            // Export by owner through ViewModel
            await vm.ExportBatchByOwnerAsync(exportDir);
            var exportedFiles = Directory.GetFiles(exportDir, "*.xlsx");
            Assert.HasCount(1, exportedFiles);

            // Generate official template
            await vm.GenerateBatchTemplateAsync(exportDir, includeSample: true);
            Assert.IsTrue(File.Exists(Path.Combine(exportDir, "notes_sample.xlsx")));

            // Preview import with custom CSV headers & manual column mapping
            var customCsv = Path.Combine(exportDir, "custom.csv");
            await File.WriteAllTextAsync(customCsv, "MeuTitulo,MeuTexto\r\nImportada VM,Corpo mapeado\r\n");
            vm.SelectedBatchFormat = MeridianDesk.Infrastructure.DataTransfer.DataExportFormat.Csv;
            await vm.PreviewBatchImportAsync([customCsv]);
            Assert.IsTrue(vm.IsBatchImportPreviewOpen);
            Assert.IsFalse(vm.CanApplyBatchImport, "Unmapped custom Title column must fail validation before mapping.");

            vm.BatchColumnMappingRows.Single(r => r.SourceColumn == "MeuTitulo").SelectedTarget = "Title";
            vm.BatchColumnMappingRows.Single(r => r.SourceColumn == "MeuTexto").SelectedTarget = "Body";
            await vm.RevalidateBatchImportPreviewCommand.ExecuteAsync(null);
            Assert.IsTrue(vm.CanApplyBatchImport);

            await vm.ApplyBatchImportCommand.ExecuteAsync(null);
            Assert.IsFalse(vm.IsBatchImportPreviewOpen);
            using (var db = session.CreateDbContext())
                Assert.AreEqual(1, await db.Notes.CountAsync(n => n.Title == "Importada VM"));

            vm.Lock();
            Assert.IsFalse(vm.IsBatchImportPreviewOpen);
            Assert.AreEqual(string.Empty, vm.BatchTransferStatusText);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
