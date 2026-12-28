using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

internal partial class OcrWorkflowWindow
{
    private readonly WorkflowLibrary? _library;
    private readonly Func<WorkflowDevice[]> _devices;
    private readonly Func<string?, WorkflowSource?> _resolveDevice;
    private readonly Action<SavedWorkflow>? _save;
    private readonly Action<Guid>? _delete;
    private readonly Func<string?, CancellationToken, Task<WorkflowInstalledApp[]>>? _listApps;
    private readonly List<string> _targets = [];
    private SavedWorkflow[] _saved = [];
    // Keep the revision we opened even when the menu or runner reloads
    // the shared library. Another editor may have saved or deleted it.
    private SavedWorkflow? _original;
    private Guid? _profile => _original?.Id;
    private bool NeedsDeviceCopy => _original != null && RequiresCopy(_original);
    private bool RequiresCopy(SavedWorkflow saved) => _fixedDevice != null &&
        (saved.Targets.Length != 1 || !string.Equals(saved.Targets[0], _fixedDevice, StringComparison.OrdinalIgnoreCase));

    private bool CanUpdate(SavedWorkflow original)
    {
        if (_library == null || original.SameRevision(_library.Load().FirstOrDefault(s => s.Id == original.Id))) return true;
        LoadLibrary();
        UpdateLibraryUi();
        Report(L("FlowLibraryChanged"), true);
        return false;
    }
    private int? _picking;
    internal bool HasHotkeyFocus => Hotkey.IsKeyboardFocusWithin && IsActive;
    internal bool IsEditingHotkey => HasHotkeyFocus || !IsEnabled;
    internal event Action<bool>? ShortcutEntryFocusChanged;

    private string StepLabel(WorkflowStep step)
    {
        if (step.Action != WorkflowAction.Call) return L(WorkflowStep.LabelKey(step.Action));
        var called = _saved.FirstOrDefault(profile => profile.Id.ToString() == step.Value);
        return called is null ? L("FlowCallMissing") : LocalizationService.Format("FlowCallLabel", called.Name);
    }

    private void LoadLibrary()
    {
        try { _saved = _library?.Load() ?? []; _loadFailed = false; }
        catch (Exception error)
        {
            _saved = [];
            _loadFailed = true;
            DiagnosticLogger.Exception("workflow", "library_load_failed", error);
            Report(L("FlowLibraryError"), true);
        }
    }

    private void UpdateLibraryUi()
    {
        UpdateProfileLabel();
        SaveAsButton.Visibility = !_inLibrary && !NeedsDeviceCopy && _original != null ? Visibility.Visible : Visibility.Collapsed;
        if (_inLibrary)
        {
            PopulateLibrary();
            return;
        }
        HotkeyPanel.Visibility = HotkeyLabel.Visibility = NeedsDeviceCopy ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.SetResourceReference(ContentProperty, NeedsDeviceCopy ? "FlowSaveAs" : "FlowSave");
        var devices = _devices();
        if (_fixedDevice != null)
        {
            var name = devices.FirstOrDefault(d => d.Id == _fixedDevice)?.Name ?? _fixedDevice;
            TargetLabel.Text = name;
            TargetsButton.ToolTip = name;
            Title = $"{L("FlowTitle")} · {name}";
            return;
        }
        var names = _targets.Select(id => devices.FirstOrDefault(d =>
            string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ??
            LocalizationService.Format("FlowDisconnectedTarget", id)).ToArray();
        TargetLabel.Text = names.Length switch
        {
            0 => L("FlowCurrentDevice") + " ▾",
            1 => names[0] + " ▾",
            _ => LocalizationService.Format("FlowSelectedDevices", names.Length),
        };
        TargetsButton.ToolTip = string.Join(Environment.NewLine, names.Append(L("FlowTargetsHint")));
    }

    private void UpdateProfileLabel()
    {
        var title = _original?.Name ?? L("FlowUntitled");
        var changed = HasChanges();
        ProfileLabel.Text = changed ? $"{L("FlowUnsaved")} · {title}" : title;
        ProfileLabel.ToolTip = ProfileLabel.Text;
    }

    private static ContextMenu MakeMenu(FrameworkElement anchor) => new()
    {
        PlacementTarget = anchor, Placement = PlacementMode.Bottom, MaxHeight = Math.Max(180, SystemParameters.WorkArea.Height / 2)
    };

    private static MenuItem MenuEntry(string title, Action? select = null)
    {
        var item = new MenuItem { Header = title };
        if (select != null) item.Click += (_, _) => select();
        return item;
    }

    private void HotkeyFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        ShortcutEntryFocusChanged?.Invoke(HasHotkeyFocus);
        if (HasHotkeyFocus)
        {
            Hotkey.SelectAll();
            Report(L("FlowHotkeyHint"));
        }
        else if (_cancel == null) UpdateActions(true);
    }

