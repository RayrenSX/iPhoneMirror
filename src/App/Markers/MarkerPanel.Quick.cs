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

    private void ClearKey(object sender, RoutedEventArgs e)
    {
        CancelBinding();
        if (SelectRow(sender) is { BindingId: not null } marker) ClearKey(marker);
    }

    private void ClearKey(Marker marker)
    {
        if (!Flush()) return;
        SetStatus(_host.KeepGuide(marker) ?? "");
    }

    private void ShowRowMenu(object sender, RoutedEventArgs e)
    {
        if (SelectRow(sender) is not { } marker) return;
        var button = (Button)sender;
        var menu = MakeMenu(button);
        menu.Items.Add(MenuEntry(L.Get("MarkerAppearance"), () => OpenEditor(marker.Copy())));
        if (button.DataContext is MarkerListRow { Binding: { } row })
        {
            menu.Items.Add(MenuEntry(L.Get(row.Enabled ? "MappingDeactivate" : "MappingActivate"),
                () => _host.ToggleBinding(row, !row.Enabled)));
            menu.Items.Add(MenuEntry(L.Get("MappingClearKey"), () => ClearKey(marker)));
        }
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
            item.IsChecked = marker != null && (entry?.Action ?? marker.Gesture?.Action ?? MappedTouchAction.Tap) == action;
            menu.Items.Add(item);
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
        var draft = (old ?? marker.Draft(_target?.Geometry)) with { Action = action };
        if (action == MappedTouchAction.Swipe)
        {
            ChooseGesture(action, marker, draft);
            return;
        }
        if (old == null) SaveGuide(new Point(marker.XRatio, marker.YRatio), GuideGesture.From(draft, _target?.Geometry), marker, GuideGeometry.From(draft));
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
            SaveGuide(new Point(x, y), GuideGesture.From(result, _target?.Geometry), existing, GuideGeometry.From(result));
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

    private void SaveGuide(Point point, GuideGesture? gesture, Marker? existing = null, GuideGeometry? device = null)
    {
        if (_editing || _closing || _suspended || !IsEnabled || !Flush() ||
            _target?.Geometry != null && !_surfaces().Contains(_target) || _inline != null && !Inline) return;
        _host.SetOptions(false);
        SetStatus("");
        if (device == null && _target?.Geometry is { } surface)
        {
            var (x, y) = surface.ToDevice(point.X, point.Y);
            var (ex, ey) = surface.ToDevice(point.X + (gesture?.Dx ?? 0), point.Y + (gesture?.Dy ?? 0));
            device = new GuideGeometry(x, y, ex, ey);
        }
        if (existing == null) _overlay.AddGuide(point, gesture, device);
        else
        {
            var updated = existing.Copy();
            updated.XRatio = (float)point.X;
            updated.YRatio = (float)point.Y;
            updated.Gesture = gesture;
            updated.DeviceGuide = device;
            _overlay.ReplaceMarker(updated);
            _overlay.SelectMarker(updated.Id);
        }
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
            SaveGuide(start, start == end ? null :
                new GuideGesture(MappedTouchAction.Swipe, end.X - start.X, end.Y - start.Y, ms));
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

    private void CancelBinding()
    {
        if (_field is not { } field) return;
        _field = null;
        field.ClearValue(TagProperty);
        _host.EndQuickCapture();
        if (field.IsKeyboardFocused) Keyboard.ClearFocus();
    }

    private Point? SwipeEnd(Marker marker)
    {
        if (marker.BindingId is not { } id ||
            _host.CurrentMapping.Mappings.FirstOrDefault(b => b.Id == id) is not { IsSwipe: true } entry) return null;
        var (x, y) = entry.EndPoint;
        if (entry.DeviceCoordinates && _target?.Geometry is { } geometry) (x, y) = geometry.ToPreview(x, y);
        return new Point(x, y);
    }

    private void LeaveKeyField(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender == _field) CancelBinding();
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
        FinishPick();
        if (!Flush() || SelectRow(field) is not { GameTarget: null } marker) return;
        var surface = _target;
        var profile = _profile;
        var draft = _host.CurrentMapping.Mappings.FirstOrDefault(m => m.Id == marker.BindingId)
            ?? marker.Draft(surface?.Geometry);
        SetStatus("");
        _field = field;
        field.Tag = "Recording";
        if (_host.BeginQuickCapture(key =>
        {
            if (_field != field) return;
            CancelBinding();
            if (key.VirtualKey == 27 || profile != _profile || surface != _target ||
                surface?.Geometry != null && !_surfaces().Contains(surface) || _inline != null && !Inline) return;
            if (_host.SaveQuick(draft with { Key = key }, marker) is { } issue) SetStatus(issue);
            else SelectBinding(draft.Id);
        }) is { } error)
        {
            CancelBinding();
            SetStatus(error);
        }
    }
}
