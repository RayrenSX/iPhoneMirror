using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Markers;

namespace IPhoneMirror.App.Windows;

public partial class KeyboardMappingWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private KeyboardMappingSettings _settings;
    private readonly Func<KeyboardMappingSettings, string?> _apply;
    private readonly Func<MappedKey, string?> _conflict;
    private readonly Func<Action<MappedKey>, string?> _beginCapture;
    private readonly Action _endCapture;
    private readonly Func<string> _runtimeStatus;
    private readonly Func<string?> _targetName;
    private readonly Func<KeyboardMappingEntry, Action<KeyboardMappingEntry?>, string?>? _beginPick;
    private readonly Action? _cancelPick;
    private readonly Func<MappingPreviewSurface?>? _previewSurface;
    private KeyboardMappingEditorWindow? _editor;
    private bool _pickingGame;
    private readonly Func<KeyboardMappingWindow, MarkerPanel>? _markerFactory;
    private readonly Func<string?>? _markerDevice;
    private MarkerPanel? _markers;
    internal bool HasMappingEditor => _editor != null || _pickingGame;
    internal bool IsEditing => _editor is not null || _pickingGame || _markers?.IsEditingMarkers == true;
    public ObservableCollection<KeyboardMappingRow> Rows { get; } = [];
    internal KeyboardMappingWindow(KeyboardMappingSettings settings,
        Func<KeyboardMappingSettings, string?> apply, Func<MappedKey, string?> conflict,
        Func<Action<MappedKey>, string?> beginCapture, Action endCapture, Func<string> runtimeStatus,
        Func<string?>? targetName = null,
        Func<KeyboardMappingEntry, Action<KeyboardMappingEntry?>, string?>? beginPick = null, Action? cancelPick = null,
        Func<MappingPreviewSurface?>? previewSurface = null,
        Func<KeyboardMappingWindow, MarkerPanel>? markerFactory = null, Func<string?>? markerDevice = null,
        string? profileDirectory = null, Func<KeyboardMappingSettings, string?>? saveVisuals = null)
    {
        _settings = settings.Clone();
        (_apply, _conflict, _beginCapture, _endCapture, _runtimeStatus) =
            (apply, conflict, beginCapture, endCapture, runtimeStatus);
        _targetName = targetName ?? (() => null);
        _beginPick = beginPick;
        _cancelPick = cancelPick;
        _previewSurface = previewSurface;
        _markerFactory = markerFactory;
        _markerDevice = markerDevice;
        InitializeComponent();
        DataContext = this;
        _saveVisuals = saveVisuals ?? apply;
        LoadProfiles(profileDirectory);
        PreviewKeyDown += LibraryKeys;
        Closing += (_, e) => { if (!e.Cancel) e.Cancel = !TryCloseEditor(Close); };
        Refresh();
        LocalizationService.RefreshWhenLanguageChanges(this, Refresh);
    }

    internal void ShowManager()
    {
        if (_pickingGame || _editor is { IsVisible: false }) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (_editor != null) _editor.Activate();
        else Activate();
    }

    private MarkerPanel Markers => _markers ??= _markerFactory?.Invoke(this)
        ?? new MarkerPanel(this, () => [], _ => null);

    internal void OpenMarkers(string? device, bool independent)
    {
        if (_editor != null || _pickingGame || !((FrameworkElement)Content).IsEnabled) { ShowManager(); return; }
        SetLibraryPage(false);
        ShowManager();
        MarkersTab.Content ??= Markers;
        Markers.OpenFor(device, independent);
        MarkersTab.IsSelected = true;
    }

    private void OnMappingTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != MappingTabs || MarkersTab == null) return;
        if (MarkersTab.IsSelected)
        {
            if (MarkersTab.Content == null)
            {
                MarkersTab.Content = Markers;
                Markers.OpenFor(_markerDevice?.Invoke(), independent: false);
            }
        }
        else _markers?.LeaveTab();
    }

    internal void SetRuntimeStatus(string key)
    {
        var target = _targetName();
        if (key == "MappingOff" && !_settings.HasActiveMappings)
            RuntimeStatus.Text = target ?? "";
        else RuntimeStatus.Text = target is { Length: > 0 } name
            ? LocalizationService.Format("MappingTargetStatus", name, LocalizationService.Get(key))
            : LocalizationService.Get(key);
    }

    private void Refresh()
    {
        ErrorText.Text = LocalizationService.RefreshText(ErrorText.Text);
        RefreshProfileHeader();
        EnabledBox.IsChecked = _settings.Enabled;
        SuppressBox.IsChecked = _settings.SuppressOriginalKey;
        var game = _settings.Game;
        GameBox.IsChecked = _settings.Enabled && game.Enabled;
        RemovePausedGame.Visibility = !_settings.Enabled && game.Enabled ? Visibility.Visible : Visibility.Collapsed;
        var paused = _settings.Mappings.Where(m => m.Enabled).Select(m => KeyboardMappingKeys.Display(m.Key)).ToList();
        if (game.Enabled) paused.Insert(0, "WASD / F2");
        PausedBindings.Text = !_settings.Enabled && paused.Count > 0
            ? LocalizationService.Format("GamePaused", string.Join(" / ", paused.Take(5)) + (paused.Count > 5 ? " …" : ""))
            : "";
        InvertBox.IsChecked = game.InvertY;
        StickCenter.Text = $"X {game.StickX}%    Y {game.StickY}%";
        System.Windows.Automation.AutomationProperties.SetItemStatus(PickStick, StickCenter.Text);
        LookCenter.Text = $"X {game.LookX}%    Y {game.LookY}%";
        System.Windows.Automation.AutomationProperties.SetItemStatus(PickLook, LookCenter.Text);
        StickSlider.Value = game.StickRadius;
        LookSlider.Value = game.LookSpeed;
        StickValue.Text = $"{game.StickRadius}%";
        LookValue.Text = $"{game.LookSpeed}%";
        Rows.Clear();
        foreach (var entry in _settings.Mappings) Rows.Add(new(entry));
        EmptyText.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetRuntimeStatus(_runtimeStatus());
    }

    private string? Save(KeyboardMappingSettings next, string eventName)
    {
        var error = Commit(next, _library, visualOnly: false);
        ErrorText.Text = error ?? string.Empty;
        if (error is null)
        {
            _markers?.RefreshBindings();
            DiagnosticLogger.ReverseControl("keyboard_mapping", eventName, ("count", next.Mappings.Count));
        }
        Refresh();
        return error;
    }

    private void RemoveGameFromResume(object sender, RoutedEventArgs e)
    {
        if (_settings.Enabled || !_settings.Game.Enabled) return;
        var next = _settings.Clone();
        next.Game = next.Game with { Enabled = false };
        Save(next, "game_mapping_disabled");
    }

    private void ChangeGame(object sender, RoutedEventArgs e)
    {
        var next = _settings.Clone();
        next.Game = next.Game with
        {
            Enabled = sender == GameBox ? GameBox.IsChecked == true : next.Game.Enabled,
            InvertY = InvertBox.IsChecked == true
        };
        if (sender == GameBox && next.Game.Enabled && !next.Enabled)
        {
            if (next.Mappings.Any(m => m.Enabled) || next.HadInvalidEntries)
            {
                Refresh();
                ErrorText.Text = LocalizationService.Get("GameEnableFirst");
                EnabledBox.Focus();
                return;
            }
            next.Enabled = true;
        }
        Save(next, "game_mapping_changed");
    }

    private void GameSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender == StickSlider) StickValue.Text = $"{e.NewValue:0}%";
        if (sender == LookSlider) LookValue.Text = $"{e.NewValue:0}%";
    }

    private void GameSliderCommit(object sender, RoutedEventArgs e)
    {
        var next = _settings.Clone();
        next.Game = next.Game with { StickRadius = (int)StickSlider.Value, LookSpeed = (int)LookSlider.Value };
        if (next.Game != _settings.Game) Save(next, "game_sensitivity_changed");
    }

    private void ResetGame(object sender, RoutedEventArgs e)
    {
        var next = _settings.Clone();
        next.Game = new() { Enabled = next.Game.Enabled };
        Save(next, "game_mapping_reset");
    }

    private void PickGame(object sender, RoutedEventArgs e)
    {
        if (_pickingGame || _editor != null) return;
        if (_beginPick == null || _previewSurface?.Invoke() is not { } surface)
        {
            ErrorText.Text = LocalizationService.Get("MappingPickNoPreview");
            return;
        }
        var stick = sender == PickStick;
        var game = _settings.Game;
        var entry = new KeyboardMappingEntry
        {
            X = (stick ? game.StickX : game.LookX) / 100d,
            Y = (stick ? game.StickY : game.LookY) / 100d,
            PickLabel = stick ? "WASD" : "F2"
        };
        _pickingGame = true;
        ErrorText.Text = "";
        Hide();
        void Restore(KeyboardMappingEntry? result)
        {
            if (!_pickingGame) return;
            _pickingGame = false;
            RestoreAfterPick();
            if (result == null || surface != _previewSurface?.Invoke()) return;
            var (x, y) = result.DeviceCoordinates ? surface.ToPreview(result.X, result.Y) : (result.X, result.Y);
            int Percent(double v) => Math.Clamp((int)Math.Round(v * 100), stick ? 2 : 10, stick ? 98 : 90);
            var next = _settings.Clone();
            next.Game = stick ? game with { StickX = Percent(x), StickY = Percent(y) }
                              : game with { LookX = Percent(x), LookY = Percent(y) };
            Save(next, "game_center_changed");
        }
        if (_beginPick(entry, Restore) is { } error)
        {
            Restore(null);
            ErrorText.Text = error;
        }
    }

    private void OnEnabledClick(object sender, RoutedEventArgs e)
    {
        var next = _settings.Clone();
        next.Enabled = EnabledBox.IsChecked == true;
        Save(next, next.Enabled ? "enabled" : "disabled");
    }
    private void OnSuppressClick(object sender, RoutedEventArgs e)
    {
        var next = _settings.Clone();
        next.SuppressOriginalKey = SuppressBox.IsChecked == true;
        Save(next, "original_key_policy_changed");
    }
    private void OnRowEnabledClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: KeyboardMappingRow row } box) return;
        var next = _settings.Clone();
        next.Mappings[next.Mappings.FindIndex(m => m.Id == row.Entry.Id)] = row.Entry with { Enabled = box.IsChecked == true };
        Save(next, "mapping_edited");
    }
    private void OnAddClick(object sender, RoutedEventArgs e) => Edit(null);
    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is KeyboardMappingRow row) Edit(row.Entry);
    }
    private void LocateMarker(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not KeyboardMappingRow row) return;
        MarkersTab.IsSelected = true;
        Markers.SelectBinding(row.Entry.Id);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not KeyboardMappingRow row) return;
        if (!AppPromptWindow.ConfirmDestructive(LocalizationService.Get("MappingDelete"),
                LocalizationService.Format("MappingDeleteConfirm", row.KeyText),
                LocalizationService.Get("MappingDelete"), this)) return;
        var next = _settings.Clone();
        next.Mappings.RemoveAll(entry => entry.Id == row.Entry.Id);
        Save(next, "mapping_deleted");
    }
    private void Edit(KeyboardMappingEntry? entry) => OpenMappingEditor(entry, null);

    private void OpenMappingEditor(KeyboardMappingEntry? entry, Marker? marker)
    {
        if (_editor is not null) { _editor.Activate(); return; }
        var editor = new KeyboardMappingEditorWindow(entry, _settings.Mappings, _conflict,
            _beginCapture, _endCapture, (edited, replacedId) =>
            {
                var next = _settings.Clone();
                next.Mappings.RemoveAll(m => m.Id == replacedId);
                int index = next.Mappings.FindIndex(m => m.Id == edited.Id);
                if (index >= 0) next.Mappings[index] = edited;
                else next.Mappings.Add(edited);
                if (marker == null || edited.Id != entry?.Id)
                    return Save(next, index >= 0 ? "mapping_edited" : "mapping_created");
                var previous = marker.BindingId;
                marker.BindingId = edited.Id;
                var error = Save(next, "mapping_marker_bound");
                if (error != null) marker.BindingId = previous;
                return error;
            }, BeginPick, _cancelPick, _previewSurface) { Owner = this };
        if (marker != null) editor.Wizard.SetPosition(entry!);
        _editor = editor;
        MappingTabs.IsEnabled = ProfileButton.IsEnabled = HelpButton.IsEnabled = false;
        editor.Closed += (_, _) =>
        {
            MappingTabs.IsEnabled = ProfileButton.IsEnabled = HelpButton.IsEnabled = true;
            _editor = null;
            _endCapture();
            _cancelPick?.Invoke();
        };
        editor.Show();
    }

    // Switching apps cancels the pick. Reopen the editor without taking
    // focus back from the window the user just selected.
    private void RestoreAfterPick(Window? editor = null)
    {
        var activate = KeyboardMappingOverlayWindow.HasAppFocus();
        ShowActivated = activate && editor == null;
        Show();
        if (editor != null)
        {
            editor.ShowActivated = activate;
            editor.Show();
        }
        if (activate) (editor ?? this).Activate();
    }

    private string? BeginPick(KeyboardMappingEntry entry, Action<KeyboardMappingEntry?> completed)
    {
        if (_beginPick is null) return LocalizationService.Get("MappingPickNoPreview");
        var editor = _editor;
        editor?.Hide();
        Hide();
        var restored = false;
        void Restore(KeyboardMappingEntry? result)
        {
            if (restored || editor is null || editor.IsEditorClosed || !ReferenceEquals(_editor, editor)) return;
            restored = true;
            RestoreAfterPick(editor);
            completed(result);
        }
        var error = _beginPick(entry, Restore);
        if (error is not null) Restore(null);
        return error;
    }
    internal bool TryCloseEditor(Action resumeClose)
    {
        if (_markers?.CanClose() == false)
        {
            SetLibraryPage(false);
            MarkersTab.IsSelected = true;
            ShowManager();
            return false;
        }
        if (_pickingGame)
        {
            _pickingGame = false;
            _cancelPick?.Invoke();
        }
        // WPF skips an owned window's Closing event when its owner closes.
        if (_editor is not { } editor || editor.RequestOwnerClose(resumeClose)) return true;
        // Wait until the owner's Closing event has been cancelled before
        // restoring windows hidden by the original-preview picking flow.
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_editor, editor) || editor.IsEditorClosed) return;
            _cancelPick?.Invoke();
            Show(); editor.Show(); editor.Activate();
        });
        return false;
    }
    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        var sections = MarkersTab.IsSelected
            ? new[] { LocalizationService.Get("MarkerDescription"), LocalizationService.Get("MarkerEditHelp"), Markers.ShortcutHelp }
            : new[] { LocalizationService.Get("MappingGlobalHelp"), LocalizationService.Get("MappingAutoSave"), LocalizationService.Get("MappingGameGuide") };
        AppPromptWindow.Inform(LocalizationService.Get("MappingGuide"), string.Join("\n\n", sections), this);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

public sealed class KeyboardMappingRow
{
    internal KeyboardMappingRow(KeyboardMappingEntry entry) => Entry = entry;
    internal KeyboardMappingEntry Entry { get; }
    public string KeyText => KeyboardMappingKeys.Display(Entry.Key);
    public string ActionText => LocalizationService.Get("MappingAction" + Entry.Action);
    public bool Enabled => Entry.Enabled;
    public string ParameterText => Entry.IsSwipe
        ? LocalizationService.Format("MappingSwipeSummary", Entry.X * 100, Entry.Y * 100,
            Entry.EndPoint.X * 100, Entry.EndPoint.Y * 100, Entry.DurationMs)
        : Entry.Action == MappedTouchAction.LongPress
            ? LocalizationService.Format("MappingHoldSummary", Entry.X * 100, Entry.Y * 100, Entry.DurationMs)
            : Entry.Action == MappedTouchAction.DoubleTap
                ? LocalizationService.Format("MappingDoubleSummary", Entry.X * 100, Entry.Y * 100, Entry.IntervalMs)
                : LocalizationService.Format("MappingPointSummary", Entry.X * 100, Entry.Y * 100);
}
