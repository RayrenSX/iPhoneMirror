using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IPhoneMirror.App.Windows;
using IPhoneMirror.App.Services;
using static IPhoneMirror.App.Windows.ProfileLibraryActions;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerPanel
{
    private sealed record PendingBinding(Point Start, KeyboardMappingEntry Draft, Marker? Marker,
        GameProfile Profile, WindowChoice? Target);
    private PendingBinding? _binding;
    private TextBox? _field;
    internal bool IsRecording => _field != null;
    private static readonly MappingPreviewSurface PracticeSurface = new(0, 0, "", 0, 1600, 900, 0, 0, 0, false, false);
    internal MappingPreviewSurface? Surface => _inline != null || _practice != null ? PracticeSurface : _target?.Geometry;
    private MappingPositionPick? _pick;

    private bool _autoGesture;
    private static readonly MappedTouchAction[] Gestures = [MappedTouchAction.Tap, MappedTouchAction.DoubleTap,
        MappedTouchAction.Swipe, MappedTouchAction.LongPress, MappedTouchAction.HoldUntilRelease];

    private void AddPoint(object sender, RoutedEventArgs e) => ChooseGesture(null);

    private void ShowGestureMenu(object sender, RoutedEventArgs e) => OpenActions(GestureMenuButton, null);

    private Marker? SelectRow(object sender)
    {
        if (sender is not FrameworkElement { DataContext: MarkerListRow row }) return null;
        var marker = _profile.Markers.FirstOrDefault(m => m.Id == row.Id);
        if (marker != null) _overlay.SelectMarker(row.Id);
        return marker;
    }

    private void ShowActionMenu(object sender, RoutedEventArgs e)
    {
        if (SelectRow(sender) is not { } marker) return;
        if (marker.GameTarget != null) _host.SetOptions(true);
        else OpenActions((Button)sender, marker);
    }

    private void ShowRowMenu(object sender, RoutedEventArgs e)
    {
        if (SelectRow(sender) is not { } marker) return;
        var button = (Button)sender;
        var menu = MakeMenu(button);
        menu.Items.Add(MenuEntry(L.Get("MarkerAppearance"), () => OpenEditor(marker.Copy())));
        if (button.DataContext is MarkerListRow { Binding: { } row })
            menu.Items.Add(MenuEntry(L.Get(row.Enabled ? "MappingDeactivate" : "MappingActivate"),
                () => _host.ToggleBinding(row, !row.Enabled)));
        if (marker.GameTarget == null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuEntry(L.Get("MappingDelete"), DeleteSelected));
        }
        ShowMenu(button, menu);
    }

    private static void ShowMenu(Button button, ContextMenu menu)
    {
        button.ContextMenu = menu;
        menu.Closed += (_, _) => { if (button.ContextMenu == menu) button.ContextMenu = null; };
        menu.IsOpen = true;
    }

    private void OpenActions(Button button, Marker? marker)
    {
        var menu = MakeMenu(button);
        var entry = _host.CurrentMapping.Mappings.FirstOrDefault(b => b.Id == marker?.BindingId);
        foreach (var action in Gestures)
        {
            var item = MenuEntry(L.Get("MappingAction" + action), () =>
            {
                if (marker == null) ChooseGesture(action);
                else ChangeAction(marker, action);
            });
            item.IsChecked = entry?.Action == action;
            menu.Items.Add(item);
        }
        if (entry != null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuEntry(L.Get("MappingKeepGuide"), () =>
            {
                if (Flush() && _host.KeepGuide(marker!) is { } error) SetStatus(error);
            }));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry(L.Get("MappingMore"), () =>
        {
            if (marker == null) _host.OnAddClick(this, new RoutedEventArgs());
            else EditDetails();
        }));
        ShowMenu(button, menu);
    }

    private void ChangeAction(Marker marker, MappedTouchAction action)
    {
        if (!Flush() || !_profile.Markers.Contains(marker)) return;
        SetStatus("");
        var old = _host.CurrentMapping.Mappings.FirstOrDefault(b => b.Id == marker.BindingId);
        if (old?.Action == action && !old.IsSwipe) return;
        var anchor = new Point(marker.XRatio, marker.YRatio);
        var (x, y) = _target?.Geometry?.ToDevice(anchor.X, anchor.Y) ?? (anchor.X, anchor.Y);
        var draft = (old ?? new KeyboardMappingEntry { X = x, Y = y, DeviceCoordinates = _target?.Geometry != null })
            with { Action = action };
        if (action == MappedTouchAction.Swipe)
        {
            ChooseGesture(action, marker, draft);
            return;
        }
        if (old == null) BeginBinding(anchor, anchor, draft.DurationMs, marker, draft);
        else if (_host.SaveQuick(draft, marker) is { } error) SetStatus(error);
    }

    private void ChooseGesture(MappedTouchAction? action, Marker? existing = null, KeyboardMappingEntry? draft = null)
    {
        FinishPick();
        CancelBinding();
        if (!_host.IsDocked && _target != null) SetEditing(true);
        if (existing == null) _overlay.SelectMarker(null);
        var entry = draft ?? new KeyboardMappingEntry { Action = action ?? MappedTouchAction.Tap };
        if (StartPick(entry, result =>
        {
            _autoGesture = false;
            ClearPrompt();
            if (result == null) return;
            if (existing?.BindingId != null)
            {
                if (_host.SaveQuick(result, existing) is { } issue) SetStatus(issue);
                else SelectBinding(result.Id);
                return;
            }
            var (x, y) = _target?.Geometry?.ToPreview(result.X, result.Y) ?? (result.X, result.Y);
            var (ex, ey) = _target?.Geometry?.ToPreview(result.EndX, result.EndY) ?? (result.EndX, result.EndY);
            BeginBinding(new Point(x, y), new Point(ex, ey), result.DurationMs, existing, result);
        }) is { } error)
        {
            SetStatus(error);
            return;
        }
        _autoGesture = action == null;
        SetStatus("");
        Prompt(action == null ? "MappingPlacePoint" :
            entry.IsSwipe ? "MappingPickDragCompact" : "MappingPickClickCompact");
    }

    private void Prompt(string resource)
    {
        _host.SetOptions(false);
        PendingAction.SetResourceReference(TextBlock.TextProperty, resource);
        NewKeyField.Visibility = _binding != null ? Visibility.Visible : Visibility.Collapsed;
        GuideButton.Visibility = _binding is { Marker: null } ? Visibility.Visible : Visibility.Collapsed;
        GestureChoices.Visibility = Visibility.Collapsed;
        Pending.Visibility = Visibility.Visible;
        Pending.BringIntoView();
    }

    private void ClearPrompt()
    {
        GestureChoices.Visibility = Visibility.Visible;
        Pending.Visibility = Visibility.Collapsed;
        SyncSelection(_overlay.SelectedMarkerId);
    }

    private void KeepGuide(object sender, RoutedEventArgs e)
    {
        if (_binding is not { Marker: null, Start: var point }) return;
        CancelBinding();
        if (_target?.Geometry != null && !_surfaces().Contains(_target) || _inline != null && !Inline) return;
        _overlay.AddGuide(point);
        MarkerList.Focus();
    }

    internal void EnableCanvas(bool enabled) => _overlay.IsEnabled = enabled && !_library.Locked;

    internal string? StartPick(KeyboardMappingEntry entry, Action<KeyboardMappingEntry?> done)
    {
        if (Surface is not { } surface || _overlay.CurrentBounds == null) return L.Get("MappingPickNoPreview");
        CancelBinding();
        _pick = new(entry, surface, done);
        _overlay.Picking = _overlay.IsEnabled = true;
        _overlay.Focus();
        SetStatus(L.Get(entry.IsSwipe ? "MappingPickDrag" : "MappingPickClick"));
        return null;
    }

    internal void FinishPick(KeyboardMappingEntry? result = null)
    {
        if (_pick == null) return;
        var pick = _pick;
        _pick = null;
        _overlay.Picking = false;
        _overlay.FinishGesture();
        EnableCanvas(IsEnabled);
        SetStatus("");
        pick.Completed(result);
    }

    private void Place(Point start, Point end, int ms)
    {
        if (_pick is not { } pick)
        {
            BeginBinding(start, end, ms, null);
            return;
        }
        if (Surface != pick.Surface || _target?.Geometry != null && !_surfaces().Contains(_target))
        {
            FinishPick();
            return;
        }
        var entry = _autoGesture && start != end ? pick.Entry with { Action = MappedTouchAction.Swipe } : pick.Entry;
        var endpoint = KeyboardMappingOverlayWindow.ConstrainEnd(entry.Action, (start.X, start.Y), (end.X, end.Y));
        var distance = Math.Abs(endpoint.X - start.X) + Math.Abs(endpoint.Y - start.Y);
        if (entry.IsSwipe && distance < .005)
        {
            SetStatus(L.Get("MappingDragAgain"));
            return;
        }
        var (x, y) = _target?.Geometry?.ToDevice(start.X, start.Y) ?? (start.X, start.Y);
        var (ex, ey) = _target?.Geometry?.ToDevice(endpoint.X, endpoint.Y) ?? endpoint;
        FinishPick(entry with
        {
            X = x, Y = y, EndX = ex, EndY = ey, DeviceCoordinates = _target?.Geometry != null,
            Distance = entry.IsDirectional ? distance : entry.Distance,
            DurationMs = entry.IsSwipe ? ms : entry.DurationMs
        });
    }

    private void CancelClick(object sender, RoutedEventArgs e) => CancelPlacement();

    internal void CancelPlacement()
    {
        CancelBinding();
        FinishPick();
    }

    private void StopRecording()
    {
        if (_field is not { } field) return;
        _field = null;
        field.ClearValue(TagProperty);
        _host.EndQuickCapture();
    }

    private void CancelBinding()
    {
        if (_binding == null) return;
        _binding = null;
        var focused = _field?.IsKeyboardFocused == true;
        StopRecording();
        // A point can be cancelled and placed again before WPF updates the
        // collapsed field's focus. The next click must start a fresh capture.
        if (focused) Keyboard.ClearFocus();
        ClearPrompt();
        _overlay.ShowPending(null, null);
    }

    private Point? SwipeEnd(Marker marker)
    {
        if (marker.BindingId is not { } id ||
            _host.CurrentMapping.Mappings.FirstOrDefault(b => b.Id == id) is not { IsSwipe: true } entry) return null;
        var (x, y) = entry.EndPoint;
        if (entry.DeviceCoordinates && _target?.Geometry is { } geometry) (x, y) = geometry.ToPreview(x, y);
        return new Point(x, y);
    }

    private void BeginBinding(Point start, Point end, int ms, Marker? marker, KeyboardMappingEntry? gesture = null, bool inline = false)
    {
        CancelBinding();
        if (_editing || _closing || _suspended || !IsEnabled || !Flush()) return;
        var surface = _target;
        var current = _profile;
        var source = _host.CurrentMapping.Mappings.FirstOrDefault(m => m.Id == marker?.BindingId);
        var (x, y) = surface?.Geometry?.ToDevice(start.X, start.Y) ?? (start.X, start.Y);
        var (ex, ey) = surface?.Geometry?.ToDevice(end.X, end.Y) ?? (end.X, end.Y);
        var draft = gesture ?? source ?? new KeyboardMappingEntry
        {
            X = x, Y = y, EndX = ex, EndY = ey, DeviceCoordinates = surface?.Geometry != null,
            Action = start == end ? MappedTouchAction.Tap : MappedTouchAction.Swipe,
            DurationMs = start == end ? 400 : ms
        };
        SetStatus("");
        _binding = new(start, draft, marker, current, surface);
        if (inline) return;
        _overlay.ShowPending(start, draft.IsSwipe && start != end ? end : null);
        Prompt("MappingAction" + draft.Action);
    }

    private void LeaveKeyField(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender != _field) return;
        if (sender == NewKeyField) StopRecording();
        else CancelBinding();
    }

    private void ClickKeyField(object sender, MouseButtonEventArgs e)
    {
        var field = (TextBox)sender;
        if (field.IsKeyboardFocused) StartRecording(field);
        else field.Focus();
        e.Handled = true;
    }

    private void FocusKeyField(object sender, KeyboardFocusChangedEventArgs e) => StartRecording((TextBox)sender);

    private void StartRecording(TextBox field)
    {
        if (!field.IsVisible || _suspended || _editing || _closing || _field != null) return;
        if (field != NewKeyField)
        {
            FinishPick();
            if (SelectRow(field) is not { GameTarget: null } marker) return;
            var point = new Point(marker.XRatio, marker.YRatio);
            BeginBinding(point, point, 400, marker, inline: true);
        }
        if (_binding is not { } pending) return;
        SetStatus("");
        _field = field;
        field.Tag = "Recording";
        if (_host.BeginQuickCapture(key =>
        {
            if (_field != field || _binding != pending) return;
            StopRecording();
            if (key.VirtualKey == 27 || pending.Profile != _profile || pending.Target != _target ||
                _target?.Geometry != null && !_surfaces().Contains(_target) || _inline != null && !Inline)
            {
                CancelBinding();
                MarkerList.Focus();
                return;
            }
            if (_host.SaveQuick(pending.Draft with { Key = key }, pending.Marker) is { } issue)
            {
                RecordingFailed(field, issue);
                return;
            }
            CancelBinding();
            SelectBinding(pending.Draft.Id);
        }) is { } error) RecordingFailed(field, error);
    }

    private void RecordingFailed(TextBox field, string error)
    {
        StopRecording();
        if (field != NewKeyField) CancelBinding();
        SetStatus(error);
        // A failed assignment keeps the new position available for another key or a label.
        if (field.IsKeyboardFocused) Keyboard.ClearFocus();
    }
}
