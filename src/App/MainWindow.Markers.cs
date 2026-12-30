using System.IO;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Markers;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private MarkerWindow? _markerWindow;
    private readonly string _markerDirectory = Path.Combine(UpdateSettingsStore.UserDataDirectory, "Markers");

    private void ShowIndependentMarkers(string device) => OpenMarkers(device, independent: true);
    private void ShowMarkers(string? device) => OpenMarkers(device, independent: false);

    private void OpenMarkers(string? device, bool independent)
    {
        if (_shutdownStarted) return;
        if (_markerWindow is null)
        {
            var editor = new MarkerWindow(_markerDirectory, MarkerTargets, MarkerBounds);
            editor.Closed += (_, _) => _markerWindow = null;
            _markerWindow = editor;
        }
        _markerWindow.OpenFor(device, independent);
    }

    private List<WindowChoice> MarkerTargets()
    {
        var result = new List<WindowChoice>();
        if (_bossKeyHidden || _shutdownStarted || _mappingPick != null) return result;
        var main = MappingSurfaces().FirstOrDefault(s => s.Window != s.Owner);
        if (main != null && _viewModel.SelectedDevice is { } selected)
            result.Add(new(main.Window, main.Owner, main.Device, main.Session,
                selected.DisplayName + " · " + LocalizationService.Get("MarkerMain")));
        foreach (var device in _viewModel.Devices)
        {
            var handle = _secondaryMirrors.GetWindowHandle(device.Udid);
            if (handle == 0 || _secondaryMirrors.FindWindow(handle) is not { } preview ||
                !_viewModel.CanCopyDeviceScreenText(device.Udid, preview.SessionHandle)) continue;
            result.Add(new(handle, handle, device.Udid, preview.SessionHandle,
                device.DisplayName + " · " + LocalizationService.Get("SeparateWindow")));
        }
        return result;
    }

    private ScreenClientRect? MarkerBounds(WindowChoice target)
    {
        // Revalidate on every frame, including while a target picker or an editor is open.
        if (_bossKeyHidden || _shutdownStarted || _mappingPick != null ||
            !_viewModel.CanCopyDeviceScreenText(target.Device, target.Session)) return null;
        if (target.Independent)
        {
            if (_secondaryMirrors.GetWindowHandle(target.Device) != target.Handle ||
                _secondaryMirrors.FindWindow(target.Handle) is not { IsClickThrough: false } window || window.SessionHandle != target.Session ||
                !_secondaryMirrors.TryGetControlGeometry(target.Device, out var width, out var height, out _))
                return null;
            var (frame, rotation) = _secondaryMirrors.GetDeviceFrame(target.Device);
            return WindowInterop.Bounds(target, width, height, frame, rotation);
        }
        var surface = MappingSurfaces().FirstOrDefault(s => s.Window == target.Handle && s.Owner == target.Root &&
            s.Device == target.Device && s.Session == target.Session);
        return surface is null ? null : WindowInterop.Bounds(target, surface.Width, surface.Height, surface.Frame, surface.FrameRotation);
    }
}
