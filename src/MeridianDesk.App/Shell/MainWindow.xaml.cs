using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using MeridianDesk.App.Services;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Resources;
using MeridianDesk.Infrastructure.Sync;

namespace MeridianDesk.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Func<bool> _isExiting;
    private readonly Action? _onMinimizedToTray;
    private readonly Action? _openDock;
    private readonly ActionExecutionGate _buttonGate = new();
    private bool _isClearingOAuthBoxes;

    public MainWindow(
        MainViewModel vm,
        Func<bool> isExiting,
        Action? onMinimizedToTray = null,
        Action? openDock = null)
    {
        InitializeComponent();
        _vm = vm;
        _isExiting = isExiting;
        _onMinimizedToTray = onMinimizedToTray;
        _openDock = openDock;
        DataContext = _vm;

        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.GoogleOAuthDraftCleared += (_, _) => ClearOAuthDraftBoxes();
        Loaded += (_, _) => FocusActiveGateControl();
        Closed += (_, _) => _vm.PropertyChanged -= OnVmPropertyChanged;
        UpdateLockPanels();
        UpdateActiveSection();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm.IsModalOpen)
        {
            if (_vm.IsPersonSaveConfirmOpen)
            {
                _vm.CancelPersonSave();
            }
            else
            {
                _vm.RequestModalClose();
            }
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_vm.IsLocked && _vm.ModalHasChanges)
        {
            e.Cancel = true;
            Show();
            Activate();
            _vm.RequestModalClose();
            return;
        }
        if (!_vm.IsLocked && _vm.HasPendingGoogleOAuthDraft)
        {
            e.Cancel = true;
            Show();
            Activate();
            _vm.RequestDiscardOAuthDraftOnClose(() =>
            {
                if (!_isExiting() && _vm.Settings.MinimizeToTrayOnClose)
                {
                    Hide();
                    _onMinimizedToTray?.Invoke();
                }
                else
                {
                    Close();
                }
            });
            return;
        }

        if (!_isExiting() && _vm.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _onMinimizedToTray?.Invoke();
            return;
        }
        base.OnClosing(e);
    }

    private void OnCopyHistorySnapshotClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedChangeHistoryItem is null)
            return;
        Clipboard.SetText(_vm.SelectedChangeHistoryItem.SnapshotText);
        _vm.StatusMessage = Strings.MainWin_HistoryCopied;
    }

    private void OnCopyTransferCurrentDataClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MeridianDesk.App.ViewModels.TransferOperationDisplayItem item } || string.IsNullOrWhiteSpace(item.CurrentRecordJson))
            return;
        Clipboard.SetText(item.CurrentRecordJson);
        _vm.StatusMessage = Strings.MainWin_TransferCurrentCopied;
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
        else if (e.PropertyName == nameof(MainViewModel.StatusMessage))
        {
            TriggerStatusGhostToast(_vm.StatusMessage);
        }
    }

    private void TriggerStatusGhostToast(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) ||
            string.Equals(message, Strings.Common_Ready, StringComparison.OrdinalIgnoreCase) ||
            StatusGhostBorder is null ||
            StatusGhostText is null ||
            StatusGhostTranslate is null)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            StatusGhostText.Text = message;
            StatusGhostBorder.Visibility = Visibility.Visible;

            StatusGhostBorder.BeginAnimation(OpacityProperty, null);
            StatusGhostTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);

            var moveUp = new DoubleAnimation
            {
                From = 10,
                To = -24,
                Duration = TimeSpan.FromMilliseconds(1850),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

            var fade = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromMilliseconds(1850)
            };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1850))));
            fade.Completed += (_, _) =>
            {
                if (StatusGhostBorder.Opacity <= 0.01)
                {
                    StatusGhostBorder.Visibility = Visibility.Collapsed;
                }
            };

            StatusGhostTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, moveUp);
            StatusGhostBorder.BeginAnimation(OpacityProperty, fade);
        });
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
            FocusActiveGateControl();
        }
    }

    private void FocusActiveGateControl()
    {
        if (!_vm.IsLocked)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (UnlockPanel.Visibility == Visibility.Visible)
            {
                UnlockPasswordBox.Focus();
                Keyboard.Focus(UnlockPasswordBox);
            }
            else if (CreateVaultPanel.Visibility == Visibility.Visible)
            {
                CreatePasswordBox.Focus();
                Keyboard.Focus(CreatePasswordBox);
            }
            else if (RecoveryPanel.Visibility == Visibility.Visible)
            {
                RecoveryKeyBox.Focus();
                Keyboard.Focus(RecoveryKeyBox);
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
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
        SyncAuditSection.Visibility = _vm.CurrentSection == AppSection.SyncAudit ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task RunButtonActionAsync(object? sender, string actionKey, Func<Task> action) =>
        ButtonActionRunner.RunAsync(_buttonGate, sender, actionKey, action);

    private async void OnUnlockClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "vault:unlock", async () =>
    {
        var pwd = UnlockPasswordBox.Password;
        UnlockPasswordBox.Clear();
        await _vm.UnlockVaultAsync(pwd);
    });

    private async void OnCreateVaultClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "vault:create", async () =>
    {
        var pwd = CreatePasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;
        CreatePasswordBox.Clear();
        ConfirmPasswordBox.Clear();
        await _vm.CreateVaultAsync(pwd, confirm);
    });

    private void OnChangeVaultFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Strings.Login_ChooseVaultFolderPrompt
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            _vm.ChangeVaultDirectory(dialog.SelectedPath);
        }
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "vault:restore", () =>
    {
        _vm.Gate.OpenRestoreBackupViewCommand.Execute(null);
        return Task.CompletedTask;
    });

    private void OnGatePublicSettingsClick(object sender, RoutedEventArgs e)
    {
        GatePublicSettingsPopup.IsOpen = !GatePublicSettingsPopup.IsOpen;
    }

    private void OnGateOpenRestoreViewClick(object sender, RoutedEventArgs e)
    {
        GatePublicSettingsPopup.IsOpen = false;
        _vm.Gate.OpenRestoreBackupViewCommand.Execute(null);
    }

    private async void OnGateInstallAppClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "gate:install", async () =>
    {
        GatePublicSettingsPopup.IsOpen = false;
        var info = _vm.Gate.GetDeploymentInfo();
        var body = info is not null && !string.IsNullOrWhiteSpace(info.ExistingInstalledVersion)
            ? Strings.Format(Strings.Gate_InstallReplacePromptFormat, info.ExistingInstalledVersion)
            : Strings.Gate_InstallFreshPrompt;

        var choice = MessageBox.Show(this, body, Strings.Gate_InstallConfirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (choice != MessageBoxResult.Yes)
            return;

        await _vm.Gate.InstallToComputerAsync(replaceExistingIfNewer: true);
        SyncGateDisplayToMainViewModel();
    });

    private async void OnGateImportVaultFileClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "gate:import", async () =>
    {
        GatePublicSettingsPopup.IsOpen = false;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Strings.Gate_VaultFileFilter
        };
        if (dialog.ShowDialog() == true)
        {
            await _vm.Gate.ImportVaultFileAsync(dialog.FileName);
            SyncGateDisplayToMainViewModel();
        }
    });

    private void OnSelectVaultFileClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Strings.Gate_VaultFileFilter
        };
        if (dialog.ShowDialog() == true)
        {
            _vm.Gate.SelectVaultFile(dialog.FileName);
            SyncGateDisplayToMainViewModel();
        }
    }

    private void OnGateBrowseBkpClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Strings.Gate_BackupFilterAllBkp
        };
        if (dialog.ShowDialog() == true)
        {
            var inspected = _vm.Gate.InspectFile(dialog.FileName);
            var item = new MeridianDesk.Core.Ports.VaultBackupDiscoveryItem(
                inspected.FilePath,
                inspected.FileName,
                IsBackupFile: true,
                IsValidMeridianFile: inspected.Status is MeridianDesk.Core.Ports.VaultInspectionStatus.ValidCompatible
                    or MeridianDesk.Core.Ports.VaultInspectionStatus.NeedsUpgrade
                    or MeridianDesk.Core.Ports.VaultInspectionStatus.LegacyFlatNeedsUpgrade
                    or MeridianDesk.Core.Ports.VaultInspectionStatus.NewerThanApp,
                inspected.VaultId,
                inspected.FileSchemaVersion,
                inspected.FileSeriesLabel,
                inspected.LastDataWriteAtUtc,
                inspected.FileSizeBytes,
                inspected.Status == MeridianDesk.Core.Ports.VaultInspectionStatus.ValidCompatible,
                inspected.Status is MeridianDesk.Core.Ports.VaultInspectionStatus.NeedsUpgrade
                    or MeridianDesk.Core.Ports.VaultInspectionStatus.LegacyFlatNeedsUpgrade,
                inspected.Status == MeridianDesk.Core.Ports.VaultInspectionStatus.NewerThanApp,
                inspected.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? inspected.FileSeriesLabel);
            _vm.Gate.DiscoveredBackups.Insert(0, item);
            _vm.Gate.SelectedBackupItem = item;
        }
    }

    private async void OnGateConfirmRestoreClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "gate:confirm-restore", async () =>
    {
        var selected = _vm.Gate.SelectedBackupItem;
        if (selected is null)
            return;

        await _vm.Gate.RestoreBackupAsync(selected.FilePath);
        SyncGateDisplayToMainViewModel();
    });

    private async void OnGateConfirmPremiereUpgradeClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "gate:premiere-upgrade", async () =>
    {
        var secret = GatePremiereSecretBox.Password;
        GatePremiereSecretBox.Clear();
        var isRecovery = GatePremiereRecoveryCheck.IsChecked == true;
        await _vm.Gate.ExecutePremiereUpgradeAsync(secret, isRecovery);
        SyncGateDisplayToMainViewModel();
    });

    private void SyncGateDisplayToMainViewModel()
    {
        _vm.VaultExists = _vm.Gate.VaultExists;
        _vm.VaultDirectoryDisplay = _vm.Gate.VaultDirectoryDisplay;
        _vm.VaultFolderName = _vm.Gate.VaultFolderName;
        if (!string.IsNullOrWhiteSpace(_vm.Gate.GateStatusMessage))
        {
            _vm.StatusMessage = _vm.Gate.GateStatusMessage;
        }
        UpdateLockPanels();
    }

    private void OnCopyRecoveryKeyClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.PendingRecoveryKey))
        {
            System.Windows.Clipboard.SetText(_vm.PendingRecoveryKey);
            _vm.StatusMessage = Strings.Login_RecoveryKeyCopied;
        }
    }

    private void OnShowRecoveryPanelClick(object sender, RoutedEventArgs e)
    {
        UnlockPanel.Visibility = Visibility.Collapsed;
        RecoveryPanel.Visibility = Visibility.Visible;
        FocusActiveGateControl();
    }

    private void OnBackToUnlockClick(object sender, RoutedEventArgs e)
    {
        RecoveryPanel.Visibility = Visibility.Collapsed;
        UnlockPanel.Visibility = Visibility.Visible;
        FocusActiveGateControl();
    }

    private async void OnRecoverVaultClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "vault:recover", async () =>
    {
        var key = RecoveryKeyBox.Text;
        var pwd = RecoveryNewPasswordBox.Password;
        RecoveryNewPasswordBox.Clear();
        await _vm.RecoverVaultAsync(key, pwd);
    });

    private async void OnNavTodayClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Today);
    private async void OnNavPeopleClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.People);
    private async void OnNavScheduleClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Schedule);
    private async void OnNavFinanceClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Finance);
    private async void OnNavSubscriptionsClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Subscriptions);
    private async void OnNavNotesClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Notes);
    private async void OnNavAlertsClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Alerts);
    private async void OnNavSyncAuditClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.SyncAudit);
    private async void OnNavSettingsClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.Settings);
    private async void OnNavAboutClick(object sender, RoutedEventArgs e) => await _vm.NavigateAsync(AppSection.About);

    private async void OnTodayAttentionKpiClick(object sender, RoutedEventArgs e)
    {
        _vm.ShowPeriodOverviewTab = false;
        if (_vm.TodayItems.Count == 1)
        {
            await _vm.OpenTodayItemAsync(_vm.TodayItems[0]);
            return;
        }
        TodayItemsCard?.BringIntoView();
    }

    private void OnTodayWeekKpiClick(object sender, RoutedEventArgs e)
    {
        _vm.ShowPeriodOverviewTab = true;
        Dispatcher.BeginInvoke(() => TodayPeriodItemsCard?.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnOpenVaultFolderClick(object sender, RoutedEventArgs e)
    {
        var target = _vm.VaultDirectoryDisplay;
        if (File.Exists(target))
        {
            target = Path.GetDirectoryName(target) ?? target;
        }
        if (Directory.Exists(target))
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
    }

    private void OnCopyVaultPathClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.VaultDirectoryDisplay))
        {
            System.Windows.Clipboard.SetText(_vm.VaultDirectoryDisplay);
            _vm.StatusMessage = Strings.Login_VaultPathCopied;
        }
    }

    private void OnQuickNewPersonNavClick(object sender, RoutedEventArgs e) => _vm.OpenNewPersonModal();

    private void OnQuickNewTaskNavClick(object sender, RoutedEventArgs e) => _vm.OpenNewTaskModal();

    private async void OnQuickNewPurchaseNavClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "quick:new-purchase", () => _vm.OpenNewPurchaseModalAsync());

    private async void OnQuickNewNoteNavClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "quick:new-note", () => _vm.OpenNewNoteModalAsync());

    private async void OnSearchPeopleClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "people:search", () => _vm.LoadPeopleAsync());

    private void OnToggleAllContactGroupsClick(object sender, RoutedEventArgs e)
    {
        _vm.AreContactGroupsExpanded = !_vm.AreContactGroupsExpanded;
        SetAllGroupExpanders(PeopleListBox, _vm.AreContactGroupsExpanded);
    }

    private void OnExpandAllContactGroupsClick(object sender, RoutedEventArgs e) => SetAllGroupExpanders(PeopleListBox, true);

    private void OnCollapseAllContactGroupsClick(object sender, RoutedEventArgs e) => SetAllGroupExpanders(PeopleListBox, false);

    private static void SetAllGroupExpanders(DependencyObject? parent, bool expanded)
    {
        if (parent is null)
            return;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.Expander exp)
            {
                exp.IsExpanded = expanded;
            }
            SetAllGroupExpanders(child, expanded);
        }
    }

    private async void OnImportMetaClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "import:meta", async () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = Strings.MainWin_MetaFilter };
        if (dialog.ShowDialog() == true)
        {
            await _vm.EvaluateMetaImportForReviewAsync(dialog.FileName);
        }
    });

    private void OnOAuthDraftPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isClearingOAuthBoxes)
            return;
        _vm.StageGoogleOAuthDraft(OAuthClientIdBox.Password, OAuthClientSecretBox.Password, fromJson: false);
    }

    private void ClearOAuthDraftBoxes()
    {
        if (OAuthClientIdBox is null || OAuthClientSecretBox is null)
            return;
        _isClearingOAuthBoxes = true;
        try
        {
            OAuthClientIdBox.Clear();
            OAuthClientSecretBox.Clear();
        }
        finally
        {
            _isClearingOAuthBoxes = false;
        }
    }

    private async void OnImportGoogleOAuthJsonClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "google:import-json", async () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = Strings.MainWin_GoogleOAuthFilter };
        if (dialog.ShowDialog() == true)
        {
            ClearOAuthDraftBoxes();
            await _vm.ImportGoogleOAuthJsonAsync(dialog.FileName);
        }
    });

    private async void OnSaveSelectedPersonClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "person:save-inline", () => _vm.SaveSelectedPersonAsync());
    private async void OnToggleMutePersonClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "person:toggle-mute", () => _vm.ToggleMuteSelectedPersonAsync());

    private async void OnOpenWhatsAppClick(object sender, RoutedEventArgs e)
    {
        if (_vm.IsOpeningWhatsApp)
            return;
        var res = _vm.TryGetSelectedWhatsAppUri();
        if (!res.IsSuccess)
        {
            _vm.StatusMessage = res.ErrorMessage;
            return;
        }

        _vm.IsOpeningWhatsApp = true;
        try
        {
            var uri = res.Value!.ToString();
            await Task.Run(() => Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true }));
            _vm.StatusMessage = Strings.Format(Strings.MainWin_WhatsAppOpenedFor, _vm.SelectedPerson?.FullName ?? Strings.MainWin_ContactFallback);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("MainWindow", "OpenWhatsApp", ex);
            _vm.StatusMessage = Strings.Error_OpenWhatsAppFailed;
        }
        finally
        {
            _vm.IsOpeningWhatsApp = false;
        }
    }

    private void OnCopyTextTagClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe)
            return;
        var value = fe.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            _vm.StatusMessage = Strings.Common_NothingToCopy;
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(value);
            var preview = value.Length > 36 ? value[..36] + "..." : value;
            _vm.StatusMessage = Strings.Format(Strings.Common_CopiedPreview, preview);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("MainWindow", "CopyTextTag", ex);
            _vm.StatusMessage = Strings.Error_CopyClipboardFailed;
        }
    }

    private void OnGoogleInfoClick(object sender, RoutedEventArgs e)
    {
        GoogleInfoPopup.IsOpen = !GoogleInfoPopup.IsOpen;
    }

    private void OnMetaInfoClick(object sender, RoutedEventArgs e)
    {
        MetaInfoPopup.IsOpen = !MetaInfoPopup.IsOpen;
    }

    private void OnPersonSaveConfirmVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() => PersonSaveConfirmYesButton.Focus());
        }
    }

    private async void OnChangePasswordClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "settings:change-password", async () =>
    {
        var current = CurrentPwdBox.Password;
        var next = NewPwdBox.Password;
        CurrentPwdBox.Clear();
        NewPwdBox.Clear();
        await _vm.ChangePasswordAsync(current, next);
    });

    private async void OnRenameVaultClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "settings:rename-vault", () =>
    {
        _vm.RenameVault(_vm.VaultRenameInput);
        return Task.CompletedTask;
    });

    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "settings:save", () => _vm.SaveSettingsAsync(_vm.Settings));
    private void OnOpenDockClick(object sender, RoutedEventArgs e) => _openDock?.Invoke();
    private async void OnCreateBackupClick(object sender, RoutedEventArgs e) => await RunButtonActionAsync(sender, "backup:create", () => _vm.CreateBackupAsync());
}