    private void CaptureHotkey(object sender, KeyEventArgs e)
    {
        var key = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, _ => e.Key };
        var shortcut = FormatHotkeyPress(key, Keyboard.Modifiers);
        if (shortcut is null) return;
        e.Handled = true;
        Hotkey.Text = shortcut;
        Hotkey.SelectAll();
        UpdateActions(true);
    }

    internal static string? FormatHotkeyPress(Key key, ModifierKeys mods)
    {
        // Keep keyboard editing commands available for manually entered values.
        if (mods == ModifierKeys.Control && key is Key.A or Key.C or Key.V or Key.X or Key.Z) return null;
        var keys = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) keys.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) keys.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) keys.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) keys.Add("Win");
        var name = key is >= Key.D0 and <= Key.D9 ? ((int)key - (int)Key.D0).ToString(CultureInfo.InvariantCulture) : key.ToString();
        keys.Add(name);
        var shortcut = string.Join('+', keys);
        return WorkflowStep.ParseKeys(shortcut, true) is null ? null : shortcut;
    }

    private bool HasChanges()
    {
        var current = _original;
        if (current is null) return Steps.Items.Count > 0 || _area != Full || Seconds.Text != "15" ||
            !string.IsNullOrWhiteSpace(Hotkey.Text) || _targets.Count > 0;
        return !Entries.Select(Normalize).SequenceEqual(EditableSteps(current.Plan, current.ConfirmTaps).Select(Normalize)) ||
            !int.TryParse(Seconds.Text, out var timeout) || timeout != current.Plan.Timeout ||
            _area != new Rect(current.Plan.X, current.Plan.Y, current.Plan.Width, current.Plan.Height) ||
            Hotkey.Text.Trim() != current.Hotkey || !_targets.SequenceEqual(current.Targets);
    }

    private bool ReplaceDraft() => !HasChanges() ||
        AppPromptWindow.ConfirmDestructive(L("FlowTitle"), L("FlowReplaceDraft"), L("FlowReplace"), this);

    private void UseDraft(WorkflowPlan? plan, SavedWorkflow? saved)
    {
        var opening = _inLibrary;
        SetPage(false);
        StepScroll.ScrollToTop();
        var previousTarget = _targets.FirstOrDefault();
        _original = saved;
        Forever.IsChecked = false;
        Rounds.Text = Gap.Text = "1";
        _targets.Clear();
        _targets.AddRange(saved?.Targets ?? []);
        Hotkey.Text = saved?.Hotkey ?? "";
        Seconds.Text = (plan?.Timeout ?? 15).ToString(CultureInfo.InvariantCulture);
        _area = plan is null ? Full : new(plan.X, plan.Y, plan.Width, plan.Height);
        DrawRange();
        SetSteps(plan is null ? [] : EditableSteps(plan, saved?.ConfirmTaps == true));
        UpdateLibraryUi();
        if (opening && IsLoaded) _refresh = RefreshAsync();
        else RefreshTarget(previousTarget);
    }

    private void RefreshTarget(string? previous)
    {
        if (_fixedDevice == null && IsLoaded && !_closed && _cancel == null && (previous != _targets.FirstOrDefault() || _source == null && _targets.Count > 0))
            _refresh = RefreshAsync();
    }

    private static WorkflowStep[] EditableSteps(WorkflowPlan plan, bool legacyConfirmTaps) =>
        legacyConfirmTaps ? plan.Steps.Select(step => step.Action == WorkflowAction.Text ?
            step with { Action = WorkflowAction.TextTap } : step).ToArray() : plan.Steps;

    private void SaveCurrent(object sender, RoutedEventArgs e) => SaveProfile(NeedsDeviceCopy);

    private void SaveCopy(object sender, RoutedEventArgs e) => SaveProfile(true);

    private void SaveProfile(bool copy)
    {
        if (_save == null || _cancel != null) return;
        try
        {
            var plan = Read();
            var current = _original;
            if (!copy && current != null && !CanUpdate(current)) return;
            var name = !copy && current is not null ? current.Name : TextInputWindow.Show(this, copy ? "FlowSaveAs" : "FlowSave", "FlowName", "");
            if (name is null) return;
            var hotkey = copy ? "" : Hotkey.Text.Trim();
            if (hotkey.Length != 0 && WorkflowStep.ParseKeys(hotkey, true) is null)
                throw new InvalidOperationException(L("FlowHotkeyHint"));
            // A new shortcut saved from a mirror belongs to that device. Editing
            // an existing library entry preserves its global target selection.
            string[] targets = _fixedDevice != null && (copy || current == null) ? [_fixedDevice] : [.. _targets];
            var profile = new SavedWorkflow(!copy && current is not null ? current.Id : Guid.NewGuid(), name,
                plan, false, hotkey, targets);
            if (!profile.Valid) throw new InvalidOperationException(L("FlowName"));
            _save(profile);
            _original = profile;
            _revealSaved = profile.Id;
            _targets.Clear();
            _targets.AddRange(targets);
            Hotkey.Text = hotkey;
            LoadLibrary();
            UpdateLibraryUi();
            Report(LocalizationService.Format("FlowLibrarySaved", name));
        }
        catch (Exception error) { Report(LocalizationService.ErrorMessage(error, "FlowLibraryError"), true); }
    }

    private void RenameSaved(SavedWorkflow profile)
    {
        if (_save == null) return;
        var name = TextInputWindow.Show(this, "FlowRenameSaved", "FlowName", profile.Name);
        if (name is null || string.Equals(name, profile.Name, StringComparison.Ordinal)) return;
        try
        {
            var renamed = profile with { Name = name };
            if (!renamed.Valid) throw new InvalidOperationException(L("FlowName"));
            if (!CanUpdate(profile)) return;
            _save(renamed);
            if (profile.SameRevision(_original)) _original = renamed;
            LoadLibrary();
            UpdateLibraryUi();
            RevealSaved(renamed.Id);
            Report(LocalizationService.Format("FlowLibrarySaved", name));
        }
        catch (Exception error) { Report(LocalizationService.ErrorMessage(error, "FlowLibraryError"), true); }
    }

    private void DeleteSaved(SavedWorkflow profile)
    {
        if (_delete == null || !AppPromptWindow.ConfirmDestructive(L("FlowDeleteSaved"),
            LocalizationService.Format("FlowDeletePrompt", profile.Name), L("MappingDelete"), this)) return;
        try
        {
            if (!CanUpdate(profile)) return;
            _delete(profile.Id);
            if (_profile == profile.Id)
            {
                if (!HasChanges()) ResetDraft();
                else _original = null;
            }
            LoadLibrary();
            UpdateLibraryUi();
            Report(LocalizationService.Format("FlowDeleted", profile.Name));
        }
        catch (Exception error) { Report(LocalizationService.ErrorMessage(error, "FlowLibraryError"), true); }
    }

    private void ShowTargets(object sender, RoutedEventArgs e)
    {
        var menu = MakeMenu(TargetsButton);
        var previous = _targets.FirstOrDefault();
        menu.Closed += (_, _) => RefreshTarget(previous);
        var automatic = MenuEntry(L("FlowCurrentDevice"), () =>
        {
            _targets.Clear();
            UpdateLibraryUi();
            ClearResult();
            menu.IsOpen = false;
        });
        automatic.StaysOpenOnClick = true;
        automatic.IsCheckable = true;
        automatic.IsChecked = _targets.Count == 0;
        menu.Items.Add(automatic);
        var available = _devices();
        foreach (var device in available.Concat(_targets.Where(id => !available.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)))
            .Select(id => new WorkflowDevice(id, LocalizationService.Format("FlowDisconnectedTarget", id)))))
        {
            var item = MenuEntry(device.Name);
            item.IsCheckable = true;
            item.IsChecked = _targets.Contains(device.Id, StringComparer.OrdinalIgnoreCase);
            item.StaysOpenOnClick = true;
            item.Click += (_, _) =>
            {
                if (!item.IsChecked) _targets.RemoveAll(id => string.Equals(id, device.Id, StringComparison.OrdinalIgnoreCase));
                else if (_targets.Count < 32) _targets.Add(device.Id);
                else item.IsChecked = false;
                automatic.IsChecked = _targets.Count == 0;
                UpdateLibraryUi();
                ClearResult();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void ShowActions(object sender, RoutedEventArgs e)
    {
        var menu = MakeMenu(AddActionButton);
        void Group(string key, params WorkflowAction[] actions)
        {
            var group = MenuEntry(L(key));
            foreach (var action in actions)
                group.Items.Add(MenuEntry(L(WorkflowStep.LabelKey(action)), () => AddAction(new(action))));
            menu.Items.Add(group);
        }
        menu.Items.Add(MenuEntry(L("FlowFindAndTap"), () => AddAction(new(WorkflowAction.TextTap))));
        menu.Items.Add(MenuEntry(L("FlowWaitForText"), () => AddAction(new(WorkflowAction.Text))));
        menu.Items.Add(new Separator());
        Group("FlowGroupNavigation", WorkflowAction.SwipeBack, WorkflowAction.Home, WorkflowAction.AppSwitcher,
            WorkflowAction.ControlCenter, WorkflowAction.NotificationCenter, WorkflowAction.Dock, WorkflowAction.Launch, WorkflowAction.CloseApp);
        Group("FlowGroupSystem", WorkflowAction.VolumeUp, WorkflowAction.VolumeDown, WorkflowAction.Mute, WorkflowAction.Siri,
            WorkflowAction.LockScreen, WorkflowAction.Wake, WorkflowAction.Restart, WorkflowAction.Shutdown);
        Group("FlowGroupInput", WorkflowAction.Tap, WorkflowAction.DoubleTap, WorkflowAction.LongPress, WorkflowAction.Swipe,
            WorkflowAction.PinchIn, WorkflowAction.PinchOut, WorkflowAction.Paste, WorkflowAction.Key);
        menu.Items.Add(MenuEntry(L("FlowActionWait"), () => AddAction(new(WorkflowAction.Wait, "1"))));
        LoadLibrary();
        var calls = MenuEntry(L("FlowActionCall"));
        calls.IsEnabled = _saved.Any(item => item.Id != _profile);
        foreach (var profile in _saved.Where(item => item.Id != _profile).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            calls.Items.Add(MenuEntry(profile.Name, () => AddAction(new(WorkflowAction.Call, profile.Id.ToString()))));
        menu.Items.Add(calls);
        menu.IsOpen = true;
    }

    private void AddAction(WorkflowStep action)
    {
        if (_cancel != null || Steps.Items.Count >= 30) return;
        var items = Entries;
        if (action.Action == WorkflowAction.Swipe && action.Value.Length == 0)
            action = new(WorkflowAction.Swipe, SwipePresets[0].Coordinates + ", 300");
        SetSteps([.. items, action], items.Length);
    }

    private async void PickInstalledApp(object sender, RoutedEventArgs e)
    {
        if (_listApps is null || _cancel != null || sender is not Button button) return;
        var index = Index(sender);
        var menu = MakeMenu(button);
        var loading = MenuEntry(L("StatusWaiting"));
        loading.IsEnabled = false;
        menu.Items.Add(loading);
        using var cancellation = new CancellationTokenSource();
        void StopLoading(object sender, RoutedEventArgs args) => cancellation.Cancel();
        menu.Closed += StopLoading;
        menu.IsOpen = true;
        try
        {
            var apps = await _listApps(_fixedDevice ?? _targets.FirstOrDefault(), cancellation.Token);
            if (!menu.IsOpen) return;
            if (button.DataContext is Step { Action: WorkflowAction.Launch })
            {
                // Files may be listed under a different name or omitted. Only prefill its ID.
                const string filesId = "com.apple.DocumentsApp";
                var title = L("DeviceHubPanelFilesTab") + " · Apple";
                if (!apps.Any(app => app.Id == filesId))
                    title = LocalizationService.Format("FlowUnlistedAppFormat", title);
                apps = [new(filesId, title), .. apps.Where(app => app.Id != filesId)];
            }
            menu.Items.Clear();
            foreach (var app in apps)
            {
                var item = MenuEntry(app.Name, () =>
                {
                    if (_cancel != null) return;
                    var items = Entries;
                    items[index] = items[index] with { Value = app.Id };
                    SetSteps(items, index);
                });
                item.ToolTip = app.Id;
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = L("DeviceHubPanelNoResults"), IsEnabled = false });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (menu.IsOpen) menu.IsOpen = false;
            if (!_closed) Report(LocalizationService.ErrorMessage(error, "MappingControlNotReady"), true);
        }
        finally { menu.Closed -= StopLoading; }
    }

    private void PickGesture(object sender, RoutedEventArgs e) => StartPick(Index(sender));

    private void StartPick(int index)
    {
        if (!CanTest) return;
        if (_picking == index) { CancelPick(); return; }
        _picking = index;
        SwipeLine.Clear();
        Hit.Width = 0;
        Report(L(Entries[_picking.Value].Action == WorkflowAction.Swipe ? "FlowPickSwipe" : "FlowPickTap"));
    }

    private void CancelPick()
    {
        _picking = null;
        _anchor = null;
        if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
        SwipeLine.Clear();
        ResetStepHelp();
        UpdateActions(true);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_running || _recording != null))
        {
            Cancel(this, e);
            e.Handled = true;
            return;
        }
        if (_picking != null && e.Key == Key.Escape)
        {
            CancelPick();
            e.Handled = true;
            return;
        }
        if (_cancel == null && !HasHotkeyFocus)
        {
            if (e.Key == Key.Escape && _inLibrary && LibrarySearch.Text.Length > 0)
                ClearSearch(this, e);
            else if ((e.Key == Key.Left || e.SystemKey == Key.Left) && Keyboard.Modifiers == ModifierKeys.Alt &&
                     !_inLibrary && _library != null)
                ShowLibrary(this, e);
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && _inLibrary)
            {
                LibrarySearch.Focus();
                LibrarySearch.SelectAll();
            }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && !_inLibrary && SaveButton.IsEnabled)
                SaveCurrent(this, e);
            else { base.OnPreviewKeyDown(e); return; }
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void ApplyGesturePick(int index, Point start, Point end)
    {
        string Position(Point point) => FormattableString.Invariant(
            $"{100 * Math.Clamp(point.X / _width, 0, 1):0.##}, {100 * Math.Clamp(point.Y / _height, 0, 1):0.##}");
        var items = Entries;
        var gesture = items[index];
        end = ClampToSurface(end);
        if (gesture.Action == WorkflowAction.Swipe && ((end - start).Length < 8 || Position(start) == Position(end)))
        {
            SwipeLine.Clear();
            Report(L("FlowPickSwipe"));
            return;
        }
        var swipe = gesture.Action == WorkflowAction.Swipe;
        var coordinates = swipe ? $"{Position(start)}, {Position(end)}" : Position(start);
        if ((swipe || gesture.Action == WorkflowAction.LongPress || gesture.Pinch) &&
            gesture.Value.Count(c => c is ',' or '，') == (swipe ? 4 : 2) && gesture.Gesture() is { } previous)
            coordinates += $", {previous.DurationMs}";
        items[index] = gesture with { Value = coordinates, Trace = null };
        SetSteps(items, index);
    }
}
