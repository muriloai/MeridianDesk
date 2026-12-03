using System.Windows;
using System.Windows.Interop;
using MeridianDesk.App.Services;

namespace MeridianDesk.App;

public partial class FocusDockWindow : Window
{
    private readonly VirtualDesktopWindowScope _desktopScope = new();
    private bool _allDesktops;
    private bool _sourceReady;

    public event EventHandler? CloseRequested;

    public FocusDockWindow(bool allDesktops)
    {
        InitializeComponent();
        _allDesktops = allDesktops;
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 24;
        Top = area.Bottom - Height - 24;
        ScopeStatus.Text = "Preparando áreas de trabalho…";
        Loaded += OnLoaded;
    }

    public void SetAllDesktops(bool allDesktops)
    {
        _allDesktops = allDesktops;
        if (_sourceReady) ApplyScope();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // The Shell registers an application view after WPF creates and shows
        // its HWND. SourceInitialized is too early on the tested Windows build.
        await Task.Delay(1000);
        for (var attempt = 0; attempt < 3 && IsVisible; attempt++)
        {
            _sourceReady = true;
            if (ApplyScope()) return;
            await Task.Delay(500);
        }
    }

    private bool ApplyScope()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_desktopScope.TrySetVisibleOnAllDesktops(hwnd, _allDesktops, out var error))
        {
            ScopeStatus.Text = _allDesktops ? "Todas as áreas de trabalho" : "Somente esta área";
            ScopeStatus.ToolTip = null;
            return true;
        }

        ScopeStatus.Text = "Falha nas áreas de trabalho";
        ScopeStatus.ToolTip = error;
        return false;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
