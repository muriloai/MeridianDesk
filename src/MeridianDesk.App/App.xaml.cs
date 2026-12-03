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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace MeridianDesk.App;

public partial class App : System.Windows.Application
{
    private IHost? _host;
    private TrayAndNotificationService? _tray;
    private IdleLockMonitor? _idleMonitor;
    private MainWindow? _mainWindow;
    private FocusDockWindow? _dockWindow;
    private IVaultSession? _vaultSession;
    private MainViewModel? _viewModel;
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
        _viewModel = vm;
        _vaultSession = _host.Services.GetRequiredService<IVaultSession>();
        _vaultSession.StateChanged += OnVaultStateChanged;
        vm.SettingsSaved += OnSettingsSaved;
        var worker = _host.Services.GetRequiredService<VaultBackgroundWorker>();
        var finService = _host.Services.GetRequiredService<FinanceService>();

        _mainWindow = new MainWindow(vm, () => _isExiting, finService, () => _tray?.NotifyMinimizedToTray(), OpenDock);
        _idleMonitor = new IdleLockMonitor(
            () => Dispatcher.Invoke(() => vm.Lock()),
            () => worker.TriggerImmediateRun());

        _tray.OpenRequested += (_, _) => Dispatcher.Invoke(ShowMainWindow);
        _tray.OpenDockRequested += (_, _) => Dispatcher.Invoke(OpenDock);
        _tray.CloseDockRequested += (_, _) => Dispatcher.Invoke(CloseDock);
        _tray.DockScopeRequested += (_, all) => Dispatcher.Invoke(() => ChangeDockScope(all));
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
        UpdateDockAvailability();

        var startMinimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void OnVaultStateChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(UpdateDockAvailability);

    private void OnSettingsSaved(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(UpdateDockAvailability);

    private bool ReadAllDesktopsSetting()
    {
        if (_vaultSession?.IsVaultOpened != true) return true;
        using var db = _vaultSession.CreateDbContext();
        return db.Settings.AsNoTracking().FirstOrDefault()?.ShowDockOnAllVirtualDesktops ?? true;
    }

    private void UpdateDockAvailability()
    {
        if (_vaultSession?.IsVaultOpened != true)
        {
            CloseDock();
            _tray?.SetDockAvailability(false, false, true);
            return;
        }

        var allDesktops = ReadAllDesktopsSetting();
        _dockWindow?.SetAllDesktops(allDesktops);
        _tray?.SetDockAvailability(!_vaultSession.IsUiLocked, _dockWindow is not null, allDesktops);
    }

    private void OpenDock()
    {
        if (_dockWindow is not null)
        {
            _dockWindow.Activate();
            return;
        }
        if (_vaultSession?.IsVaultOpened != true || _vaultSession.IsUiLocked)
        {
            ShowMainWindow();
            return;
        }

        var dock = new FocusDockWindow(ReadAllDesktopsSetting());
        dock.CloseRequested += (_, _) => CloseDock();
        dock.Closed += (_, _) =>
        {
            if (ReferenceEquals(_dockWindow, dock)) _dockWindow = null;
            if (!_isExiting) UpdateDockAvailability();
        };
        _dockWindow = dock;
        dock.Show();
        UpdateDockAvailability();
    }

    private void CloseDock()
    {
        var dock = _dockWindow;
        if (dock is null) return;
        _dockWindow = null;
        dock.Close();
    }

    private void ChangeDockScope(bool allDesktops)
    {
        if (_vaultSession?.IsVaultOpened != true || (_vaultSession.IsUiLocked && _dockWindow is null))
        {
            UpdateDockAvailability();
            return;
        }
        using var db = _vaultSession.CreateDbContext();
        var settings = db.Settings.FirstOrDefault();
        if (settings is null)
        {
            settings = new MeridianDesk.Core.Settings.VaultSettings();
            db.Settings.Add(settings);
        }
        settings.ShowDockOnAllVirtualDesktops = allDesktops;
        db.SaveChanges();
        _dockWindow?.SetAllDesktops(allDesktops);
        _viewModel?.UpdateDockScopePreference(allDesktops);
        UpdateDockAvailability();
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
        CloseDock();
        if (_vaultSession is not null) _vaultSession.StateChanged -= OnVaultStateChanged;
        if (_viewModel is not null) _viewModel.SettingsSaved -= OnSettingsSaved;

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
