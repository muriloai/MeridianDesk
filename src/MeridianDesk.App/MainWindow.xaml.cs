using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Finance;
using MeridianDesk.Infrastructure.Finance;

namespace MeridianDesk.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Func<bool> _isExiting;
    private readonly FinanceService? _financeService;
    private readonly Action? _onMinimizedToTray;

    public MainWindow(
        MainViewModel vm,
        Func<bool> isExiting,
        FinanceService? financeService = null,
        Action? onMinimizedToTray = null)
    {
        InitializeComponent();
        _vm = vm;
        _isExiting = isExiting;
        _financeService = financeService;
        _onMinimizedToTray = onMinimizedToTray;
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
            _onMinimizedToTray?.Invoke();
            return;
        }
        base.OnClosing(e);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsLocked) or nameof(MainViewModel.VaultExists) or nameof(MainViewModel.AwaitingRecoveryConfirmation))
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
            if (_vm.AwaitingRecoveryConfirmation)
            {
                UnlockPanel.Visibility = Visibility.Collapsed;
                CreateVaultPanel.Visibility = Visibility.Collapsed;
                RecoveryPanel.Visibility = Visibility.Collapsed;
                RecoveryKeyConfirmationPanel.Visibility = Visibility.Visible;
            }
            else
            {
                RecoveryKeyConfirmationPanel.Visibility = Visibility.Collapsed;
                UnlockPanel.Visibility = _vm.VaultExists ? Visibility.Visible : Visibility.Collapsed;
                CreateVaultPanel.Visibility = _vm.VaultExists ? Visibility.Collapsed : Visibility.Visible;
                RecoveryPanel.Visibility = Visibility.Collapsed;
            }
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

    private void OnChangeVaultFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Escolha a pasta para os dados do cofre"
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            _vm.ChangeVaultDirectory(dialog.SelectedPath);
        }
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Backup Meridian Desk (*.mdvault.zip;*.zip)|*.mdvault.zip;*.zip"
        };
        if (dialog.ShowDialog() == true)
        {
            await _vm.RestoreBackupIntoCurrentFolderAsync(dialog.FileName);
        }
    }

    private void OnCopyRecoveryKeyClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.PendingRecoveryKey))
        {
            System.Windows.Clipboard.SetText(_vm.PendingRecoveryKey);
            _vm.StatusMessage = "Chave de recuperacao copiada para a area de transferencia.";
        }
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

    private async void OnTodayAttentionKpiClick(object sender, RoutedEventArgs e)
    {
        if (_vm.TodayItems.Count == 1)
        {
            await _vm.OpenTodayItemAsync(_vm.TodayItems[0]);
            return;
        }
        TodayItemsCard?.BringIntoView();
    }

    private void OnTodayWeekKpiClick(object sender, RoutedEventArgs e)
    {
        _vm.ShowWeekView = true;
        Dispatcher.BeginInvoke(() => WeekItemsCard?.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnOpenVaultFolderClick(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_vm.VaultDirectoryDisplay))
        {
            Process.Start(new ProcessStartInfo { FileName = _vm.VaultDirectoryDisplay, UseShellExecute = true });
        }
    }

    private void OnCopyVaultPathClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.VaultDirectoryDisplay))
        {
            System.Windows.Clipboard.SetText(_vm.VaultDirectoryDisplay);
            _vm.StatusMessage = "Caminho do cofre copiado para a área de transferência.";
        }
    }

    private async void OnQuickNewPersonNavClick(object sender, RoutedEventArgs e)
    {
        await _vm.NavigateAsync(AppSection.People);
        QuickPersonNameBox.Focus();
    }

    private async void OnQuickNewTaskNavClick(object sender, RoutedEventArgs e)
    {
        await _vm.NavigateAsync(AppSection.Schedule);
        QuickTaskTitleBox.Focus();
    }

    private async void OnQuickNewPurchaseNavClick(object sender, RoutedEventArgs e)
    {
        await _vm.NavigateAsync(AppSection.Finance);
        PurchaseDescBox.Focus();
    }

    private async void OnQuickNewNoteNavClick(object sender, RoutedEventArgs e)
    {
        await _vm.NavigateAsync(AppSection.Notes);
        NewNoteTitleBox.Focus();
    }

    private async void OnSearchPeopleClick(object sender, RoutedEventArgs e) => await _vm.LoadPeopleAsync();

    private async void OnAddQuickPersonClick(object sender, RoutedEventArgs e)
    {
        int? day = null;
        int? month = null;
        var parts = QuickPersonBdayBox.Text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var d) && int.TryParse(parts[1], out var m) && d is >= 1 and <= 31 && m is >= 1 and <= 12)
        {
            day = d;
            month = m;
        }

        await _vm.AddQuickPersonAsync(QuickPersonNameBox.Text, QuickPersonPhoneBox.Text, day, month);
        QuickPersonNameBox.Clear();
        QuickPersonPhoneBox.Clear();
        QuickPersonBdayBox.Clear();
    }

    private async void OnImportMetaClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Exportacao Meta (*.json;*.zip)|*.json;*.zip" };
        if (dialog.ShowDialog() == true)
        {
            await _vm.EvaluateMetaImportForReviewAsync(dialog.FileName);
        }
    }

    private async void OnSaveSelectedPersonClick(object sender, RoutedEventArgs e) => await _vm.SaveSelectedPersonAsync();
    private async void OnToggleMutePersonClick(object sender, RoutedEventArgs e) => await _vm.ToggleMuteSelectedPersonAsync();

    private void OnOpenWhatsAppClick(object sender, RoutedEventArgs e)
    {
        var res = _vm.TryGetSelectedWhatsAppUri();
        if (!res.IsSuccess)
        {
            _vm.StatusMessage = res.ErrorMessage;
            return;
        }
        Process.Start(new ProcessStartInfo { FileName = res.Value!.ToString(), UseShellExecute = true });
    }

    private async void OnAddQuickTaskClick(object sender, RoutedEventArgs e)
    {
        await _vm.AddQuickTaskAsync(QuickTaskTitleBox.Text, DateOnly.FromDateTime(DateTime.Today));
        QuickTaskTitleBox.Clear();
    }

    private async void OnAddQuickEventClick(object sender, RoutedEventArgs e)
    {
        await _vm.AddEventAsync(QuickTaskTitleBox.Text, DateOnly.FromDateTime(DateTime.Today), new TimeOnly(9, 0), isAllDay: false);
        QuickTaskTitleBox.Clear();
    }

    private async void OnAddPaymentAccountClick(object sender, RoutedEventArgs e)
    {
        _ = int.TryParse(AccountDueDayBox.Text, out var due);
        _ = int.TryParse(AccountClosingOffsetBox.Text, out var offset);
        await _vm.AddPaymentAccountAsync(
            AccountNameBox.Text, PaymentAccountKind.CreditCard,
            due <= 0 ? 10 : due, ClosingRuleKind.DaysBeforeDueDate, offset <= 0 ? 7 : offset,
            ClosingDayPurchaseRule.NextCycle);
        AccountNameBox.Clear();
    }

    private async void OnSetBalanceClick(object sender, RoutedEventArgs e)
    {
        if (MainViewModel.TryParseBrlToCents(InitialBalanceBox.Text, out var cents))
        {
            await _vm.SetInitialBalanceAsync(cents, DateOnly.FromDateTime(DateTime.Today));
            InitialBalanceBox.Clear();
        }
        else
        {
            _vm.StatusMessage = "Valor de saldo invalido.";
        }
    }

    private async void OnAddExpectedIncomeClick(object sender, RoutedEventArgs e)
    {
        if (MainViewModel.TryParseBrlToCents(ExpectedIncomeAmountBox.Text, out var cents))
        {
            await _vm.AddExpectedIncomeAsync(ExpectedIncomeDescBox.Text, cents, DateOnly.FromDateTime(DateTime.Today));
            ExpectedIncomeDescBox.Clear();
            ExpectedIncomeAmountBox.Clear();
        }
        else
        {
            _vm.StatusMessage = "Valor de recebimento invalido.";
        }
    }

    private async void OnChangePasswordClick(object sender, RoutedEventArgs e)
    {
        var current = CurrentPwdBox.Password;
        var next = NewPwdBox.Password;
        CurrentPwdBox.Clear();
        NewPwdBox.Clear();
        await _vm.ChangePasswordAsync(current, next);
    }

    private void OnPreviewPurchaseClick(object sender, RoutedEventArgs e)
    {
        if (PurchaseAccountCombo.SelectedItem is not PaymentAccount acc ||
            !MainViewModel.TryParseBrlToCents(PurchaseAmountBox.Text, out var cents))
        {
            _vm.StatusMessage = "Selecione a conta e informe um valor valido.";
            return;
        }

        _ = int.TryParse(PurchaseInstallmentsBox.Text, out var inst);
        var modality = inst > 1 ? PurchaseModality.Installments : PurchaseModality.CashOrSingle;
        _vm.UpdatePurchasePreview(cents, DateOnly.FromDateTime(DateTime.Today), acc.Id, modality, Math.Max(1, inst));
    }

    private async void OnAddPurchaseClick(object sender, RoutedEventArgs e)
    {
        if (PurchaseAccountCombo.SelectedItem is not PaymentAccount acc ||
            !MainViewModel.TryParseBrlToCents(PurchaseAmountBox.Text, out var cents))
        {
            _vm.StatusMessage = "Selecione a conta e informe um valor valido.";
            return;
        }

        _ = int.TryParse(PurchaseInstallmentsBox.Text, out var inst);
        var modality = inst > 1 ? PurchaseModality.Installments : PurchaseModality.CashOrSingle;
        await _vm.AddPurchaseAsync(PurchaseDescBox.Text, cents, DateOnly.FromDateTime(DateTime.Today), PurchaseVendorBox.Text, acc.Id, modality, Math.Max(1, inst));
        PurchaseDescBox.Clear();
        PurchaseAmountBox.Clear();
        PurchaseVendorBox.Clear();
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

    private async void OnAddSubscriptionClick(object sender, RoutedEventArgs e)
    {
        MainViewModel.TryParseBrlToCents(SubAmountBox.Text, out var cents);
        await _vm.AddSubscriptionAsync(SubServiceBox.Text, SubPaidByBox.Text, SubSelfCheck.IsChecked == true, cents, DateOnly.FromDateTime(DateTime.Today.AddMonths(1)));
        SubServiceBox.Clear();
    }

    private async void OnAddNoteGroupClick(object sender, RoutedEventArgs e)
    {
        await _vm.AddNoteGroupAsync(NoteGroupNameBox.Text);
        NoteGroupNameBox.Clear();
    }

    private async void OnAddNoteClick(object sender, RoutedEventArgs e)
    {
        var groupId = (NewNoteGroupCombo.SelectedItem as MeridianDesk.Core.Notes.NoteGroup)?.Id;
        await _vm.AddNoteAsync(NewNoteTitleBox.Text, "", groupId);
        NewNoteTitleBox.Clear();
    }

    private async void OnMoveNoteToGroupClick(object sender, RoutedEventArgs e)
    {
        if (EditorNoteGroupCombo.SelectedItem is MeridianDesk.Core.Notes.NoteGroup grp)
        {
            await _vm.MoveSelectedNoteToGroupAsync(grp.Id);
        }
    }

    private async void OnClearNoteGroupClick(object sender, RoutedEventArgs e) =>
        await _vm.MoveSelectedNoteToGroupAsync(null);

    private async void OnSaveNoteAuto(object sender, RoutedEventArgs e) => await _vm.SaveSelectedNoteAsync();
    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e) => await _vm.SaveSettingsAsync(_vm.Settings);
    private async void OnCreateBackupClick(object sender, RoutedEventArgs e) => await _vm.CreateBackupAsync();
}
