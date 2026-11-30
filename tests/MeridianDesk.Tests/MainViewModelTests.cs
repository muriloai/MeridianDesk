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
            await vm.AddPaymentAccountAsync("Itaú", PaymentAccountKind.CreditCard, 10, ClosingRuleKind.DaysBeforeDueDate, 7, ClosingDayPurchaseRule.NextCycle);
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
                        if (section == AppSection.Schedule && vm.TasksList.Count > 0)
                        {
                            vm.SelectedTask = vm.TasksList[0];
                        }
                        window.Measure(new System.Windows.Size(1320, 850));
                        window.Arrange(new System.Windows.Rect(0, 0, 1320, 850));
                        window.UpdateLayout();

                        if (!string.IsNullOrWhiteSpace(screenshotDir) && window.Content is System.Windows.FrameworkElement rootEl)
                        {
                            Directory.CreateDirectory(screenshotDir);
                            rootEl.Width = 1320;
                            rootEl.Height = 850;
                            rootEl.Measure(new System.Windows.Size(1320, 850));
                            rootEl.Arrange(new System.Windows.Rect(0, 0, 1320, 850));
                            rootEl.UpdateLayout();
                            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(1320, 850, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                            rtb.Render(rootEl);
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                            using var fs = File.Create(Path.Combine(screenshotDir, $"section_{section}.png"));
                            enc.Save(fs);
                        }
                    }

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
}
