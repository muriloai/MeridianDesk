using System.ComponentModel;
using System.IO;
using System.Windows;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Infrastructure.Finance;
using Microsoft.Win32;

namespace MeridianDesk.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Func<bool> _isExiting;
    private readonly FinanceService? _financeService;

    public MainWindow(MainViewModel vm, Func<bool> isExiting, FinanceService? financeService = null)
    {
        InitializeComponent();
        _vm = vm;
        _isExiting = isExiting;
        _financeService = financeService;
        DataContext = _vm;

        _vm.PropertyChanged += OnVmPropertyChanged;
        UpdateLockPanels();
        UpdateActiveSection();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExiting() && _vm.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsLocked) or nameof(MainViewModel.VaultExists))
        {
            UpdateLockPanels();
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentSection))
        {
            UpdateActiveSection();
        }
    }

    private void UpdateLockPanels()
    {
        WorkspaceGrid.Visibility = _vm.IsLocked ? Visibility.Collapsed : Visibility.Visible;
        if (_vm.IsLocked)
        {
            UnlockPanel.Visibility = _vm.VaultExists ? Visibility.Visible : Visibility.Collapsed;
            CreateVaultPanel.Visibility = _vm.VaultExists ? Visibility.Collapsed : Visibility.Visible;
            RecoveryPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateActiveSection()
    {
        TodaySection.Visibility = _vm.CurrentSection == AppSection.Today ? Visibility.Visible : Visibility.Collapsed;
        PeopleSection.Visibility = _vm.CurrentSection == AppSection.People ? Visibility.Visible : Visibility.Collapsed;
        ScheduleSection.Visibility = _vm.CurrentSection == AppSection.Schedule ? Visibility.Visible : Visibility.Collapsed;
        FinanceSection.Visibility = _vm.CurrentSection == AppSection.Finance ? Visibility.Visible : Visibility.Collapsed;
        SubscriptionsSection.Visibility = _vm.CurrentSection == AppSection.Subscriptions ? Visibility.Visible : Visibility.Collapsed;
        NotesSection.Visibility = _vm.CurrentSection == AppSection.Notes ? Visibility.Visible : Visibility.Collapsed;
        AlertsSection.Visibility = _vm.CurrentSection == AppSection.Alerts ? Visibility.Visible : Visibility.Collapsed;
        SettingsSection.Visibility = _vm.CurrentSection == AppSection.Settings ? Visibility.Visible : Visibility.Collapsed;
        AboutSection.Visibility = _vm.CurrentSection == AppSection.About ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        var pwd = UnlockPasswordBox.Password;
        UnlockPasswordBox.Clear();
        await _vm.UnlockVaultAsync(pwd);
    }

    private async void OnCreateVaultClick(object sender, RoutedEventArgs e)
    {
        var pwd = CreatePasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;
        CreatePasswordBox.Clear();
        ConfirmPasswordBox.Clear();
        await _vm.CreateVaultAsync(pwd, confirm);
    }

    private void OnShowRecoveryPanelClick(object sender, RoutedEventArgs e)
    {
        UnlockPanel.Visibility = Visibility.Collapsed;
        RecoveryPanel.Visibility = Visibility.Visible;
    }

    private void OnBackToUnlockClick(object sender, RoutedEventArgs e)
    {
        RecoveryPanel.Visibility = Visibility.Collapsed;
        UnlockPanel.Visibility = Visibility.Visible;
    }

    private async void OnRecoverVaultClick(object sender, RoutedEventArgs e)
    {
        var key = RecoveryKeyBox.Text;
        var pwd = RecoveryNewPasswordBox.Password;
        RecoveryNewPasswordBox.Clear();
        await _vm.RecoverVaultAsync(key, pwd);
    }

    private async void OnNavTodayClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Today);
    private async void OnNavPeopleClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.People);
    private async void OnNavScheduleClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Schedule);
    private async void OnNavFinanceClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Finance);
    private async void OnNavSubscriptionsClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Subscriptions);
    private async void OnNavNotesClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Notes);
    private async void OnNavAlertsClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Alerts);
    private async void OnNavSettingsClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Settings);
    private async void OnNavAboutClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.About);

    private async void OnAddQuickPersonClick(object sender, RoutedEventArgs e)
    {
        await _vm.AddQuickPersonAsync(QuickPersonNameBox.Text, QuickPersonPhoneBox.Text, null, null);
        QuickPersonNameBox.Clear();
        QuickPersonPhoneBox.Clear();
    }

    private async void OnImportMetaClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Exportacao Meta (*.json;*.zip)|*.json;*.zip"
        };
        if (dialog.ShowDialog() == true)
        {
            await _vm.ImportMetaFileAsync(dialog.FileName);
        }
    }

    private async void OnAddQuickTaskClick(object sender, RoutedEventArgs e)
    {
        await _vm.AddQuickTaskAsync(QuickTaskTitleBox.Text, DateOnly.FromDateTime(DateTime.Today));
        QuickTaskTitleBox.Clear();
    }

    private async void OnExportFinanceClick(object sender, RoutedEventArgs e)
    {
        if (_financeService is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"meridian-financeiro-{_vm.SelectedFinanceYear}-{_vm.SelectedFinanceMonth:D2}.csv"
        };
        if (dialog.ShowDialog() == true)
        {
            var (csv, json) = await _financeService.ExportPeriodAsync(_vm.SelectedFinanceYear, _vm.SelectedFinanceMonth);
            await File.WriteAllTextAsync(dialog.FileName, csv);
            await File.WriteAllTextAsync(Path.ChangeExtension(dialog.FileName, ".json"), json);
            _vm.StatusMessage = "Exportacoes CSV e JSON gravadas (contem dados legiveis).";
        }
    }

    private async void OnCreateBackupClick(object sender, RoutedEventArgs e) => await _vm.CreateBackupAsync();
}
