using System.Diagnostics;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using MeridianDesk.App.Services;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Resources;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.Win32;

namespace MeridianDesk.App;

public partial class FocusDockWindow : Window
{
    private readonly VirtualDesktopWindowScope _desktopScope = new();
    private readonly FocusDockService _focus;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _collapseTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private FocusDockSnapshot? _snapshot;
    private long _snapshotTimestamp;
    private Guid? _selectedTaskId;
    private bool _allDesktops;
    private bool _sourceReady;
    private bool _expanded;
    private bool _hidden;
    private bool _temporaryPreview;
    private bool _refreshing;
    private bool _allowClose;
    private bool _settingEditorFields;
    private readonly Dictionary<Guid, (string Title, string Notes)> _drafts = [];
    private readonly ActionExecutionGate _commandGate = new();

    public event EventHandler? CloseRequested;
    public event EventHandler? HideRequested;
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool IsDockHidden => _hidden;
    public bool HasUnsavedDrafts => _drafts.Count > 0;
    public bool CanReorder => EditingUnlocked && _snapshot?.Queue.Count > 1;
    public bool EditingUnlocked => _focus.IsEditingUnlocked;

    public void CloseConfirmed()
    {
        _allowClose = true;
        Close();
    }

    public FocusDockWindow(bool allDesktops, FocusDockService focus)
    {
        InitializeComponent();
        _focus = focus;
        _focus.Changed += OnFocusChanged;
        _allDesktops = allDesktops;
        EditTitleBox.TextChanged += OnEditorTextChanged;
        EditNotesBox.TextChanged += OnEditorTextChanged;
        Loaded += OnLoaded;
        Closed += OnClosed;
        _pollTimer.Tick += async (_, _) => await RefreshAsync();
        _clockTimer.Tick += (_, _) => UpdateClock();
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (_hidden && !IsMouseOver && !IsKeyboardFocusWithin)
            {
                _temporaryPreview = false;
                if (_snapshot?.IsRunning == true)
                    ApplyPresentation();
                else
                    Hide();
            }
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        ApplyPresentation();
    }

    public void SetAllDesktops(bool allDesktops)
    {
        if (_allDesktops == allDesktops)
            return;
        _allDesktops = allDesktops;
        if (_sourceReady && IsVisible)
            ApplyScope();
    }

