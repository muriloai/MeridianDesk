using System.Net.Http;
using System.Windows;
using MeridianDesk.App.Services;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MeridianDesk.App;

public partial class App : System.Windows.Application
{
    private IHost? _host;
    private TrayAndNotificationService? _tray;
    private IdleLockMonitor? _idleMonitor;
    private MainWindow? _mainWindow;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SqlCipherInitializer.EnsureInitialized();

        _tray = new TrayAndNotificationService();

        var builder = Host.CreateApplicationBuilder(e.Args);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(_ => VaultPaths.CreateDefault());
        builder.Services.AddSingleton<IVaultSession, VaultSessionService>();
        builder.Services.AddSingleton<INotificationChannel>(_tray);
        builder.Services.AddSingleton<IStartupRegistrationService, WindowsStartupService>();
        builder.Services.AddSingleton(new HttpClient());
        builder.Services.AddSingleton(new GoogleOAuthClientOptions(
            Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID") ?? "",
            Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_SECRET")));
        builder.Services.AddSingleton<IGoogleAuthPort, GoogleOAuthDesktopAdapter>();
        builder.Services.AddSingleton<IGoogleSyncPort, GoogleRestSyncAdapter>();

        builder.Services.AddSingleton<AlertEngineService>();
        builder.Services.AddSingleton<TodayQueryService>();
        builder.Services.AddSingleton<ContactImportService>();
        builder.Services.AddSingleton<FinanceService>();
        builder.Services.AddSingleton<SubscriptionService>();
        builder.Services.AddSingleton<NotesService>();
        builder.Services.AddSingleton<GoogleSyncOrchestrator>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<VaultBackgroundWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<VaultBackgroundWorker>());

        _host = builder.Build();
        await _host.StartAsync();

        var startup = _host.Services.GetRequiredService<IStartupRegistrationService>();
        if (startup is WindowsStartupService ws && Environment.ProcessPath is string exePath)
        {
            ws.RevalidatePathIfRegistered(exePath);
        }

        var vm = _host.Services.GetRequiredService<MainViewModel>();
        var worker = _host.Services.GetRequiredService<VaultBackgroundWorker>();
        var finService = _host.Services.GetRequiredService<FinanceService>();

        _mainWindow = new MainWindow(vm, () => _isExiting, finService, () => _tray?.NotifyMinimizedToTray());
        _idleMonitor = new IdleLockMonitor(
            () => Dispatcher.Invoke(() => vm.Lock()),
            () => worker.TriggerImmediateRun());

        _tray.OpenRequested += (_, _) => Dispatcher.Invoke(ShowMainWindow);
        _tray.LockRequested += (_, _) => Dispatcher.Invoke(() => vm.Lock());
        _tray.ExitRequested += async (_, _) => await ShutdownApplicationAsync();
        _tray.NotificationClicked += (_, alert) => Dispatcher.Invoke(async () =>
        {
            ShowMainWindow();
            if (!vm.IsLocked)
            {
                await vm.OpenAlertOriginAsync(alert);
            }
        });

        var startMinimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
    }

    private async Task ShutdownApplicationAsync()
    {
        _isExiting = true;
        _idleMonitor?.Dispose();

        if (_host is not null)
        {
            var session = _host.Services.GetRequiredService<IVaultSession>();
            await _host.StopAsync(TimeSpan.FromSeconds(5));
            session.CloseVault();
            _host.Dispose();
        }

        _tray?.Dispose();
        Shutdown();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (!_isExiting && _host is not null)
        {
            await ShutdownApplicationAsync();
        }
        base.OnExit(e);
    }
}
