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
    internal bool IsEditing => (IsDocked && MappingRoot.IsVisible || !IsDocked) &&
        (_editor is not null || _pickingGame || _markers?.IsEditingMarkers == true);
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
        MappingRoot.PreviewKeyDown += LibraryKeys;
        Loaded += (_, _) => EnsureWorkspace();
        PageHeader.MouseLeftButtonDown += (_, e) => { if (!IsDocked && !e.Handled) DragMove(); };
        MappingRoot.IsVisibleChanged += (_, _) =>
        {
            if (!MappingRoot.IsVisible) _markers?.Suspend();
            else _markers?.Resume();
        };
        Closing += (_, e) => { if (!e.Cancel) e.Cancel = !TryCloseEditor(Close); };
        Refresh();
        LocalizationService.RefreshWhenLanguageChanges(this, Refresh);
    }

    internal bool IsDocked => PracticeHost != null;
    internal Border? PracticeHost { get; private set; }
    internal Func<bool>? CanPractice { get; private set; }
    internal Window DialogOwner => OwnerWindow ?? this;
    private Window? OwnerWindow { get; set; }
    internal void Dock(Window owner, Border sidebar, Border practice, Func<bool> canPractice)
    {
        OwnerWindow = owner;
        PracticeHost = practice;
        CanPractice = canPractice;
        WindowShell.Children.Remove(DockRoot);
        MappingRoot.DataContext = this;
        sidebar.Child = DockRoot;
        owner.Closed += OwnerClosed;
        owner.Deactivated += PauseRecording;
        Closed += (_, _) =>
        {
            owner.Closed -= OwnerClosed;
            owner.Deactivated -= PauseRecording;
        };
    }
    internal void ShowDetail(Window dialog)
    {
        if (!IsDocked) { dialog.Show(); return; }
        // Keep the preview canvas mounted so a live draft can still be dragged.
        var body = (FrameworkElement)dialog.Content;
        dialog.Content = null;
        body.DataContext = dialog.DataContext;
        body.Margin = new Thickness(0);
        MappingRoot.Opacity = 0;
        MappingRoot.IsEnabled = false;
        DetailHost.Child = body;
        DetailHost.Visibility = Visibility.Visible;
        dialog.Closed += (_, _) =>
        {
            DetailHost.Child = null;
            DetailHost.Visibility = Visibility.Collapsed;
            MappingRoot.IsEnabled = true;
            MappingRoot.Opacity = 1;
        };
    }

    private void PauseRecording(object? sender, EventArgs e) => _editor?.PauseRecording();
    private void OwnerClosed(object? sender, EventArgs e) => Close();

    private void EnsureWorkspace()
    {
        if (_markers != null) return;
        _markers = _markerFactory?.Invoke(this) ?? new MarkerPanel(this, () => [], _ => null);
        MarkerHost.Content = _markers;
        _markers.OpenFor(_markerDevice?.Invoke(), independent: false);
    }

    internal void ShowManager()
    {
        if (_pickingGame || !IsDocked && _editor is { IsVisible: false }) return;
        if (!IsDocked && !IsVisible) Show();
        EnsureWorkspace();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (_editor != null && !IsDocked) _editor.Activate();
        else DialogOwner.Activate();
    }

    internal void OpenMarkers(string? device, bool independent)
    {
        ShowManager();
        if (_editor != null || _pickingGame || !MappingRoot.IsEnabled) return;
        SetLibraryPage(false);
        _markers!.OpenFor(device, independent);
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

    private MappingPreviewSurface? CurrentSurface() => IsDocked ? _markers?.Surface : _previewSurface?.Invoke();
    private void CancelPick()
    {
        if (IsDocked) _markers?.FinishPick();
        else _cancelPick?.Invoke();
    }

    private void PickGame(object sender, RoutedEventArgs e)
    {
        if (_pickingGame || _editor != null) return;
        if (_beginPick == null || CurrentSurface() is not { } surface)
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
        if (!IsDocked) { Hide(); _markers?.Suspend(); }
        void Restore(KeyboardMappingEntry? result)
        {
            if (!_pickingGame) return;
            _pickingGame = false;
            RestoreAfterPick();
            if (result == null || surface != CurrentSurface()) return;
            var (x, y) = result.DeviceCoordinates ? surface.ToPreview(result.X, result.Y) : (result.X, result.Y);
            int Percent(double v) => Math.Clamp((int)Math.Round(v * 100), stick ? 2 : 10, stick ? 98 : 90);
            var next = _settings.Clone();
            next.Game = stick ? game with { StickX = Percent(x), StickY = Percent(y) }
                              : game with { LookX = Percent(x), LookY = Percent(y) };
            Save(next, "game_center_changed");
        }
        if ((IsDocked ? _markers!.StartPick(entry, Restore) : _beginPick(entry, Restore)) is { } error)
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
    internal void ToggleBinding(KeyboardMappingRow row, bool enabled)
    {
        var next = _settings.Clone();
        int index = next.Mappings.FindIndex(m => m.Id == row.Entry.Id);
        if (index < 0) return;
        next.Mappings[index] = next.Mappings[index] with { Enabled = enabled };
        Save(next, "mapping_edited");
    }
    internal string? BeginQuickCapture(Action<MappedKey> callback) => _beginCapture(callback);
    internal void EndQuickCapture() => _endCapture();
    internal string? SaveQuick(KeyboardMappingEntry entry, Marker? marker)
    {
        if ((entry.Validate() ?? _conflict(entry.Key!)) is { } error) return LocalizationService.Get(error);
        var next = _settings.Clone();
        if (next.Mappings.Any(m => m.Id != entry.Id && m.Key!.SamePhysicalKey(entry.Key!)))
            return LocalizationService.Get("MappingDuplicate");
        var index = next.Mappings.FindIndex(m => m.Id == entry.Id);
        if (index >= 0) next.Mappings[index] = entry;
        else next.Mappings.Add(entry);
        var previous = marker?.BindingId;
        if (marker != null) marker.BindingId = entry.Id;
        var issue = Save(next, index >= 0 ? "mapping_edited" : "mapping_created");
        if (issue != null && marker != null) marker.BindingId = previous;
        return issue;
    }

    internal void OnAddClick(object sender, RoutedEventArgs e) => Edit(null);
    internal void DeleteBinding(KeyboardMappingRow row)
    {
        if (!AppPromptWindow.ConfirmDestructive(LocalizationService.Get("MappingDelete"),
                LocalizationService.Format("MappingDeleteConfirm", row.KeyText),
                LocalizationService.Get("MappingDelete"), DialogOwner)) return;
        var next = _settings.Clone();
        next.Mappings.RemoveAll(entry => entry.Id == row.Entry.Id);
        Save(next, "mapping_deleted");
    }
    private void Edit(KeyboardMappingEntry? entry) => OpenMappingEditor(entry, null);

    private void OpenMappingEditor(KeyboardMappingEntry? entry, Marker? marker)
    {
        if (_editor is not null) { if (!IsDocked) _editor.Activate(); return; }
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
            }, BeginPick, CancelPick, IsDocked ? CurrentSurface : _previewSurface) { Owner = DialogOwner };
        if (marker != null) editor.Wizard.SetPosition(entry!);
        _editor = editor;
        if (IsDocked) _markers?.EnableCanvas(false);
        Workspace.IsEnabled = ProfileButton.IsEnabled = HelpButton.IsEnabled = false;
        editor.Closed += (_, _) =>
        {
            Workspace.IsEnabled = ProfileButton.IsEnabled = HelpButton.IsEnabled = true;
            _editor = null;
            if (IsDocked) _markers?.EnableCanvas(true);
            _endCapture();
            CancelPick();
        };
        if (IsDocked) editor.PrepareSidebar();
        ShowDetail(editor);
    }

    // Switching apps cancels the pick. Reopen the editor without taking
    // focus back from the window the user just selected.
    private void RestoreAfterPick(Window? editor = null)
    {
        var activate = KeyboardMappingOverlayWindow.HasAppFocus();
        if (!IsDocked)
        {
            ShowActivated = activate && editor == null;
            Show();
        }
        _markers?.Resume();
        if (editor != null && !IsDocked)
        {
            editor.ShowActivated = activate;
            editor.Show();
        }
        if (activate) (IsDocked ? DialogOwner : (Window?)editor ?? DialogOwner).Activate();
    }

    private string? BeginPick(KeyboardMappingEntry entry, Action<KeyboardMappingEntry?> completed)
    {
        if (IsDocked) return _markers!.StartPick(entry, completed);
        if (_beginPick is null) return LocalizationService.Get("MappingPickNoPreview");
        var editor = _editor;
        editor?.Hide();
        Hide();
        _markers?.Suspend();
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
            ShowManager();
            return false;
        }
        if (_pickingGame)
        {
            _pickingGame = false;
            CancelPick();
        }
        // WPF skips an owned window's Closing event when its owner closes.
        if (_editor is not { } editor || editor.RequestOwnerClose(resumeClose)) return true;
        // Wait until the owner's Closing event has been cancelled before
        // restoring windows hidden by the original-preview picking flow.
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_editor, editor) || editor.IsEditorClosed) return;
            CancelPick();
            if (!IsDocked) { Show(); editor.Show(); editor.Activate(); }
            else DialogOwner.Activate();
        });
        return false;
    }
    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        var sections = new[] { "MappingQuickHint", "MarkerEditHelp", "MarkerDescription",
            "MappingGlobalHelp", "MappingAutoSave", "MappingGameGuide" }.Select(LocalizationService.Get);
        AppPromptWindow.Inform(LocalizationService.Get("MappingGuide"),
            string.Join("\n\n", sections.Append(_markers?.ShortcutHelp)), DialogOwner);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (ProfilePage.IsVisible) SetLibraryPage(false);
        else Close();
    }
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
