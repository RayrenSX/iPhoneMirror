using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Windows;
using IPhoneMirror.App.Services;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerPanel
{
    private long _deadline;
    private static readonly MappingPreviewSurface PracticeSurface = new(0, 0, "", 0, 1600, 900, 0, 0, 0, false, false);
    internal MappingPreviewSurface? Surface => _inline != null || _practice != null ? PracticeSurface : _target?.Geometry;
    private MappingPositionPick? _pick;

    private void ChooseGesture(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse(tag, out MappedTouchAction action)) return;
        if (_pick != null) FinishPick();
        if (!_host.IsDocked && _target != null) SetEditing(true);
        _overlay.SelectMarker(null);
        var entry = new KeyboardMappingEntry { Action = action };
        if (StartPick(entry, result =>
        {
            ClearPrompt();
            if (result == null) return;
            var (x, y) = _target?.Geometry?.ToPreview(result.X, result.Y) ?? (result.X, result.Y);
            var (ex, ey) = _target?.Geometry?.ToPreview(result.EndX, result.EndY) ?? (result.EndX, result.EndY);
            BeginBinding(new Point(x, y), new Point(ex, ey), result.DurationMs, null, result);
        }) is { } error)
        {
            SetStatus(error);
            return;
        }
        SetStatus("");
        Prompt(action, entry.IsSwipe ? "MappingPickDragCompact" : "MappingPickClickCompact");
    }

    private void Prompt(MappedTouchAction action, string instruction)
    {
        PendingAction.SetResourceReference(TextBlock.TextProperty, "MappingAction" + action);
        PendingPrompt.SetResourceReference(TextBlock.TextProperty, instruction);
        GestureChoices.Visibility = Visibility.Collapsed;
        Pending.Visibility = Visibility.Visible;
        Pending.BringIntoView();
    }

    private void ClearPrompt()
    {
        GestureChoices.Visibility = Visibility.Visible;
        Pending.Visibility = Visibility.Collapsed;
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
        var entry = pick.Entry;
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

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        CancelBinding();
        FinishPick();
    }

    private void CancelBinding()
    {
        if (_deadline == 0) return;
        _deadline = 0;
        _host.EndQuickCapture();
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

    private void Rebind(object sender, RoutedEventArgs e)
    {
        if (_profile.Markers.FirstOrDefault(m => m.Id == _overlay.SelectedMarkerId) is not { } marker) return;
        var point = new Point(marker.XRatio, marker.YRatio);
        BeginBinding(point, point, 400, marker);
    }

    private void BeginBinding(Point start, Point end, int ms, Marker? marker, KeyboardMappingEntry? gesture = null)
    {
        CancelBinding();
        if (_editing || _closing || _suspended || !IsEnabled || !Flush()) return;
        var surface = _target;
        var current = _profile;
        var source = _host.CurrentMapping.Mappings.FirstOrDefault(m => m.Id == marker?.BindingId);
        var (x, y) = surface?.Geometry?.ToDevice(start.X, start.Y) ?? (start.X, start.Y);
        var (ex, ey) = surface?.Geometry?.ToDevice(end.X, end.Y) ?? (end.X, end.Y);
        var draft = source ?? gesture ?? new KeyboardMappingEntry
        {
            X = x, Y = y, EndX = ex, EndY = ey, DeviceCoordinates = surface?.Geometry != null,
            Action = start == end ? MappedTouchAction.Tap : MappedTouchAction.Swipe,
            DurationMs = start == end ? 400 : ms
        };
        SetStatus("");
        _deadline = Environment.TickCount64 + 15000;
        _overlay.ShowPending(start, draft.IsSwipe && start != end ? end : null);
        Prompt(draft.Action, "WizardKeyWaiting");
        if (_host.BeginQuickCapture(key =>
        {
            if (_deadline == 0) return;
            CancelBinding();
            if (key.VirtualKey == 27 || current != _profile || _target != surface ||
                surface?.Geometry != null && !_surfaces().Contains(surface) || _inline != null && !Inline) return;
            if (_host.SaveQuick(draft with { Key = key }, marker) is { } issue)
            {
                SetStatus(issue);
                return;
            }
            SelectBinding(draft.Id);
        }) is { } error)
        {
            CancelBinding();
            SetStatus(error);
        }
    }

    private void ToggleRow(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: MarkerListRow { Binding: { } row } } toggle)
            _host.ToggleBinding(row, toggle.IsChecked == true);
    }
}
