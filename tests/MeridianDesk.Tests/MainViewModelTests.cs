using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class MainViewModelTests
{
    private static (MainViewModel Vm, VaultSessionService Session, string Root) CreateVm(DateTimeOffset nowUtc)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(nowUtc);
        var session = new VaultSessionService(time, paths);

        var alertEngine = new AlertEngineService(session, time);
        var today = new TodayQueryService(session, time);
        var import = new ContactImportService(session, time);
        var finance = new FinanceService(session, time);
        var subs = new SubscriptionService(session, finance, time);
        var notes = new NotesService(session, time);
        var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);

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
            Assert.Contains("Proximos ciclos:", vm.CyclePreviewText);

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
    public void MainWindow_And_FloatingBannerWindow_CanBeInstantiatedWithoutXamlErrors()
    {
        var (vm, session, root) = CreateVm(DateTimeOffset.UtcNow);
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
                var window = new MeridianDesk.App.MainWindow(vm, () => false);
                Assert.IsNotNull(window);
                var alert = new MeridianDesk.Core.Alerts.AlertItem { Title = "Titulo", Subtitle = "Mensagem" };
                var banner = new MeridianDesk.App.FloatingBannerWindow(alert, false, _ => { });
                Assert.IsNotNull(banner);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        session.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);

        if (threadEx != null)
        {
            Assert.Fail($"Window initialization threw exception: {threadEx}");
        }
    }
}
