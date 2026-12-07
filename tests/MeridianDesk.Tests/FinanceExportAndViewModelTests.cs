using MeridianDesk.App;
using MeridianDesk.App.ViewModels;
using MeridianDesk.App.Features.Finance;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Vault;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class FinanceExportAndViewModelTests
{
    private static async Task<(string Root, VaultSessionService Session, FinanceService Finance, FakeTimeProvider Time)> CreateFinanceSetupAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_fin_exp_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var created = await session.CreateVaultAsync("SenhaFinExp123", Argon2Parameters.FastForTests);
        Assert.IsTrue(created.IsSuccess, created.ErrorMessage);

        var contexts = new ContextService(session);
        await contexts.InitializeAsync();
        var finance = new FinanceService(session, time, contexts);

        var account = await finance.CreatePaymentAccountAsync(
            "Cartão Principal",
            PaymentAccountKind.CreditCard,
            10,
            ClosingRuleKind.DaysBeforeDueDate,
            7,
            ClosingDayPurchaseRule.NextCycle);

        await finance.RecordInitialBalanceAsync(500_000, new DateOnly(2026, 12, 1));
        await finance.CreatePurchaseAsync(
            "Supermercado",
            45_000,
            new DateOnly(2026, 12, 1),
            "Mercado",
            account.Id,
            PurchaseModality.CashOrSingle,
            explicitSingleDueDate: new DateOnly(2026, 12, 15));

        return (root, session, finance, time);
    }

    private static async Task CleanupAsync(string root, VaultSessionService session)
    {
        session.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            for (var i = 0; i < 10; i++)
            {
                try { Directory.Delete(root, recursive: true); break; }
                catch (IOException) when (i < 9) { await Task.Delay(50); }
            }
        }
    }

    [TestMethod]
    public async Task FinanceViewModel_ExportPeriod_WritesMatchingCsvAndJsonWithoutMainWindow()
    {
        var (root, session, finance, time) = await CreateFinanceSetupAsync();
        try
        {
            string? status = null;
            var vm = new FinanceViewModel(finance, time, setStatus: msg => status = msg);
            await vm.LoadAsync();
            Assert.IsGreaterThanOrEqualTo(1, vm.Groups.Count);
            Assert.IsGreaterThanOrEqualTo(1, vm.PaymentAccounts.Count);

            var exportDir = Path.Combine(root, "exports");
            var csvPath = Path.Combine(exportDir, vm.DefaultExportFileName);
            var jsonPath = Path.ChangeExtension(csvPath, ".json");

            var (expectedCsv, expectedJson) = await finance.ExportPeriodAsync(vm.SelectedYear, vm.SelectedMonth);
            var res = await vm.ExportPeriodAsync(csvPath);

            Assert.IsTrue(res.IsSuccess, res.ErrorMessage);
            Assert.AreEqual(Strings.MainWin_CsvJsonExported, status);
            Assert.IsTrue(File.Exists(csvPath));
            Assert.IsTrue(File.Exists(jsonPath));
            Assert.AreEqual(expectedCsv, await File.ReadAllTextAsync(csvPath));
            Assert.AreEqual(expectedJson, await File.ReadAllTextAsync(jsonPath));
            Assert.IsEmpty(Directory.GetFiles(exportDir, "*.tmp-*"));
            Assert.IsEmpty(Directory.GetFiles(exportDir, "*.bak-*"));
        }
        finally
        {
            await CleanupAsync(root, session);
        }
    }

    [TestMethod]
    public async Task FinanceViewModel_ExportPeriod_WhenSecondFileFails_RollsBackCsvAndReportsFailure()
    {
        var (root, session, finance, time) = await CreateFinanceSetupAsync();
        try
        {
            string? status = null;
            var vm = new FinanceViewModel(finance, time, setStatus: msg => status = msg);

            var exportDir = Path.Combine(root, "exports");
            Directory.CreateDirectory(exportDir);
            var csvPath = Path.Combine(exportDir, vm.DefaultExportFileName);
            var jsonPath = Path.ChangeExtension(csvPath, ".json");

            // Make the JSON target path an existing directory so publishing the 2nd file fails after CSV is staged/moved.
            Directory.CreateDirectory(jsonPath);

            var res = await vm.ExportPeriodAsync(csvPath);

            Assert.IsFalse(res.IsSuccess);
            Assert.AreNotEqual(Strings.MainWin_CsvJsonExported, status);
            Assert.IsFalse(File.Exists(csvPath), "Partial CSV must be rolled back when JSON publish fails.");
            Assert.IsEmpty(Directory.GetFiles(exportDir, "*.tmp-*"));
            Assert.IsEmpty(Directory.GetFiles(exportDir, "*.bak-*"));
        }
        finally
        {
            await CleanupAsync(root, session);
        }
    }

    [TestMethod]
    public async Task FinanceService_ExportPeriodToFiles_WhenTargetExists_RespectsPolicyAndRestoresPreviousCsvOnFailure()
    {
        var (root, session, finance, time) = await CreateFinanceSetupAsync();
        try
        {
            var exportDir = Path.Combine(root, "exports");
            Directory.CreateDirectory(exportDir);
            var csvPath = Path.Combine(exportDir, "report.csv");
            var jsonPath = Path.ChangeExtension(csvPath, ".json");

            await File.WriteAllTextAsync(csvPath, "EXISTING-CSV");

            // Non-overwrite policy must reject when CSV already exists without modifying it.
            var rejected = await finance.ExportPeriodToFilesAsync(2026, 12, csvPath, overwriteExisting: false);
            Assert.IsFalse(rejected.IsSuccess);
            Assert.AreEqual("EXISTING-CSV", await File.ReadAllTextAsync(csvPath));

            // Overwrite policy with failure on JSON must restore previous CSV content intact.
            Directory.CreateDirectory(jsonPath);
            var failed = await finance.ExportPeriodToFilesAsync(2026, 12, csvPath, overwriteExisting: true);
            Assert.IsFalse(failed.IsSuccess);
            Assert.AreEqual("EXISTING-CSV", await File.ReadAllTextAsync(csvPath));
            Assert.IsEmpty(Directory.GetFiles(exportDir, "*.tmp-*"));
            Assert.IsEmpty(Directory.GetFiles(exportDir, "*.bak-*"));
        }
        finally
        {
            await CleanupAsync(root, session);
        }
    }

    [TestMethod]
    public void MainWindow_DoesNotDependOnFinanceService_And_FinanceViewBindsStandaloneOnSta()
    {
        var ctors = typeof(MainWindow).GetConstructors();
        Assert.HasCount(1, ctors);
        Assert.IsFalse(ctors[0].GetParameters().Any(p => p.ParameterType == typeof(FinanceService)),
            "MainWindow must not depend on FinanceService directly.");

        Exception? staError = null;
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

                var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
                var paths = VaultPaths.CreateDefault(
                    Path.Combine(Path.GetTempPath(), $"md_sta_{Guid.NewGuid():N}"),
                    Path.Combine(Path.GetTempPath(), $"md_stab_{Guid.NewGuid():N}"));
                using var session = new VaultSessionService(time, paths);
                var finance = new FinanceService(session, time);
                var vm = new FinanceViewModel(finance, time);

                var view = new FinanceView { DataContext = vm };
                view.Measure(new System.Windows.Size(1024, 768));
                view.Arrange(new System.Windows.Rect(0, 0, 1024, 768));
                view.UpdateLayout();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.IsNull(staError, staError?.ToString());
    }
}