    public void SetHidden(bool hidden, bool isRunning)
    {
        _hidden = hidden;
        _temporaryPreview = false;
        if (hidden && !isRunning)
        {
            Hide();
            return;
        }
        if (!IsVisible)
            Show();
        ApplyPresentation();
        if (_sourceReady)
            ApplyScope();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Reposition();
        _pollTimer.Start();
        _clockTimer.Start();
        await RefreshAsync();
        await Task.Delay(1000);
        for (var attempt = 0; attempt < 3 && IsVisible; attempt++)
        {
            _sourceReady = true;
            if (ApplyScope())
                break;
            await Task.Delay(500);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _focus.Changed -= OnFocusChanged;
        _pollTimer.Stop();
        _clockTimer.Stop();
        _collapseTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    private void OnFocusChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(async () =>
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EditingUnlocked)));
        await RefreshAsync();
    }));

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        base.OnClosing(e);
    }

    private bool ApplyScope()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_desktopScope.TrySetVisibleOnAllDesktops(hwnd, _allDesktops, out var error))
        {
            ScopeStatus.Text = _allDesktops ? Strings.Dock_AllDesktopsCheck : Strings.Dock_OnlyThisDesktopCheck;
            ScopeStatus.ToolTip = null;
            ScopeWarning.Visibility = Visibility.Collapsed;
            IndicatorSurface.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(73, 211, 193));
            return true;
        }
        ScopeStatus.Text = Strings.Dock_DesktopScopeFailed;
        ScopeStatus.ToolTip = error;
        StatusText.Text = error;
        ScopeWarning.Visibility = Visibility.Visible;
        ScopeWarning.ToolTip = error;
        IndicatorSurface.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 190, 136));
        return false;
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || !_focus.IsAuthorized)
            return;
        _refreshing = true;
        try
        {
            var snapshot = await _focus.ReadAsync();
            _snapshot = snapshot;
            _snapshotTimestamp = Stopwatch.GetTimestamp();
            QueueList.ItemsSource = snapshot.Queue;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanReorder)));
            AvailableBox.ItemsSource = snapshot.Available;
            var selectedOwner = OwnerBox.SelectedItem as FocusOwnerChoice;
            OwnerBox.ItemsSource = snapshot.Owners;
            OwnerBox.SelectedItem = selectedOwner is not null && snapshot.Owners.Contains(selectedOwner)
                ? selectedOwner
                : snapshot.Owners.FirstOrDefault(owner => owner.OwnerAccountId == snapshot.DefaultOwnerAccountId)
                    ?? snapshot.Owners.FirstOrDefault();
            QueueCount.Text = Strings.Format(Strings.Dock_InQueueCountFormat, snapshot.Queue.Count);
            var active = snapshot.Queue.FirstOrDefault(t => t.Id == snapshot.ActiveTaskId);
            ActiveTitle.Text = active is null ? Strings.Dock_ChooseTask : Strings.Format(Strings.Dock_TaskOwnerTitleFormat, active.Title, active.OwnerLabel);
            PlayPauseButton.Content = snapshot.IsRunning ? Strings.Dock_PauseButton : Strings.Dock_StartButton;
            PlayPauseButton.IsEnabled = snapshot.Queue.Count > 0;
            DockLockButton.Content = _focus.IsEditingUnlocked ? "🔓" : "🔒";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EditingUnlocked)));
            DockLockButton.ToolTip = _focus.IsEditingUnlocked ? Strings.Dock_LockEditsTooltip : Strings.Dock_UnlockEditsTooltip;
            var hasOwners = snapshot.Owners.Count > 0;
            CreateButton.IsEnabled = PinButton.IsEnabled = OwnerBox.IsEnabled = _focus.IsEditingUnlocked && hasOwners;
            AvailableBox.IsEnabled = _focus.IsEditingUnlocked;
            UndoButton.IsEnabled = _focus.IsEditingUnlocked;
            EditorPanel.IsEnabled = _focus.IsEditingUnlocked;
            ResumeBanner.Visibility = snapshot.ResumeTaskId is null ? Visibility.Collapsed : Visibility.Visible;
            ResumeText.Text = Strings.Format(Strings.Dock_ResumePrefixFormat, snapshot.ResumeTaskTitle ?? Strings.Dock_PreviousTaskFallback);
            UndoBanner.Visibility = snapshot.UndoTaskId is null ? Visibility.Collapsed : Visibility.Visible;
            UndoText.Text = Strings.Format(Strings.Dock_CompletedPrefixFormat, snapshot.UndoTaskTitle ?? string.Empty);
            if (snapshot.Error is not null)
                StatusText.Text = snapshot.Error;
            else if (!hasOwners)
                StatusText.Text = Strings.Dock_NoActiveContextNotice;
            if (_selectedTaskId is Guid selected)
            {
                var item = snapshot.Queue.FirstOrDefault(t => t.Id == selected);
                if (item is null)
                {
                    _selectedTaskId = null;
                    EditorPanel.Visibility = Visibility.Collapsed;
                    ApplyPresentation();
                }
                else if (!_drafts.ContainsKey(selected) && !EditorPanel.IsKeyboardFocusWithin)
                {
                    SetEditorFields(item.Title, item.Notes ?? string.Empty);
                }
            }
            UpdateClock();
            if (_hidden && !_temporaryPreview && !snapshot.IsRunning && IsVisible)
                Hide();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally { _refreshing = false; }
    }

    private void UpdateClock()
    {
        var active = _snapshot?.Queue.FirstOrDefault(t => t.Id == _snapshot.ActiveTaskId);
        var elapsed = active?.Elapsed ?? TimeSpan.Zero;
        if (_snapshot?.IsRunning == true)
            elapsed += Stopwatch.GetElapsedTime(_snapshotTimestamp);
        TimerText.Text = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private void ApplyPresentation()
    {
        var indicator = _hidden && !_temporaryPreview;
        MainSurface.Visibility = indicator ? Visibility.Collapsed : Visibility.Visible;
        IndicatorSurface.Visibility = indicator ? Visibility.Visible : Visibility.Collapsed;
        DrawerSurface.Visibility = !indicator && (_expanded || _temporaryPreview) ? Visibility.Visible : Visibility.Collapsed;
        Width = indicator ? 54 : 400;
        Height = indicator ? 54 : DrawerSurface.Visibility == Visibility.Visible
            ? EditorPanel.Visibility == Visibility.Visible ? 680 : 475 : 88;
        Reposition();
    }

    private void Reposition()
    {
        if (!IsLoaded)
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 20;
            Top = area.Bottom - Height - 20;
            return;
        }
        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
            ?? System.Windows.Media.Matrix.Identity;
        var topLeft = transform.Transform(new System.Windows.Point(screen.WorkingArea.Left, screen.WorkingArea.Top));
        var bottomRight = transform.Transform(new System.Windows.Point(screen.WorkingArea.Right, screen.WorkingArea.Bottom));
        Height = Math.Min(Height, Math.Max(88, bottomRight.Y - topLeft.Y - 16));
        Left = Math.Max(topLeft.X + 8, bottomRight.X - Width - 20);
        Top = Math.Max(topLeft.Y + 8, bottomRight.Y - Height - 20);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(Reposition);

    private async Task RunCommandAsync(string actionKey, Func<Task> action, object? sender = null)
    {
        var control = sender as Control;
        await _commandGate.TryRunAsync(actionKey, async () =>
        {
            var wasEnabled = control?.IsEnabled ?? false;
            if (control is not null)
                control.IsEnabled = false;
            try
            {
                StatusText.Text = string.Empty;
                await action();
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("FocusDock", actionKey, ex);
                StatusText.Text = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockOperationFailed, Strings.Error_Cancelled);
            }
            finally
            {
                if (control is not null)
                    control.IsEnabled = wasEnabled;
            }
        });
    }

    private static Guid TagId(object sender) => (Guid)((FrameworkElement)sender).Tag;

    private Task TryCreateTaskFromDockAsync(object? sender) =>
        RunCommandAsync("dock:create", async () =>
        {
            if (OwnerBox.SelectedItem is not FocusOwnerChoice owner)
                throw new UserSafeInvalidOperationException(Strings.Dock_SelectTaskOwnerPrompt);
            var title = NewTitleBox.Text;
            var cleanTitle = title.Trim();
            if (string.IsNullOrWhiteSpace(cleanTitle))
                return;

            var fingerprint = $"{owner.OwnerAccountId:N}|{cleanTitle}";
            await _commandGate.TryRunIdempotentAsync("dock:create:idempotent", fingerprint, async () =>
            {
                await _focus.CreateTaskAsync(cleanTitle, owner.OwnerAccountId);
                NewTitleBox.Clear();
                return true;
            });
        }, sender ?? CreateButton);

    private async void OnCreateClick(object sender, RoutedEventArgs e) =>
        await TryCreateTaskFromDockAsync(sender);

    private async void OnNewTitleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await TryCreateTaskFromDockAsync(CreateButton);
        }
    }

    private async void OnPinClick(object sender, RoutedEventArgs e) => await RunCommandAsync("dock:pin", () =>
        AvailableBox.SelectedValue is Guid id ? _focus.PinAsync(id) : Task.CompletedTask, sender);

    private async void OnStartClick(object sender, RoutedEventArgs e)
    {
        var id = TagId(sender);
        await RunCommandAsync($"dock:start:{id:N}", () => _focus.StartAsync(id), sender);
    }

    private async void OnUpClick(object sender, RoutedEventArgs e)
    {
        var id = TagId(sender);
        await RunCommandAsync($"dock:move:{id:N}", () => _focus.MoveAsync(id, -1), sender);
    }

    private async void OnDownClick(object sender, RoutedEventArgs e)
    {
        var id = TagId(sender);
        await RunCommandAsync($"dock:move:{id:N}", () => _focus.MoveAsync(id, 1), sender);
    }

    private async void OnUnpinClick(object sender, RoutedEventArgs e)
    {
        var id = TagId(sender);
        if (!ConfirmDiscardDraft(id))
            return;
        await RunCommandAsync($"dock:unpin:{id:N}", async () =>
        {
            await _focus.UnpinAsync(id);
            _drafts.Remove(id);
        }, sender);
    }

    private async void OnCompleteClick(object sender, RoutedEventArgs e)
    {
        var id = TagId(sender);
        if (!ConfirmDiscardDraft(id))
            return;
        await RunCommandAsync($"dock:complete:{id:N}", async () =>
        {
            var next = await _focus.CompleteAsync(id);
            _drafts.Remove(id);
            if (next is not null)
                StatusText.Text = Strings.Format(Strings.Dock_NextOccurrenceFormat, next);
        }, sender);
    }

    private bool ConfirmDiscardDraft(Guid id) => !_drafts.ContainsKey(id) ||
        MessageBox.Show(this, Strings.Dock_UnsavedChangesConfirm,
            Strings.Dock_Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void OnSelectClick(object sender, RoutedEventArgs e)
    {
        _selectedTaskId = TagId(sender);
        var item = _snapshot?.Queue.FirstOrDefault(t => t.Id == _selectedTaskId);
        if (item is null)
            return;
        EditorPanel.Visibility = Visibility.Visible;
        ApplyPresentation();
        if (_drafts.TryGetValue(item.Id, out var draft))
            SetEditorFields(draft.Title, draft.Notes);
        else
            SetEditorFields(item.Title, item.Notes ?? string.Empty);
        EditTitleBox.Focus();
    }

    private void SetEditorFields(string title, string notes)
    {
        _settingEditorFields = true;
        try
        {
            EditTitleBox.Text = title;
            EditNotesBox.Text = notes;
        }
        finally { _settingEditorFields = false; }
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingEditorFields || _selectedTaskId is not Guid id)
            return;
        var original = _snapshot?.Queue.FirstOrDefault(item => item.Id == id);
        var title = EditTitleBox.Text;
        var notes = EditNotesBox.Text;
        if (original is not null && title == original.Title && notes == (original.Notes ?? string.Empty))
            _drafts.Remove(id);
        else
            _drafts[id] = (title, notes);
    }

    private async void OnSaveTaskClick(object sender, RoutedEventArgs e)
    {
        if (_selectedTaskId is Guid id)
            await RunCommandAsync($"dock:save:{id:N}", async () =>
            {
                var submitted = (Title: EditTitleBox.Text, Notes: EditNotesBox.Text);
                await _focus.EditAsync(id, submitted.Title, submitted.Notes);
                if (_drafts.TryGetValue(id, out var current) && current == submitted)
                    _drafts.Remove(id);
            }, sender);
    }

    private async void OnAddMinuteClick(object sender, RoutedEventArgs e)
    {
        if (_selectedTaskId is Guid id)
            await RunCommandAsync($"dock:adjust:{id:N}", () => _focus.AdjustMinutesAsync(id, 1), sender);
    }

    private async void OnSubtractMinuteClick(object sender, RoutedEventArgs e)
    {
        if (_selectedTaskId is Guid id)
            await RunCommandAsync($"dock:adjust:{id:N}", () => _focus.AdjustMinutesAsync(id, -1), sender);
    }

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e) => await RunCommandAsync("dock:play-pause", async () =>
    {
        if (_snapshot?.IsRunning == true)
            await _focus.PauseAsync();
        else if (_snapshot?.ResumeTaskId is not null || _snapshot?.ActiveTaskId is not null)
            await _focus.ResumeAsync();
        else if (_snapshot?.Queue.FirstOrDefault() is FocusDockItem first)
            await _focus.StartAsync(first.Id);
    }, sender);

    private async void OnLockClick(object sender, RoutedEventArgs e)
    {
        await RunCommandAsync("dock:lock", async () =>
        {
            if (_focus.IsEditingUnlocked)
            {
                _focus.LockEditing();
                return;
            }

            var dialog = new Window
            {
                Title = Strings.Dock_UnlockEditsDialogTitle,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.ToolWindow,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(29, 45, 64)),
                Foreground = System.Windows.Media.Brushes.White
            };
            var panel = new StackPanel { Width = 280 };
            panel.Children.Add(new TextBlock { Text = Strings.Login_VaultPasswordLabel, Margin = new Thickness(0, 0, 0, 8) });
            var password = new PasswordBox { MinHeight = 34, Padding = new Thickness(8, 6, 8, 6) };
            panel.Children.Add(password);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var cancel = new Button { Content = "Cancelar", MinWidth = 76, Margin = new Thickness(0, 0, 6, 0), IsCancel = true };
            var unlock = new Button { Content = "Desbloquear", MinWidth = 88, IsDefault = true };
            buttons.Children.Add(cancel);
            buttons.Children.Add(unlock);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            unlock.Click += (_, _) => dialog.DialogResult = true;
            password.Loaded += (_, _) => password.Focus();
            if (dialog.ShowDialog() != true)
                return;
            if (!await _focus.UnlockEditingAsync(password.Password))
            {
                MessageBox.Show(this, Strings.Dock_PasswordMismatch, Strings.Dock_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }, sender);
    }

    private async void OnResumeClick(object sender, RoutedEventArgs e) => await RunCommandAsync("dock:resume", () => _focus.ResumeAsync(), sender);
    private async void OnUndoClick(object sender, RoutedEventArgs e) => await RunCommandAsync("dock:undo", () => _focus.UndoLastCompletionAsync(), sender);
    private void OnExpandClick(object sender, RoutedEventArgs e) { _expanded = !_expanded; ApplyPresentation(); }
    private void OnHideClick(object sender, RoutedEventArgs e) => HideRequested?.Invoke(this, EventArgs.Empty);
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void OnIndicatorClick(object sender, RoutedEventArgs e) { _temporaryPreview = true; ApplyPresentation(); }

    private void OnDockMouseEnter(object sender, MouseEventArgs e)
    {
        _collapseTimer.Stop();
        if (_hidden && !_temporaryPreview)
        { _temporaryPreview = true; ApplyPresentation(); }
    }

    private void OnDockMouseLeave(object sender, MouseEventArgs e)
    {
        if (_hidden && _temporaryPreview)
            _collapseTimer.Start();
    }

    private void OnDockLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_hidden && _temporaryPreview && !IsMouseOver)
            _collapseTimer.Start();
    }

    private void OnDockPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        if (_temporaryPreview)
        {
            _temporaryPreview = false;
            if (_snapshot?.IsRunning == true)
                ApplyPresentation();
            else
                Hide();
        }
        else if (_expanded)
        {
            _expanded = false;
            ApplyPresentation();
        }
        else
            return;
        e.Handled = true;
    }
}
