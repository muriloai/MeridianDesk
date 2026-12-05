using System.Drawing;
using System.Windows.Forms;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;

namespace MeridianDesk.App.Services;

public sealed class TrayAndNotificationService : INotificationChannel, IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _openDockItem;
    private readonly ToolStripMenuItem _closeDockItem;
    private readonly ToolStripMenuItem _allDesktopsItem;
    private readonly Icon? _customIcon;
    private AlertItem? _lastClickedAlert;
    public Func<double>? DockReservedHeight { get; set; }
    public event EventHandler? OpenRequested;
    public event EventHandler? OpenDockRequested;
    public event EventHandler? CloseDockRequested;
    public event EventHandler<bool>? DockScopeRequested;
    public event EventHandler? LockRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler<AlertItem>? NotificationClicked;

    public TrayAndNotificationService()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(Strings.Tray_OpenApp, null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty));
        _openDockItem = new ToolStripMenuItem(Strings.Tray_OpenDock, null, (_, _) => OpenDockRequested?.Invoke(this, EventArgs.Empty));
        _closeDockItem = new ToolStripMenuItem(Strings.Tray_CloseDock, null, (_, _) => CloseDockRequested?.Invoke(this, EventArgs.Empty));
        _allDesktopsItem = new ToolStripMenuItem(Strings.Tray_DockAllDesktops) { CheckOnClick = true, Checked = true };
        _allDesktopsItem.Click += (_, _) => DockScopeRequested?.Invoke(this, _allDesktopsItem.Checked);
        menu.Items.Add(_openDockItem);
        menu.Items.Add(_closeDockItem);
        menu.Items.Add(_allDesktopsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Strings.Tray_Lock, null, (_, _) => LockRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Strings.Tray_ExitApp, null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _customIcon = TryLoadEmbeddedBrandIcon();
        _notifyIcon = new NotifyIcon
        {
            Icon = _customIcon ?? SystemIcons.Application,
            Text = Strings.App_Name,
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (_lastClickedAlert is not null)
            {
                NotificationClicked?.Invoke(this, _lastClickedAlert);
            }
            else
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    public void SetDockAvailability(bool canOpenDock, bool dockOpen, bool allDesktops, bool dockHidden = false)
    {
        _openDockItem.Enabled = canOpenDock || dockOpen;
        _openDockItem.Text = dockOpen ? dockHidden ? Strings.Tray_ShowDock : Strings.Tray_HideDock : Strings.Tray_OpenDock;
        _closeDockItem.Enabled = dockOpen;
        _allDesktopsItem.Enabled = canOpenDock || dockOpen;
        _allDesktopsItem.Checked = allDesktops;
    }

    private static Icon? TryLoadEmbeddedBrandIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/MeridianDesk;component/Assets/meridian.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream, new Size(32, 32));
            }
        }
        catch
        {
            // Fallback safe for headless unit test environments.
        }

        return null;
    }

    public void NotifyMinimizedToTray()
    {
        _lastClickedAlert = null;
        _notifyIcon.ShowBalloonTip(
            4000,
            Strings.App_Name,
            Strings.Tray_MinimizedMessage,
            ToolTipIcon.Info);
    }

    public Task DeliverWindowsNotificationAsync(AlertItem alert, bool genericMode, CancellationToken cancellationToken = default)
    {
        _lastClickedAlert = alert;
        var title = genericMode ? Strings.App_Name : alert.Title;
        var text = genericMode
            ? Strings.Tray_GenericNotificationBody
            : (alert.Subtitle ?? alert.Title);

        _notifyIcon.ShowBalloonTip(5000, title, text, ToolTipIcon.Info);
        return Task.CompletedTask;
    }

    public Task DeliverFloatingBannerAsync(AlertItem alert, bool genericMode, CancellationToken cancellationToken = default)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
            return Task.CompletedTask;

        dispatcher.Invoke(() =>
        {
            var banner = new FloatingBannerWindow(alert, genericMode, clicked =>
            {
                NotificationClicked?.Invoke(this, clicked);
            }, DockReservedHeight?.Invoke() ?? 0);
            banner.Show();
        });
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _customIcon?.Dispose();
    }
}
