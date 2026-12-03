using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MeridianDesk.Core.Alerts;

namespace MeridianDesk.App;

public partial class FloatingBannerWindow : Window
{
    private readonly AlertItem _alert;
    private readonly Action<AlertItem> _onClicked;
    private readonly DispatcherTimer _autoHideTimer;

    public FloatingBannerWindow(AlertItem alert, bool genericMode, Action<AlertItem> onClicked, double dockReservedHeight = 0)
    {
        InitializeComponent();
        _alert = alert;
        _onClicked = onClicked;

        TitleText.Text = genericMode ? "Meridian Desk" : alert.Title;
        BodyText.Text = genericMode
            ? "Você tem um aviso pendente. Clique para abrir."
            : (alert.Subtitle ?? alert.Title);

        var workArea = SystemParameters.WorkArea;
        Loaded += (_, _) =>
        {
            Left = workArea.Right - ActualWidth - 16;
            Top = Math.Max(workArea.Top + 8, workArea.Bottom - ActualHeight - 16 - dockReservedHeight);
        };

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _autoHideTimer.Tick += (_, _) => CloseBanner();
        _autoHideTimer.Start();
    }

    private void OnBannerClicked(object sender, MouseButtonEventArgs e)
    {
        CloseBanner();
        _onClicked(_alert);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseBanner();
    }

    private void CloseBanner()
    {
        _autoHideTimer.Stop();
        Close();
    }
}
