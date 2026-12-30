using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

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
    internal bool IsEditing => _editor is not null || _pickingGame;
    private string _statusKey = "MappingOff";
    public ObservableCollection<KeyboardMappingRow> Rows { get; } = [];
    internal KeyboardMappingWindow(KeyboardMappingSettings settings,
        Func<KeyboardMappingSettings, string?> apply, Func<MappedKey, string?> conflict,
        Func<Action<MappedKey>, string?> beginCapture, Action endCapture, Func<string> runtimeStatus,
        Func<string?>? targetName = null,
        Func<KeyboardMappingEntry, Action<KeyboardMappingEntry?>, string?>? beginPick = null, Action? cancelPick = null,
        Func<MappingPreviewSurface?>? previewSurface = null)
    {
        _settings = settings.Clone();
        (_apply, _conflict, _beginCapture, _endCapture, _runtimeStatus) =
            (apply, conflict, beginCapture, endCapture, runtimeStatus);
        _targetName = targetName ?? (() => null);
        _beginPick = beginPick;
        _cancelPick = cancelPick;
        _previewSurface = previewSurface;
        InitializeComponent();
        DataContext = this;
        Closing += (_, e) => { if (!e.Cancel) e.Cancel = !TryCloseEditor(Close); };
        Refresh();
        LocalizationService.RefreshWhenLanguageChanges(this, Refresh);
    }

    internal void SetRuntimeStatus(string key)
    {
        _statusKey = key;
        RuntimeStatus.Text = _targetName() is { Length: > 0 } name
            ? LocalizationService.Format("MappingTargetStatus", name, LocalizationService.Get(key))
            : LocalizationService.Get(key);
    }

    private void Refresh()
    {
        ErrorText.Text = LocalizationService.RefreshText(ErrorText.Text);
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
        LookCenter.Text = $"X {game.LookX}%    Y {game.LookY}%";
        LeftButtonTarget.Text = ButtonPosition(game.LeftButton);
        RightButtonTarget.Text = ButtonPosition(game.RightButton);
        ClearLeftButton.IsEnabled = game.LeftButton is not null;
        ClearRightButton.IsEnabled = game.RightButton is not null;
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
        var error = _apply(next);
        ErrorText.Text = error ?? string.Empty;
        if (error is null)
        {
            _settings = next.Clone();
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

    private static string ButtonPosition(GameButtonTarget? target) => target is { } point
        ? LocalizationService.Format("MappingPointSummary", point.X * 100, point.Y * 100)
        : LocalizationService.Get("GameButtonUnbound");

    private void ClearGameButton(object sender, RoutedEventArgs e) => SetGameButton(sender == ClearLeftButton, null);

    private void SetGameButton(bool left, GameButtonTarget? target)
    {
        var next = _settings.Clone();
        next.Game = left ? next.Game with { LeftButton = target } : next.Game with { RightButton = target };
        Save(next, "game_button_changed");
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
        var left = sender == PickLeftButton;
        var button = left || sender == PickRightButton;
        var game = _settings.Game;
        var target = left ? game.LeftButton : game.RightButton;
        var entry = button ? new KeyboardMappingEntry
        {
            X = target?.X ?? .5,
            Y = target?.Y ?? .5,
            DeviceCoordinates = true,
            PickLabel = LocalizationService.Get(left ? "GameLeftButton" : "GameRightButton")
        } : new KeyboardMappingEntry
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
            if (button)
            {
                var (deviceX, deviceY) = result.DeviceCoordinates ? (result.X, result.Y) : surface.ToDevice(result.X, result.Y);
                SetGameButton(left, new GameButtonTarget(deviceX, deviceY));
                return;
            }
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
    private void Edit(KeyboardMappingEntry? entry)
    {
        if (_editor is not null) { _editor.Activate(); return; }
        var editor = new KeyboardMappingEditorWindow(entry, _settings.Mappings, _conflict,
            _beginCapture, _endCapture, (edited, replacedId) =>
            {
                var next = _settings.Clone();
                next.Mappings.RemoveAll(m => m.Id == edited.Id || m.Id == replacedId);
                next.Mappings.Add(edited);
                return Save(next, _settings.Mappings.Any(m => m.Id == edited.Id) ? "mapping_edited" : "mapping_created");
            }, BeginPick, _cancelPick, _previewSurface) { Owner = this };
        _editor = editor;
        editor.Closed += (_, _) => { _editor = null; _endCapture(); _cancelPick?.Invoke(); };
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
