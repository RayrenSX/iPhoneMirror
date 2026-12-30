using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using IPhoneMirror.App.Windows;
using IPhoneMirror.App.Services;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerPanel : UserControl
{
    private readonly KeyboardMappingWindow _host;
    internal bool IsEditingMarkers => !_suspended && (!_library.Locked || _editing || _deadline != 0);
    private readonly Func<List<WindowChoice>> _surfaces;
    private readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _scan = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly MappingCanvas _overlay;
    private readonly CanvasWindow _live = new();
    private readonly Func<WindowChoice, ScreenClientRect?> _bounds;
    private Grid? _inline;
    private bool _suspended = true;
    private bool Inline => _host.IsDocked && _target == null && _choices.Count == 0 && _host.CanPractice?.Invoke() == true;
    private PracticeWindow? _practice;
    private WindowChoice? _target;
    private string? _device;
    private bool _independent, _syncingTargets, _closing, _editing, _syncingSelection;
    private List<WindowChoice> _choices = [];

    internal MarkerPanel(KeyboardMappingWindow host, Func<List<WindowChoice>> surfaces, Func<WindowChoice, ScreenClientRect?> bounds)
    {
        _host = host;
        _surfaces = surfaces;
        InitializeComponent();
        _bounds = bounds;
        _overlay = new MappingCanvas { SwipeEnd = SwipeEnd };
        _overlay.Placed += Place;
        _overlay.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (_pick == null && _deadline == 0) return;
            CancelBinding();
            FinishPick();
            e.Handled = true;
        };
        _overlay.PreviewKeyDown += (_, e) =>
        {
            if (_pick == null && _deadline == 0 && !_editing && IsEnabled && e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _host.ShowProfiles(this, e);
                e.Handled = true;
                return;
            }
            if (_pick == null || e.Key != Key.Escape) return;
            e.Handled = true;
            FinishPick();
        };
        host.MappingRoot.PreviewKeyDown += (_, e) =>
        {
            if (_pick == null || e.Key != Key.Escape) return;
            FinishPick();
            e.Handled = true;
        };
        _overlay.CancelRequested += CancelBinding;
        _live.Deactivated += (_, _) => CancelBinding();
        host.DialogOwner.Deactivated += OwnerDeactivated;
        host.MappingRoot.PreviewMouseDown += (_, _) =>
        {
            if (!Pending.IsMouseOver) CancelBinding();
            if (_pick != null && !Pending.IsMouseOver) FinishPick();
        };
        _live.HideRequested += () =>
        {
            if (_editor != null) _editor.Close();
            else if (_shortcutEditor != null) _shortcutEditor.Close();
            else host.Close();
        };
        if (host.IsDocked) FloatingTools.Visibility = PracticeButton.Visibility = Visibility.Collapsed;
        _overlay.SelectionChanged += SyncSelection;
        _overlay.MarkersChanged += MarkersChanged;
        _overlay.MarkerDeleted += () => SetStatus(L.Get("MarkerDeleted"));
        _overlay.EditMarkerRequested += OpenEditor;
        host.StateChanged += (_, _) =>
        {
            if (host.WindowState == WindowState.Minimized && !_closing) SetEditing(false);
        };
        MarkerList.PreviewMouseWheel += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject el && ItemsControl.ContainerFromElement(MarkerList, el) is ListBoxItem { IsSelected: true })
                e.Handled = _overlay.ResizeSelected(e.Delta);
        };
        PreviewKeyDown += HandleEditKey;
        _overlay.PreviewKeyDown += HandleEditKey;
        _scan.Tick += (_, _) => { if (_practice == null && !_editing && !TargetWindowBox.IsDropDownOpen) Scan(); };
        _follow.Tick += (_, _) => FollowTarget();
        host.Closed += (_, _) => ShutDown();
        IsVisibleChanged += (_, _) => { if (IsVisible) Resume(); else Suspend(); };
        IsEnabledChanged += (_, _) => { if (!IsEnabled) CancelBinding(); };
        L.RefreshWhenLanguageChanges(host, () =>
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
        if (_editing)
        {
            (_editor as Window ?? _rename)?.Activate();
            return;
        }
        if (_device != device || _independent != independent) SetEditing(false);
        _device = device;
        _independent = independent;
        _practice?.Close();
        Scan(true);
    }

    internal void Resume()
    {
        if (_closing || !IsVisible || !_suspended) return;
        _suspended = false;
        _follow.Start();
        _scan.Start();
        Scan(true);
    }

    internal void Suspend()
    {
        if (_suspended) return;
        _suspended = true;
        FinishPick();
        CancelBinding();
        _overlay.FinishGesture();
        _follow.Stop();
        _scan.Stop();
        _practice?.Close();
        SetEditing(false);
        if (_dirty) SaveLocal();
    }

    internal bool CanClose()
    {
        CancelBinding();
        _shortcutEditor?.Close();
        _rename?.Close();
        _editor?.Close();
        _overlay.FinishGesture();
        return !_dirty || SaveLocal() || Application.Current is App { IsSystemSessionEnding: true } ||
            AppPromptWindow.ConfirmDestructive(L.Get("MarkerUnsaved"), L.Get("MarkerCloseWarning"), L.Get("MarkerDiscard"), _host.DialogOwner);
    }

    private void OwnerDeactivated(object? sender, EventArgs e) => CancelBinding();

    private void ShutDown()
    {
        _closing = true;
        _host.DialogOwner.Deactivated -= OwnerDeactivated;
        _suspended = true;
        _follow.Stop();
        _scan.Stop();
        _flush.Stop();
        CancelBinding();
        Detach();
        _live.Close();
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
        if (_closing || _suspended) return;
        var prior = _target;
        if (_practice != null)
        {
            _target = new(_practice.Handle, _practice.Handle, "", 0, L.Get("MarkerPractice"));
            TargetWindowBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            var choices = _surfaces();
            if (!force && _choices.SequenceEqual(choices) && Inline == (_inline != null)) return;
            _choices = choices;
            var selected = ChooseTarget(choices, _device, _independent);
            if (prior?.Geometry != selected?.Geometry) _overlay.FinishGesture();
            _target = selected;
            _device ??= _target?.Device;
            _syncingTargets = true;
            try
            {
                TargetWindowBox.ItemsSource = choices;
                TargetWindowBox.Visibility = choices.Count > 1 || (choices.Count == 1 && _target == null) ? Visibility.Visible : Visibility.Collapsed;
                TargetWindowBox.SelectedItem = _target;
            }
            finally { _syncingTargets = false; }
        }
        if (prior?.Geometry != _target?.Geometry)
        {
            FinishPick();
            CancelBinding();
            if (prior != null && prior.Session != _target?.Session && !_library.Locked) SetEditing(false);
            RefreshBindings();
        }
        PracticeButton.SetResourceReference(StyleProperty, _target == null ? "PrimaryButton" : "CompactButton");
        PracticeButton.SetResourceReference(ContentControl.ContentProperty, _practice == null ? "MarkerPractice" : "MarkerReturn");
        SetEditing(_host.IsDocked ? Inline || _target != null : !_library.Locked);
    }

    private void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTargets || TargetWindowBox.SelectedItem is not WindowChoice item) return;
        FinishPick();
        SetEditing(false);
        _target = item;
        RefreshBindings();
        _device = item.Device;
        _independent = item.Independent;
        SetEditing(_host.IsDocked);
    }

    private void TogglePractice(object sender, RoutedEventArgs e)
    {
        if (_practice != null) { _practice.Close(); return; }
        SetEditing(false);
        _practice = new PracticeWindow();
        _practice.Closed += (_, _) =>
        {
            _practice = null;
            if (_closing) return;
            _target = null;
            SetEditing(false);
            Scan(true);
        };
        _practice.Show();
        WindowInterop.PlacePractice(new WindowInteropHelper(_host).Handle, _practice.Handle);
        Scan(true);
        SetEditing(true);
        _host.Activate();
    }

    private void ToggleVisible(object sender, RoutedEventArgs e)
    {
        _profile.ShowMarkers = ShowBox.IsChecked == true;
        _profile.UseMarkerStyles = true;
        if (!_host.IsDocked) SetEditing(false);
        SaveLocal();
    }
    private void ToggleEditing(object sender, RoutedEventArgs e) => SetEditing(_library.Locked);

    private void SetEditing(bool edit)
    {
        if (edit && !_host.IsDocked && ShowBox.IsChecked != true)
        {
            ShowBox.IsChecked = _profile.ShowMarkers = true;
            SaveLocal();
        }
        bool locked = !edit;
        if (_library.Locked != locked)
        {
            _library.Locked = locked;
            if (locked) CancelBinding();
            _overlay.IsEnabled = edit && (IsEnabled || _editing);
            ModeButton.SetResourceReference(ContentControl.ContentProperty, edit ? "MarkerFinish" : "MarkerMode");
            ModeButton.SetResourceReference(StyleProperty, edit ? "PrimaryButton" : "SecondaryButton");
            if (!_host.IsDocked) SetStatus(edit ? L.Get("MarkerEditing") : L.Get("MarkerLocked"));
        }
        UpdateOverlay();
    }

    private void AddGesture(object sender, RoutedEventArgs e) => _host.OnAddClick(sender, e);

    private void AddMarker(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<MarkerType>(tag, out var type)) return;
        SetEditing(true);
        _overlay.NewMarkerType = type;
        _overlay.AddAtCenter();
        MarkerList.Focus();
    }

    private void MinimizeManager(object sender, RoutedEventArgs e)
    {
        SetEditing(false);
        _host.WindowState = WindowState.Minimized;
    }

    private void Detach()
    {
        _overlay.FinishGesture();
        if (_live.IsVisible) _live.Hide();
        _live.Content = null;
        if (_inline == null) return;
        _inline.Children.Remove(_overlay);
        _inline = null;
        _host.PracticeHost!.Child = null;
        _host.PracticeHost.Visibility = Visibility.Collapsed;
    }

    private void UpdateOverlay()
    {
        if (_suspended || _closing) { Detach(); return; }
        if (Inline)
        {
            if (_inline == null)
            {
                Detach();
                var host = _host.PracticeHost!;
                _inline = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                _inline.Children.Add(PracticeWindow.CreateBackdrop());
                _inline.Children.Add(_overlay);
                host.Child = _inline;
                host.Visibility = Visibility.Visible;
            }
        }
        else
        {
            if (_inline != null) Detach();
            _live.Content = _overlay;
        }
        FollowTarget();
    }

    private void FollowTarget()
    {
        if (_closing || _suspended) return;
        if (_inline != null)
        {
            var host = _host.PracticeHost!;
            if (!Inline) { CancelBinding(); Detach(); Scan(true); return; }
            _inline.Width = Math.Min(host.ActualWidth, host.ActualHeight * 16 / 9);
            _inline.Height = _inline.Width * 9 / 16;
        }
        else
        {
            ScreenClientRect? area = _target == null ? null :
                _practice == null ? _bounds(_target) : WindowInterop.Bounds(_target, 1600, 900);
            if (_target != null && area is { } bounds && (ShowBox.IsChecked == true || !_library.Locked))
                _live.Follow(_target, bounds, _library.Locked && !_editing);
            else if (_live.IsVisible) _live.Hide();
        }
        var visible = _overlay.CurrentBounds != null;
        if (!visible || _pick != null && _pick.Surface != Surface) FinishPick();
        if (Environment.TickCount64 > _deadline || !visible && _target != null) CancelBinding();
        ShapeButtons.IsEnabled = visible || !_host.IsDocked && _target != null && ShowBox.IsChecked != true;
        ModeButton.IsEnabled = ShapeButtons.IsEnabled || !_library.Locked;
        _editor?.FollowCanvas(_overlay.CurrentBounds);
        var text = _inline != null ? "" : _target == null ? L.Get(_choices.Count == 0 ? "MarkerWaiting" : "MarkerChoose") :
            _library.Locked && ShowBox.IsChecked != true ? L.Get("MarkerHidden") :
            visible ? (_host.IsDocked ? "" : _target.Title) : L.Get("MarkerPaused");
        if (SurfaceText.Text != text) SurfaceText.Text = text;
        if (_target == null || !visible) return;
        if (_host.Topmost && !_editing && IsEnabled && IsVisible && _host.WindowState != WindowState.Minimized)
            WindowInterop.KeepAbove(new WindowInteropHelper(_host).Handle, _target.Root);
        if ((_editor as Window ?? _rename) is { IsVisible: true } dialog)
            WindowInterop.KeepAbove(new WindowInteropHelper(dialog).Handle, _target.Root);
    }

    private void SyncSelection(string? id)
    {
        _syncingSelection = true;
        try
        {
            MarkerList.SelectedValue = id;
            var selected = _overlay.Markers.FirstOrDefault(m => m.Id == id);
            EditSelectedButton.IsEnabled = selected != null;
            EditSelectedButton.SetResourceReference(ContentControl.ContentProperty, selected?.Linked == true ? "MarkerAppearance" : "MarkerEdit");
            SelectionActions.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
            DeleteSelectedButton.Visibility = selected?.GameTarget == null ? Visibility.Visible : Visibility.Collapsed;
            QuickBindButton.Visibility = _host.IsDocked && selected?.GameTarget == null ? Visibility.Visible : Visibility.Collapsed;
            QuickBindButton.SetResourceReference(ContentControl.ContentProperty, selected?.Linked == true ? "MappingRekey" : "MappingBind");
            RenameMarkerButton.Visibility =
                !_host.IsDocked && selected is { Linked: false } ? Visibility.Visible : Visibility.Collapsed;
            BindButton.Visibility = selected?.BindingId != null || !_host.IsDocked && selected is { Linked: false } ? Visibility.Visible : Visibility.Collapsed;

            BindButton.SetResourceReference(ContentControl.ContentProperty, selected?.BindingId != null ? "MappingEditBinding" : "MappingBind");
            UndoButton.IsEnabled = _overlay.CanUndo;
            if (MarkerList.SelectedItem is { } item) MarkerList.ScrollIntoView(item);
        }
        finally { _syncingSelection = false; }
    }
    private void UpdateList()
    {
        _syncingSelection = true;
        try
        {
            bool empty = _overlay.Markers.Count == 0;
            ListTitle.Text = $"{L.Get("MappingListTitle")}  ·  {_overlay.Markers.Count}";
            ListHeader.Visibility = !empty || _overlay.CanUndo ? Visibility.Visible : Visibility.Collapsed;
            MarkerList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            MarkerList.SelectedValuePath = nameof(MarkerListRow.Id);
            MarkerList.ItemsSource = _overlay.Markers.Select((m, i) =>
            {
                string shape = m.Type switch { MarkerType.CIRCLE => L.Get("MarkerCircle"), MarkerType.RECT => L.Get("MarkerRect"), _ => L.Get("MarkerStick") };
                string label = string.IsNullOrWhiteSpace(m.Label) ? L.Get("MarkerDefault") : m.Label;
                var entry = _host.CurrentMapping.Mappings.FirstOrDefault(b => b.Id == m.BindingId);
                var binding = entry == null ? null : new KeyboardMappingRow(entry);
                return new MarkerListRow(m.Id, label, binding?.ActionText ?? (m.Linked ? L.Get("GameControl") : shape), binding);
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
    internal void SelectBinding(Guid binding)
    {
        if (_overlay.Markers.FirstOrDefault(m => m.BindingId == binding) is not { } item) return;
        _overlay.SelectMarker(item.Id);
        if (_target != null) SetEditing(true);
        MarkerList.Focus();
    }

    private void BindSelected(object sender, RoutedEventArgs e)
    {
        if (_editing || _overlay.Markers.FirstOrDefault(m => m.Id == _overlay.SelectedMarkerId) is not { } selected) return;
        if (!_host.IsDocked) SetEditing(false);
        if (_dirty && !SaveLocal()) return;
        _host.BindMarker(_profile.Markers.First(m => m.Id == selected.Id), _target?.Geometry);
    }

    internal bool Covers(MappingPreviewSurface surface) => !_suspended && _target?.Handle == surface.Window && (_overlay.IsVisible || ShowBox.IsChecked != true) &&
        _target.Device == surface.Device && _target.Session == surface.Session;

    private void RenameMarker(object sender, RoutedEventArgs e)
    {
        if (!_editing && _overlay.Markers.FirstOrDefault(m => m.Id == _overlay.SelectedMarkerId) is { Linked: false } marker)
            BeginRename(marker);
    }

    private void EditSelected_OnClick(object sender, RoutedEventArgs e)
    {
        var marker = _overlay.Markers.FirstOrDefault(m => m.Id == _overlay.SelectedMarkerId);
        if (marker != null) OpenEditor(marker); else SetStatus(L.Get("MarkerSelect"));
    }
    private MarkerEditorWindow? _editor;
    private void OpenEditor(Marker marker)
    {
        if (_editing || _closing || _host.HasMappingEditor || !IsEnabled) return;
        var area = _overlay.CurrentBounds;
        // Only standalone labels may be saved as drafts. Bound positions are committed once on finish.
        bool changed = false;
        void Preview(Marker draft)
        {
            _overlay.SetPreview(draft);
            if (_editor == null || _closing || draft.Linked) return;
            int index = _profile.Markers.FindIndex(m => m.Id == draft.Id);
            if (index < 0) return;
            _profile.Markers[index] = draft.Copy().Sanitize();
            changed = true; _dirty = true; _flush.Stop(); _flush.Start();
        }
        var dialog = new MarkerEditorWindow(marker, area?.Width ?? Math.Max(_profile.ReferenceWidthPx, 1),
            area?.Height ?? Math.Max(_profile.ReferenceHeightPx, 1), Preview);
        _editing = true; _editor = dialog;
        var panel = _host.MappingRoot;
        panel.IsEnabled = false;
        _overlay.DraftMoved += dialog.MoveDraft;
        if (_library.Locked && area != null) _overlay.IsEnabled = true;
        dialog.FollowCanvas(area);
        dialog.Topmost = _host.Topmost || area != null;
        if (_host.WindowState != WindowState.Minimized) dialog.Owner = _host.DialogOwner;
        if (!_host.IsDocked && area is { } r)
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
            _overlay.SetPreview(null); _overlay.IsEnabled = !_library.Locked;
            _editing = false; _editor = null; panel.IsEnabled = true;
            if (dialog.DeleteRequested) _overlay.DeleteSelected();
            else if (dialog.EditedMarker is { } edited &&
                System.Text.Json.JsonSerializer.Serialize(edited) != System.Text.Json.JsonSerializer.Serialize(marker))
            {
                _overlay.ReplaceMarker(edited);
                if (!_dirty && _overlay.Markers.Any(m => m.Id == edited.Id &&
                    System.Text.Json.JsonSerializer.Serialize(m) == System.Text.Json.JsonSerializer.Serialize(edited)))
                    SetStatus(L.Get("MarkerSaved"));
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
        try { _host.ShowDetail(dialog); } catch { Finish(); throw; }
    }
    private void DeleteSelected_OnClick(object sender, RoutedEventArgs e)
    {
        if (MarkerList.SelectedItem is MarkerListRow { Binding: { } row })
            _host.DeleteBinding(row);
        else if (!_overlay.DeleteSelected()) SetStatus(L.Get("MarkerSelect"));
    }
    private void Undo_OnClick(object sender, RoutedEventArgs e) => _overlay.Undo();
    private void SetStatus(string text) => StatusText.Text = text;
}
