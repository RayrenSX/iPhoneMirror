using System.Windows;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Markers;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private readonly Dictionary<nint, KeyboardMappingOverlayWindow> _mappingOverlays = [];
    private MappingPositionPick? _mappingPick;
    private System.Text.Json.JsonElement? _renderedLibrary;
    private GameProfile? _renderedProfile;
    private readonly KeyboardMappingSettings _visualOnly = new();

    private List<MappingPreviewSurface> MappingSurfaces()
    {
        var result = new List<MappingPreviewSurface>();
        var device = _viewModel.SelectedDevice;
        if (_mappingClosing || _bossKeyHidden || device is null || !_viewModel.IsCapturing ||
            _viewModel.IsAudioOnlyAirPlay || _viewModel.IsVideoProtected ||
            _viewModel.CurrentSessionHandle == 0 || !HasLightweightContentDimensions)
            return result;
        MappingPreviewSurface Surface(nint window, nint owner, uint width, uint height, int rotation) =>
            new(window, owner, device.Udid, _viewModel.CurrentSessionHandle, width, height, rotation,
                _viewModel.AppliedBluetoothPortraitMouseDirection, _viewModel.AppliedBluetoothLandscapeMouseDirection,
                _viewModel.AppliedBluetoothMouseReverseHorizontal, _viewModel.AppliedBluetoothMouseReverseVertical);
        if (MainPreviewHost.IsVisible && MainPreviewHost.WindowHandle != 0 && _windowSource is not null)
        {
            var frame = GetMainPreviewDeviceFrame();
            var (previewWidth, previewHeight) = MainPreviewDimensions;
            result.Add(Surface(MainPreviewHost.WindowHandle, _windowSource.Handle,
                previewWidth, previewHeight, 0) with
                { Frame = frame.Frame, FrameRotation = frame.Rotation });
        }
        var independent = _secondaryMirrors.GetWindowHandle(device.Udid);
        if (independent != 0 && _secondaryMirrors.TryGetControlGeometry(device.Udid, out var width, out var height, out var rotation))
        {
            var frame = _secondaryMirrors.GetDeviceFrame(device.Udid);
            result.Add(Surface(independent, independent, width, height, rotation) with
                { Frame = frame.Frame, FrameRotation = frame.Rotation });
        }
        return result;
    }

    private string? BeginMappingPositionPick(KeyboardMappingEntry entry, Action<KeyboardMappingEntry?> completed)
    {
        var surfaces = MappingSurfaces();
        var surface = surfaces.LastOrDefault();
        if (surface is null) return Localization.LocalizationService.Get("MappingPickNoPreview");
        EndMappingKeyCapture();
        CancelMappedGesture();
        _mappingPick = new(entry, surface, result =>
        {
            _mappingPick = null;
            if (!_mappingSettings.HasActiveMappings) _mappingTimer?.Stop();
            if (!_mappingClosing) completed(result);
            RefreshMappingStatus();
            RefreshMappingOverlays();
        });
        _mappingTimer?.Start();
        RefreshMappingOverlays();
        if (_mappingPick is { } pick)
        {
            if (!_mappingOverlays.TryGetValue(surface.Window, out var overlay) || !overlay.IsVisible)
            {
                pick.Completed(null);
                return Localization.LocalizationService.Get("MappingPickNoPreview");
            }
            overlay.BeginPick(pick);
        }
        RefreshMappingStatus();
        return null;
    }

    private void CancelMappingPositionPick()
    {
        if (_mappingPick is not { } pick) return;
        if (_mappingOverlays.TryGetValue(pick.Surface.Window, out var overlay) && overlay.IsPicking)
            overlay.CancelPick();
        else pick.Completed(null);
    }

    private void RefreshMappingOverlays()
    {
        if (!Nullable.Equals(_renderedLibrary, _mappingSettings.ProfileLibrary))
        {
            _renderedLibrary = _mappingSettings.ProfileLibrary;
            _renderedProfile = ProfileStore.ForDisplay(_mappingSettings);
        }
        // A label can be useful with input disabled. Do not start a keyboard
        // hook or draw paused bindings just to keep a visual guide on screen.
        bool labels = _renderedProfile is { ShowMarkers: true, UseMarkerStyles: true } profile &&
            profile.Markers.Any(m => !m.Linked);
        var surfaces = labels || _mappingSettings.HasActiveMappings || _mappingPick is not null ? MappingSurfaces() : [];
        if (!_mappingSettings.HasActiveMappings && _mappingPick == null && _mappingTimer != null)
            _mappingTimer.IsEnabled = labels && surfaces.Count != 0 && !_mappingClosing;
        if (_mappingPick is { } pick && !surfaces.Contains(pick.Surface))
        {
            CancelMappingPositionPick();
            return;
        }
        foreach (var handle in _mappingOverlays.Keys.Except(surfaces.Select(s => s.Window)).ToArray())
        {
            var overlay = _mappingOverlays[handle];
            _mappingOverlays.Remove(handle);
            overlay.Close();
        }
        foreach (var surface in surfaces)
        {
            if (!_mappingOverlays.TryGetValue(surface.Window, out var overlay) || overlay.IsClosed)
            {
                overlay = new KeyboardMappingOverlayWindow(surface);
                _mappingOverlays[surface.Window] = overlay;
            }
            bool covered = _mappingPick == null && _mappingWindow?.Covers(surface) == true;
            var style = _mappingPick == null && !covered && (_mappingSettings.Enabled || labels) ? _renderedProfile : null;
            overlay.Update(surface, _mappingSettings.Enabled && !covered && style?.ShowMarkers != false
                ? _mappingSettings.Mappings : [], style, _mappingSettings.Enabled ? _mappingSettings : _visualOnly);
        }
    }
}
