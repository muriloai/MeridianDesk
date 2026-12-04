using System.Net.Http;
using System.Windows;
using MeridianDesk.App.Services;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.Sync;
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
    private FocusDockService? _focusService;
    private bool _isExiting;
    private bool _openingDock;
    private bool _closingDock;
    private bool _dockRequiresUnlock;
    private bool _wasUiLocked = true;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SqlCipherInitializer.EnsureInitialized();

        _tray = new TrayAndNotificationService();
        _tray.DockReservedHeight = () => _dockWindow?.IsVisible == true ? _dockWindow.Height + 8 : 0;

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
        builder.Services.AddSingleton<GoogleRestSyncAdapter>();
        builder.Services.AddSingleton<IGoogleSyncPort>(sp => sp.GetRequiredService<GoogleRestSyncAdapter>());
        builder.Services.AddSingleton<IGooglePrivateVaultDrivePort>(sp => sp.GetRequiredService<GoogleRestSyncAdapter>());
        builder.Services.AddSingleton<IContextService, ContextService>();

        builder.Services.AddSingleton<AlertEngineService>();
        builder.Services.AddSingleton<TodayQueryService>();
        builder.Services.AddSingleton<ContactImportService>();
        builder.Services.AddSingleton<FinanceService>();
        builder.Services.AddSingleton<SubscriptionService>();
        builder.Services.AddSingleton<NotesService>();
        builder.Services.AddSingleton<FocusDockService>();
        builder.Services.AddSingleton<IFocusOwnerRemovalGuard>(sp => sp.GetRequiredService<FocusDockService>());
        builder.Services.AddSingleton<GoogleOAuthProfileService>();
        builder.Services.AddSingleton<GooglePrivateVaultSyncService>();
        builder.Services.AddSingleton<IGooglePrivateVaultTransferPort>(sp => sp.GetRequiredService<GooglePrivateVaultSyncService>());
        builder.Services.AddSingleton<GoogleAccountAccessTokenProvider>();
        builder.Services.AddSingleton<GoogleAccountOperationCoordinator>();
        builder.Services.AddSingleton<RecordMutationCoordinator>();
        builder.Services.AddSingleton<TransferDiagnosticLog>();
        builder.Services.AddSingleton<IGoogleRecordTransferPort, GoogleRecordTransferPort>();
        builder.Services.AddSingleton<GoogleRecordTransferService>();
        builder.Services.AddSingleton<GoogleAccountRemovalService>();
        builder.Services.AddSingleton<ChangeHistoryService>();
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
        _focusService = _host.Services.GetRequiredService<FocusDockService>();
        _focusService.TasksChanged += OnFocusTasksChanged;
        _vaultSession = _host.Services.GetRequiredService<IVaultSession>();
        _vaultSession.StateChanged += OnVaultStateChanged;
        vm.SettingsSaved += OnSettingsSaved;
        var worker = _host.Services.GetRequiredService<VaultBackgroundWorker>();
        var finService = _host.Services.GetRequiredService<FinanceService>();

        _mainWindow = new MainWindow(vm, () => _isExiting, finService, () => _tray?.NotifyMinimizedToTray(), OpenDock);
        _idleMonitor = new IdleLockMonitor(
            () => Dispatcher.Invoke(() => { _focusService?.LockEditing(); vm.Lock(); }),
            () => worker.TriggerImmediateRun(),
            () => _focusService?.IsAuthorized == true ? _focusService.SuspendAsync() : Task.CompletedTask);

        _tray.OpenRequested += (_, _) => Dispatcher.Invoke(ShowMainWindow);
        _tray.OpenDockRequested += (_, _) => Dispatcher.Invoke(ToggleDockVisibility);
        _tray.CloseDockRequested += async (_, _) => await Dispatcher.InvokeAsync(RequestCloseDockAsync);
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

    private void OnVaultStateChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_vaultSession is not null)
        {
            if (_wasUiLocked && _vaultSession.IsVaultOpened && !_vaultSession.IsUiLocked)
                _dockRequiresUnlock = false;
            _wasUiLocked = _vaultSession.IsUiLocked;
        }
        UpdateDockAvailability();
    }));

    private void OnSettingsSaved(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(UpdateDockAvailability);

    private void OnFocusTasksChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(async () =>
    {
        if (_viewModel is { IsLocked: false })
        {
            try { await _viewModel.LoadScheduleAsync(); }
            catch { /* The dock remains the source of the operation result. */ }
        }
    }));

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
            _focusService?.Revoke();
            CloseDockNow();
            _tray?.SetDockAvailability(false, false, true);
            return;
        }

        var allDesktops = ReadAllDesktopsSetting();
        _dockWindow?.SetAllDesktops(allDesktops);
        _tray?.SetDockAvailability(!_vaultSession.IsUiLocked, _dockWindow is not null, allDesktops, _dockWindow?.IsDockHidden == true);
    }

    private async void OpenDock()
    {
        if (_openingDock) return;
        if (_dockWindow is not null)
        {
            _dockWindow.SetHidden(false, false);
            UpdateDockAvailability();
            return;
        }
        if (_vaultSession?.IsVaultOpened != true || _vaultSession.IsUiLocked)
        {
            ShowMainWindow();
            return;
        }
        if (_dockRequiresUnlock)
        {
            _viewModel?.Lock();
            ShowMainWindow();
            return;
        }

        _openingDock = true;
        try
        {
            await _focusService!.ActivateAsync();
            if (!_focusService.IsAuthorized) return;
            var dock = new FocusDockWindow(ReadAllDesktopsSetting(), _focusService);
            dock.CloseRequested += async (_, _) => await RequestCloseDockAsync();
            dock.HideRequested += async (_, _) => await HideDockAsync();
            dock.Closed += (_, _) =>
            {
                if (ReferenceEquals(_dockWindow, dock)) _dockWindow = null;
                if (!_isExiting) UpdateDockAvailability();
            };
            _dockWindow = dock;
            dock.Show();
            UpdateDockAvailability();
        }
        catch (Exception ex)
        {
            CloseDockNow();
            _focusService?.Revoke();
            MessageBox.Show(ex.Message, "Dock de foco", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _openingDock = false; }
    }

    private void ToggleDockVisibility()
    {
        if (_dockWindow is null || _dockWindow.IsDockHidden) OpenDock();
        else _ = HideDockAsync();
    }

    private async Task HideDockAsync()
    {
        if (_dockWindow is null || _focusService?.IsAuthorized != true) return;
        try
        {
            var snapshot = await _focusService.ReadAsync();
            _dockWindow.SetHidden(true, snapshot.IsRunning);
            UpdateDockAvailability();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Dock de foco", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task<bool> RequestCloseDockAsync()
    {
        if (_dockWindow is null) return true;
        if (_closingDock) return false;
        _closingDock = true;
        try
        {
            if (_focusService?.IsAuthorized == true)
            {
                var snapshot = await _focusService.ReadAsync();
                if (snapshot.IsRunning || _dockWindow.HasUnsavedDrafts)
                {
                    var message = snapshot.IsRunning
                        ? "O cronômetro está contando. Ele será pausado e salvo."
                        : "O cronômetro está pausado.";
                    if (_dockWindow.HasUnsavedDrafts)
                        message += " Anotações ainda não salvas serão descartadas.";
                    if (MessageBox.Show(message + " Fechar o dock?", "Fechar dock de foco",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                        return false;
                }
                await _focusService.CloseAsync();
            }
            _dockRequiresUnlock = true;
            CloseDockNow();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Não foi possível salvar o tempo", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally { _closingDock = false; }
    }

    private void CloseDockNow()
    {
        var dock = _dockWindow;
        if (dock is null) return;
        _dockWindow = null;
        dock.CloseConfirmed();
    }

    private void ChangeDockScope(bool allDesktops)
    {
        if (_vaultSession?.IsVaultOpened != true || (_vaultSession.IsUiLocked && _dockWindow is null))
        {
            UpdateDockAvailability();
            return;
        }
        try
        {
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
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Áreas de trabalho", MessageBoxButton.OK, MessageBoxImage.Warning);
            UpdateDockAvailability();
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
        if (!await RequestCloseDockAsync()) return;
        if (_focusService?.IsAuthorized == true) await _focusService.CloseAsync();
        _isExiting = true;
        _idleMonitor?.Dispose();
        CloseDockNow();
        if (_vaultSession is not null) _vaultSession.StateChanged -= OnVaultStateChanged;
        if (_viewModel is not null) _viewModel.SettingsSaved -= OnSettingsSaved;
        if (_focusService is not null) _focusService.TasksChanged -= OnFocusTasksChanged;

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
