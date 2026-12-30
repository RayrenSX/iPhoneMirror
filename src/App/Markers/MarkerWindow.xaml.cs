using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using IPhoneMirror.App.Windows;
using IPhoneMirror.UI.Controls;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerWindow : RoundedWindow
{
    private readonly Func<List<WindowChoice>> _surfaces;
    private readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _scan = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly OverlayWindow _overlay;
    private PracticeWindow? _practice;
    private WindowChoice? _target;
    private string? _device;
    private bool _independent, _syncingTargets, _closing, _editing, _syncingSelection;
    private List<WindowChoice> _choices = [];

    internal MarkerWindow(string directory, Func<List<WindowChoice>> surfaces, Func<WindowChoice, ScreenClientRect?> bounds)
    {
        _store = new ProfileStore(directory);
        _surfaces = surfaces;
        InitializeComponent();
        _overlay = new OverlayWindow
        {
            BoundsProvider = t => _practice is null ? bounds(t) :
                t.Handle == _practice.Handle ? WindowInterop.Bounds(t, 1600, 900) : null
        };
        _overlay.HideRequested += () => { ShowBox.IsChecked = false; UpdateOverlay(); };
        _overlay.SelectionChanged += SyncSelection;
        _overlay.MarkersChanged += MarkersChanged;
        _overlay.MarkerDeleted += () => SetStatus(L.Get("MarkerDeleted"));
        _overlay.EditMarkerRequested += OpenEditor;
        MarkerList.PreviewMouseWheel += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject el && ItemsControl.ContainerFromElement(MarkerList, el) is ListBoxItem { IsSelected: true })
                e.Handled = _overlay.ResizeSelected(e.Delta);
        };
        MarkerTypeBox.SelectionChanged += (_, _) =>
        {
            if (MarkerTypeBox.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<MarkerType>(tag, out var kind))
                _overlay.NewMarkerType = kind;
        };

        PreviewKeyDown += HandleEditKey;
        _overlay.PreviewKeyDown += HandleEditKey;
        _scan.Tick += (_, _) => { if (_practice == null && !_editing && !TargetWindowBox.IsDropDownOpen) Scan(); };
        _follow.Tick += (_, _) => FollowTarget();
        Closing += OnClosingEditor;
        Loaded += (_, _) => { _follow.Start(); _scan.Start(); };
        L.RefreshWhenLanguageChanges(this, () =>
        {
            RefreshShortcutHelp();
            UpdateList();
            SetStatus(L.RefreshText(StatusText.Text));
            ShowError(L.RefreshText(SaveError.Text));
            Scan(true);
        });
        LoadProfiles();
    }

    internal void OpenFor(string? device, bool independent)
    {
        if (!_editing)
        {
            if (_device != device) MarkingModeSwitch.IsChecked = false;
            _device = device;
            _independent = independent;
            if (_practice != null) _practice.Close();
            Scan(true);
        }
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        (_editor as Window ?? _rename as Window ?? this).Activate();
    }

    private void ClosePanel(object sender, RoutedEventArgs e) => Close();

    private void OnClosingEditor(object? sender, CancelEventArgs e)
    {
        _rename?.Close();
        _editor?.Close();
        _overlay.FinishGesture();
        if (_dirty && !SaveLocal() && Application.Current is not App { IsSystemSessionEnding: true } &&
            !AppPromptWindow.ConfirmDestructive(L.Get("MarkerUnsaved"), L.Get("MarkerCloseWarning"), L.Get("MarkerDiscard"), this))
        {
            e.Cancel = true;
            return;
        }
        _closing = true;
        _follow.Stop();
        _scan.Stop();
        _flush.Stop();
        _overlay.Detach();
        _overlay.Close();
        _practice?.Close();
    }

    // Only the user's explicit selection can change devices. Recreated windows
    // and alternate surfaces may follow the same phone, never a matching title.
    internal static WindowChoice? ChooseTarget(List<WindowChoice> choices, string? device, bool independent)
    {
        if (device == null) return choices.Count == 1 ? choices[0] : null;
        var matches = choices.Where(t => StringComparer.OrdinalIgnoreCase.Equals(t.Device, device)).ToArray();
        return matches.FirstOrDefault(t => t.Independent == independent) ?? matches.FirstOrDefault();
    }

    private void Scan(bool force = false)
    {
        if (_closing) return;
        if (_practice != null)
        {
            _target = new(_practice.Handle, _practice.Handle, "", 0, L.Get("MarkerPractice"));
            TargetWindowBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            var choices = _surfaces();
            if (!force && _choices.SequenceEqual(choices)) return;
            _choices = choices;
            _target = ChooseTarget(choices, _device, _independent);
            _device ??= _target?.Device;
            _syncingTargets = true;
            try
            {
                TargetWindowBox.ItemsSource = choices;
                TargetWindowBox.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                TargetWindowBox.SelectedItem = _target;
            }
            finally { _syncingTargets = false; }
        }
        PracticeButton.SetResourceReference(ContentControl.ContentProperty, _practice == null ? "MarkerPractice" : "MarkerReturn");
        UpdateOverlay();
    }

    private void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTargets || TargetWindowBox.SelectedItem is not WindowChoice item) return;
        if (_device != item.Device) MarkingModeSwitch.IsChecked = false;
        _target = item;
        _device = item.Device;
        _independent = item.Independent;
        UpdateOverlay();
    }

    private void TogglePractice(object sender, RoutedEventArgs e)
    {
        if (_practice != null) { _practice.Close(); return; }
        MarkingModeSwitch.IsChecked = false;
        _practice = new PracticeWindow();
        _practice.Closed += (_, _) =>
        {
            _practice = null;
            if (_closing) return;
            _target = null;
            MarkingModeSwitch.IsChecked = false;
            Scan(true);
        };
        _practice.Show();
        ShowBox.IsChecked = true;
        Scan(true);
        Activate();
    }

    private void ToggleVisible(object sender, RoutedEventArgs e) => UpdateOverlay();
    private void AddMarker(object sender, RoutedEventArgs e) => _overlay.AddAtCenter();

    private void UpdateOverlay()
    {
        if (_target == null || ShowBox.IsChecked != true) _overlay.Detach();
        else _overlay.SetTarget(_target);
        FollowTarget();
    }

    private void FollowTarget()
    {
        if (_closing) return;
        var visible = _target != null && ShowBox.IsChecked == true && _overlay.SyncTargetBounds();
        AddButton.IsEnabled = visible && !_library.Locked;
        _editor?.FollowCanvas(_overlay.CurrentBounds);
        var text = _target == null ? L.Get(_choices.Count == 0 ? "MarkerWaiting" : "MarkerChoose") :
            ShowBox.IsChecked != true ? L.Get("MarkerHidden") :
            visible && _overlay.CurrentBounds is { } area ? $"{_target.Title}   {area.Width} × {area.Height}" :
            L.Get("MarkerPaused");
        if (SurfaceText.Text != text) SurfaceText.Text = text;
        if (_target == null || !visible) return;
        if (Topmost && !_editing && IsEnabled && IsVisible && WindowState != WindowState.Minimized)
            WindowInterop.KeepAbove(new WindowInteropHelper(this).Handle, _target.Root);
        if ((_editor as Window ?? _rename) is { IsVisible: true } dialog)
            WindowInterop.KeepAbove(new WindowInteropHelper(dialog).Handle, _target.Root);
    }

    private void SyncSelection(string? id)
    {
        _syncingSelection = true;
        try
        {
            MarkerList.SelectedValue = id;
            if (MarkerList.SelectedItem is { } item) MarkerList.ScrollIntoView(item);
        }
        finally { _syncingSelection = false; }
    }
    private void UpdateList()
    {
        _syncingSelection = true;
        try
        {
            EmptyLabel.Visibility = _overlay.Markers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MarkerList.SelectedValuePath = nameof(MarkerListRow.Id);
            MarkerList.ItemsSource = _overlay.Markers.Select((m, i) =>
            {
                string shape = m.Type switch { MarkerType.CIRCLE => L.Get("MarkerCircle"), MarkerType.RECT => L.Get("MarkerRect"), _ => L.Get("MarkerStick") };
                string label = string.IsNullOrWhiteSpace(m.Label) ? L.Get("MarkerDefault") : m.Label;
                return new MarkerListRow(m.Id, $"{i + 1:00}    {shape}    {label}", m.Opacity);
            }).ToList();
        }
        finally { _syncingSelection = false; }
        SyncSelection(_overlay.SelectedMarkerId);
    }
    private void MarkerList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingSelection && MarkerList.SelectedItem is MarkerListRow row) _overlay.SelectMarker(row.Id);
    }
    private void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(MarkerList, source) is ListBoxItem)
            EditSelected_OnClick(sender, e);
    }
    private void EditSelected_OnClick(object sender, RoutedEventArgs e)
    {
        var marker = _overlay.Markers.FirstOrDefault(m => m.Id == _overlay.SelectedMarkerId);
        if (marker != null) OpenEditor(marker); else SetStatus(L.Get("MarkerSelect"));
    }
    private MarkerEditorWindow? _editor;
    private void OpenEditor(Marker marker)
    {
        if (_editing || _closing || _library.Locked) return;
        var area = _overlay.CurrentBounds;
        // Preview writes are debounced on disk; the untouched overlay is the undo/cancel baseline.
        bool changed = false;
        void Preview(Marker draft)
        {
            _overlay.SetPreview(draft);
            if (_editor == null || _closing) return;
            int index = _profile.Markers.FindIndex(m => m.Id == draft.Id);
            if (index < 0) return;
            _profile.Markers[index] = draft.Copy().Sanitize();
            changed = true; _dirty = true; _flush.Stop(); _flush.Start();
        }
        var dialog = new MarkerEditorWindow(marker, area?.Width ?? Math.Max(_profile.ReferenceWidthPx, 1),
            area?.Height ?? Math.Max(_profile.ReferenceHeightPx, 1), Preview);
        _editing = true; _editor = dialog;
        var panel = (FrameworkElement)Content;
        panel.IsEnabled = false;
        _overlay.DraftMoved += dialog.MoveDraft;
        dialog.FollowCanvas(area);
        dialog.Topmost = Topmost || area != null;
        if (WindowState != WindowState.Minimized) dialog.Owner = this;
        if (area is { } r)
        {
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            void Position() => WindowInterop.PlaceEditor(new WindowInteropHelper(dialog).Handle, r, marker);
            dialog.Loaded += (_, _) => Position();
            dialog.ContentRendered += (_, _) => Position();
        }
        else if (dialog.Owner == null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        void Finish()
        {
            if (_editor != dialog) return;
            _overlay.DraftMoved -= dialog.MoveDraft;
            _overlay.SetPreview(null); _overlay.SetPassThrough(_library.Locked);
            _editing = false; _editor = null; panel.IsEnabled = true;
            if (dialog.DeleteRequested) _overlay.DeleteSelected();
            else if (dialog.EditedMarker is { } edited &&
                System.Text.Json.JsonSerializer.Serialize(edited) != System.Text.Json.JsonSerializer.Serialize(marker))
            {
                _overlay.ReplaceMarker(edited);
                if (!_dirty) SetStatus(L.Get("MarkerSaved"));
            }
            else if (changed)
            {
                // Explicit cancellation also restores a draft that already reached disk.
                _profile.Markers = _overlay.Markers.Select(x => x.Copy()).ToList();
                if (SaveLocal()) SetStatus(L.Get("MarkerCancelled"));
            }
        }
        dialog.Closed += (_, _) => Finish();
        // A modal WPF dialog would also disable the separate overlay HWND.
        try { dialog.Show(); } catch { Finish(); throw; }
    }
    private void DeleteSelected_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_overlay.DeleteSelected()) SetStatus(L.Get("MarkerSelect"));
    }
    private void Undo_OnClick(object sender, RoutedEventArgs e) => _overlay.Undo();
    private void SetStatus(string text) => StatusText.Text = text;
}
