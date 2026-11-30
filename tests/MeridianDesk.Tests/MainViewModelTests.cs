using MeridianDesk.App.ViewModels;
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
    [TestMethod]
    public async Task MainViewModel_CreateUnlockAddPersonNavigateAndLockWorks()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vm_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);

        try
        {
            var alertEngine = new AlertEngineService(session, time);
            var today = new TodayQueryService(session, time);
            var import = new ContactImportService(session, time);
            var finance = new FinanceService(session, time);
            var subs = new SubscriptionService(session, finance, time);
            var notes = new NotesService(session, time);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);

            var vm = new MainViewModel(session, today, alertEngine, import, finance, subs, notes, google, time);
            Assert.IsTrue(vm.IsLocked);
            Assert.IsFalse(vm.VaultExists);

            var createRes = await vm.CreateVaultAsync("SenhaVm123", "SenhaVm123", Argon2Parameters.FastForTests);
            Assert.IsTrue(createRes.IsSuccess, createRes.ErrorMessage);
            Assert.IsFalse(vm.IsLocked);
            Assert.IsTrue(vm.VaultExists);

            await vm.NavigateAsync(AppSection.People);
            await vm.AddQuickPersonAsync("Lucas Pereira", "+5511977776666", 30, 11);
            Assert.HasCount(1, vm.PeopleList);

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
}
