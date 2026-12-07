using System.Windows;
using System.Windows.Controls;
using MeridianDesk.App.Services;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Resources;

namespace MeridianDesk.App.Features.Finance;

/// <summary>
/// Finance screen UserControl. Keeps file-dialog destination selection in the WPF adapter
/// and delegates export execution to <see cref="FinanceViewModel"/>.
/// </summary>
public partial class FinanceView : UserControl
{
    private readonly ActionExecutionGate _buttonGate = new();

    public FinanceView()
    {
        InitializeComponent();
    }

    private async void OnExportFinanceClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not FinanceViewModel vm)
            return;

        await ButtonActionRunner.RunAsync(_buttonGate, sender, "finance:export-dialog", async () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = Strings.MainWin_CsvFilter,
                FileName = vm.DefaultExportFileName
            };
            if (dialog.ShowDialog() == true)
            {
                await vm.ExportPeriodAsync(dialog.FileName);
            }
        });
    }
}
