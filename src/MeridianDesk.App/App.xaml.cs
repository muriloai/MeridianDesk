using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using MeridianDesk.App.Services;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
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
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.VaultUpgrade;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Integrations.Google;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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
    private bool _isRecreatingMainWindow;
    private bool _openingDock;
    private bool _closingDock;
    private bool _dockRequiresUnlock;
    private bool _wasUiLocked = true;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ApplyRequestedUiCulture(e.Args);

        if (e.Args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
        {
            DiagnosticPathResolver.IsZeroResidueEnabled = true;
            var uninstallEnv = new AppDeploymentEnvironment();
            var uninstallRes = await uninstallEnv.UninstallFromUserAsync(removeUserVaults: false);
            Shutdown(uninstallRes.IsSuccess ? 0 : 1);
            return;
        }

        var startupDeployment = new AppDeploymentEnvironment();
        DiagnosticPathResolver.IsZeroResidueEnabled = startupDeployment.Mode != DeploymentMode.Installed;

        RegisterGlobalExceptionHandlers();
        SqlCipherInitializer.EnsureInitialized();

        if (e.Args.Contains("--smoke", StringComparer.OrdinalIgnoreCase))
        {
            var smokeDir = Path.Combine(Path.GetTempPath(), $"meridian-smoke-{Guid.NewGuid():N}");
            try
            {
                using var smokeHost = BuildHost(
                    e.Args,
                    new NullNotificationChannel(),
                    VaultPaths.CreateDefault(smokeDir, Path.Combine(smokeDir, "backups")));
                _ = smokeHost.Services.GetRequiredService<MainViewModel>();
                _ = smokeHost.Services.GetRequiredService<IAccountSyncService>();
                Shutdown(0);
            }
            catch
            {
                Shutdown(1);
            }
            finally
            {
                try { if (Directory.Exists(smokeDir)) Directory.Delete(smokeDir, recursive: true); } catch { }
            }
            return;
        }

        _tray = new TrayAndNotificationService();
        _tray.DockReservedHeight = () => _dockWindow?.IsVisible == true ? _dockWindow.Height + 8 : 0;

        _host = BuildHost(e.Args, _tray);
        await _host.StartAsync();

        var deployment = _host.Services.GetRequiredService<IAppDeploymentEnvironment>();
        var startup = _host.Services.GetRequiredService<IStartupRegistrationService>();
        if (!deployment.IsZeroResidueActive() && startup is WindowsStartupService ws && Environment.ProcessPath is string exePath)
        {
            ws.RevalidatePathIfRegistered(exePath);
        }

        var vm = _host.Services.GetRequiredService<MainViewModel>();
        _viewModel = vm;
        vm.Gate.LanguageChanged += OnGateLanguageChanged;
        _focusService = _host.Services.GetRequiredService<FocusDockService>();
        _focusService.TasksChanged += OnFocusTasksChanged;
        _vaultSession = _host.Services.GetRequiredService<IVaultSession>();
        DiagnosticPathResolver.IsZeroResidueEnabled = deployment.IsZeroResidueActive(_vaultSession.Paths.VaultFilePath);
        _vaultSession.StateChanged += OnVaultStateChanged;
        vm.SettingsSaved += OnSettingsSaved;
        var worker = _host.Services.GetRequiredService<VaultBackgroundWorker>();

        _mainWindow = new MainWindow(vm, () => _isExiting || _isRecreatingMainWindow, () => _tray?.NotifyMinimizedToTray(), OpenDock, RequestCloseDockAsync);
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

    private void OnGateLanguageChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_viewModel is null || !_viewModel.IsLocked || _mainWindow is null)
            {
                return;
            }

            var oldWindow = _mainWindow;
            var wasVisible = oldWindow.IsVisible;
            var left = oldWindow.Left;
            var top = oldWindow.Top;
            var width = oldWindow.Width;
            var height = oldWindow.Height;
            var state = oldWindow.WindowState;

            var nextWindow = new MainWindow(_viewModel, () => _isExiting || _isRecreatingMainWindow, () => _tray?.NotifyMinimizedToTray(), OpenDock, RequestCloseDockAsync)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = left,
                Top = top,
                Width = width,
                Height = height,
                WindowState = state
            };

            _isRecreatingMainWindow = true;
            try
            {
                _mainWindow = nextWindow;
                MainWindow = nextWindow;
                if (wasVisible)
                {
                    nextWindow.Show();
                    nextWindow.Activate();
                }
                oldWindow.Close();
            }
            finally
            {
                _isRecreatingMainWindow = false;
            }
        }));
    }

    private void OnVaultStateChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_vaultSession is not null)
        {
            if (_host is not null)
            {
                var deployment = _host.Services.GetService<IAppDeploymentEnvironment>();
                if (deployment is not null)
                {
                    DiagnosticPathResolver.IsZeroResidueEnabled = deployment.IsZeroResidueActive(_vaultSession.Paths.VaultFilePath);
                }
            }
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
            try
            { await _viewModel.LoadScheduleAsync(); }
            catch { /* The dock remains the source of the operation result. */ }
        }
    }));

    private bool ReadAllDesktopsSetting()
    {
        if (_vaultSession?.IsVaultOpened != true)
            return true;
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
        if (_openingDock)
            return;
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
            if (!_focusService.IsAuthorized)
                return;
            var dock = new FocusDockWindow(ReadAllDesktopsSetting(), _focusService);
            dock.CloseRequested += async (_, _) => await RequestCloseDockAsync();
            dock.HideRequested += async (_, _) => await HideDockAsync();
            dock.Closed += (_, _) =>
            {
                if (ReferenceEquals(_dockWindow, dock))
                    _dockWindow = null;
                if (!_isExiting)
                    UpdateDockAvailability();
            };
            _dockWindow = dock;
            dock.Show();
            UpdateDockAvailability();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("FocusDock", "OpenDock", ex);
            CloseDockNow();
            _focusService?.Revoke();
            var safeMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockOperationFailed, Strings.Error_Cancelled);
            MessageBox.Show(safeMessage, Strings.Dock_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _openingDock = false; }
    }

    private void ToggleDockVisibility()
    {
        if (_dockWindow is null || _dockWindow.IsDockHidden)
            OpenDock();
        else
            _ = HideDockAsync();
    }

    private async Task HideDockAsync()
    {
        if (_dockWindow is null || _focusService?.IsAuthorized != true)
            return;
        try
        {
            var snapshot = await _focusService.ReadAsync();
            _dockWindow.SetHidden(true, snapshot.IsRunning);
            UpdateDockAvailability();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("FocusDock", "HideDockAsync", ex);
            var safeMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockOperationFailed, Strings.Error_Cancelled);
            MessageBox.Show(safeMessage, Strings.Dock_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task<bool> RequestCloseDockAsync()
    {
        if (_dockWindow is null)
            return true;
        if (_closingDock)
            return false;
        _closingDock = true;
        try
        {
            if (_focusService?.IsAuthorized == true)
            {
                var snapshot = await _focusService.ReadAsync();
                if (snapshot.IsRunning || _dockWindow.HasUnsavedDrafts)
                {
                    var message = snapshot.IsRunning
                        ? Strings.Dock_CloseConfirmRunning
                        : Strings.Dock_CloseConfirmPaused;
                    if (_dockWindow.HasUnsavedDrafts)
                        message += Strings.Dock_CloseConfirmUnsaved;
                    if (MessageBox.Show(message + Strings.Dock_CloseConfirmQuestion, Strings.Dock_CloseConfirmTitle,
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
            AppDiagnosticLog.Default.RecordException("FocusDock", "RequestCloseDockAsync", ex);
            var safeMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockSaveTimeFailed, Strings.Error_Cancelled);
            MessageBox.Show(safeMessage, Strings.Dock_SaveTimeErrorTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally { _closingDock = false; }
    }

    private void CloseDockNow()
    {
        var dock = _dockWindow;
        if (dock is null)
            return;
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
            AppDiagnosticLog.Default.RecordException("FocusDock", "ChangeDockScope", ex);
            var safeMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_VirtualDesktopSetupFailed, Strings.Error_Cancelled);
            MessageBox.Show(safeMessage, Strings.Dock_DesktopsTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            UpdateDockAvailability();
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
            return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
    }

    private async Task ShutdownApplicationAsync()
    {
        if (!await RequestCloseDockAsync())
            return;
        if (_focusService?.IsAuthorized == true)
            await _focusService.CloseAsync();
        _isExiting = true;
        _idleMonitor?.Dispose();
        CloseDockNow();
        if (_vaultSession is not null)
            _vaultSession.StateChanged -= OnVaultStateChanged;
        if (_viewModel is not null)
            _viewModel.SettingsSaved -= OnSettingsSaved;
        if (_focusService is not null)
            _focusService.TasksChanged -= OnFocusTasksChanged;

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

    private static void ApplyRequestedUiCulture(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                TrySetCulture(arg[7..]);
                return;
            }
            if (string.Equals(arg, "--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                TrySetCulture(args[i + 1]);
                return;
            }
        }
    }

    private static void TrySetCulture(string cultureName)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            Thread.CurrentThread.CurrentCulture = culture;
            Thread.CurrentThread.CurrentUICulture = culture;
            Strings.Culture = culture;
        }
        catch (CultureNotFoundException)
        {
            // Keep OS default UI culture if the CLI flag value is invalid.
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            AppDiagnosticLog.Default.RecordException("AppDomain", "DispatcherUnhandledException", args.Exception);
            var safeBody = ErrorSanitizer.ToUserSafeMessage(args.Exception, Strings.Error_UnexpectedCrashBody, Strings.Error_Cancelled);
            MessageBox.Show(safeBody, Strings.Error_UnexpectedCrashTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                AppDiagnosticLog.Default.RecordException("AppDomain", "UnhandledException", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppDiagnosticLog.Default.RecordException("TaskScheduler", "UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    public static IHost BuildHost(
        string[] args,
        INotificationChannel notificationChannel,
        VaultPaths? vaultPathsOverride = null)
    {
        var deployment = new AppDeploymentEnvironment();
        DiagnosticPathResolver.IsZeroResidueEnabled = deployment.Mode != DeploymentMode.Installed;
        var vaultSelectionPreferences = new JsonVaultSelectionPreferences(deployment);
        var defaultVaultPaths = vaultPathsOverride ?? ResolveStartupVaultPaths(deployment, vaultSelectionPreferences);

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
#if DEBUG
        builder.Logging.AddDebug();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
#else
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
#endif
        builder.Logging.AddProvider(new AppDiagnosticLoggerProvider(AppDiagnosticLog.Default));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IAppDeploymentEnvironment>(deployment);
        builder.Services.AddSingleton<IVaultSelectionPreferences>(vaultSelectionPreferences);
        builder.Services.AddSingleton<IVaultInspector, VaultInspector>();
        builder.Services.AddSingleton<IVaultUpgrader, VaultUpgradeService>();
        builder.Services.AddSingleton<IRecordVersionedCodec, RecordVersionedCodec>();
        builder.Services.AddSingleton<VaultRecordComparisonService>();
        builder.Services.AddSingleton(defaultVaultPaths);
        builder.Services.AddSingleton<VaultSessionService>();
        builder.Services.AddSingleton<IVaultSession>(sp => sp.GetRequiredService<VaultSessionService>());
        builder.Services.AddSingleton<IVaultSessionState>(sp => sp.GetRequiredService<VaultSessionService>());
        builder.Services.AddSingleton<IVaultGateFacade>(sp => sp.GetRequiredService<VaultSessionService>());
        builder.Services.AddSingleton<IUnlockedVaultSession>(sp => sp.GetRequiredService<VaultSessionService>());
        builder.Services.AddSingleton(notificationChannel);
        builder.Services.AddSingleton<IStartupRegistrationService, WindowsStartupService>();
        builder.Services.AddSingleton(new HttpClient());
        builder.Services.AddSingleton<IContextService, ContextService>();

        builder.Services.AddSingleton<AlertEngineService>();
        builder.Services.AddSingleton<IAlertBackgroundRunner>(sp => sp.GetRequiredService<AlertEngineService>());
        builder.Services.AddSingleton<ConnectedAccountService>();
        builder.Services.AddSingleton<TodayQueryService>();
        builder.Services.AddSingleton<ContactImportService>();
        builder.Services.AddSingleton<FinanceService>();
        builder.Services.AddSingleton<SubscriptionService>();
        builder.Services.AddSingleton<NotesService>();
        builder.Services.AddSingleton<FocusDockService>();
        builder.Services.AddSingleton<IFocusOwnerRemovalGuard>(sp => sp.GetRequiredService<FocusDockService>());
        builder.Services.AddSingleton<AccountOperationCoordinator>();
        builder.Services.AddSingleton<RecordMutationCoordinator>();
        builder.Services.AddSingleton<SessionLockCoordinators>();
        builder.Services.AddSingleton<TransferDiagnosticLog>();
        builder.Services.AddGoogleIntegration();
        builder.Services.AddSingleton<IAccountRemovalService, AccountRemovalService>();
        builder.Services.AddSingleton<IAccountSyncService, AccountSyncRouter>();
        builder.Services.AddSingleton<ChangeHistoryService>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<VaultBackgroundWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<VaultBackgroundWorker>());

        return builder.Build();
    }

    private static VaultPaths ResolveStartupVaultPaths(
        IAppDeploymentEnvironment deployment,
        IVaultSelectionPreferences preferences)
    {
        var selected = preferences.GetSelectedVault();
        if (selected is not null)
        {
            // Keep the saved reference even if the file moved, disappeared or became unreadable.
            // The login gate can then offer locating it without silently changing the principal.
            return VaultPaths.ForFile(selected.FilePath);
        }

        return VaultPaths.CreateDefault(deployment.GetDefaultVaultsDirectory());
    }

    private sealed class NullNotificationChannel : INotificationChannel
    {
        public Task DeliverWindowsNotificationAsync(MeridianDesk.Core.Alerts.AlertItem alert, bool genericMode, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeliverFloatingBannerAsync(MeridianDesk.Core.Alerts.AlertItem alert, bool genericMode, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
