using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using IPhoneMirror.App.Services;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerPanel
{
    private readonly DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(275) };
    private ProfileLibrary _library => _host.Profiles;
    private GameProfile _profile = new();
    private bool _loading = true, _dirty;

    private void LoadProfiles()
    {
        RefreshShortcutHelp();
        _library.Locked = true;
        _overlay.SetPassThrough(true);
        OpacitySlider.ValueChanged += (_, _) =>
        {
            OpacityValue.Text = $"{OpacitySlider.Value:0}%";
            if (_loading) return;
            _profile.UseMarkerStyles = true;
            _profile.OverallOpacity = _overlay.OverallOpacity = (float)(OpacitySlider.Value / 100);
            _profile.ScreenshotOverallOpacity = _profile.OverallOpacity;
            _overlay.RefreshDrawing();
            _dirty = true; _flush.Stop(); _flush.Start();
        };
        _flush.Tick += (_, _) => SaveLocal();
        ActivateProfile();
    }
    internal void ActivateProfile()
    {
        _overlay.FinishGesture();
        _loading = true;
        try
        {
            _profile = _library.Current;
            ShowBox.IsChecked = _profile.ShowMarkers;
            _overlay.OverallOpacity = _profile.ScreenshotOverallOpacity ?? _profile.OverallOpacity;
            OpacitySlider.Value = _overlay.OverallOpacity * 100d;
            OpacityValue.Text = $"{OpacitySlider.Value:0}%";
            _overlay.SelectMarker(null);
            RefreshBindings();
        }
        finally { _loading = false; }
        SetStatus("");
        UpdateOverlay();
    }
    internal void RefreshBindings()
    {
        var selected = _overlay.SelectedMarkerId;
        MappingMarkers.Project(_profile, _host.CurrentMapping, _target?.Geometry);
        _overlay.SetMarkers(_profile.Markers);
        if (_profile.Markers.Any(m => m.Id == selected)) _overlay.SelectMarker(selected);
        UpdateList();
    }

    internal bool Flush() => !_dirty || SaveLocal();
    private void MarkersChanged()
    {
        if (_loading) return;
        var next = _host.CurrentMapping.Clone();
        if (MappingMarkers.ApplyPositions(next, _overlay.Markers, _target?.Geometry) is { } issue)
        {
            RefreshBindings();
            SetStatus(L.Get(issue));
            return;
        }
        if (_overlay.Markers.Any(m => m.GameTarget != null)) _overlay.RefreshDrawing();
        var previous = _profile.Markers;
        var usedStyles = _profile.UseMarkerStyles;
        _profile.UseMarkerStyles = true;
        _profile.Markers = _overlay.Markers.Select(m => m.Copy()).ToList();
        if (_overlay.CurrentBounds is { } area && (_profile.ReferenceWidthPx <= 0 || _profile.ReferenceHeightPx <= 0))
        {
            _profile.ReferenceWidthPx = area.Width;
            _profile.ReferenceHeightPx = area.Height;
        }
        // Position and style must either both land in settings or both roll back.
        if (next.Game != _host.CurrentMapping.Game || !next.Mappings.SequenceEqual(_host.CurrentMapping.Mappings))
        {
            if (_host.MoveBindings(next) is { } error)
            {
                _profile.Markers = previous;
                _profile.UseMarkerStyles = usedStyles;
                RefreshBindings();
                SetStatus(error);
                return;
            }
            _dirty = false;
            _flush.Stop();
            ShowError("");
            UpdateList();
            return;
        }
        UndoButton.IsEnabled = _overlay.CanUndo;
        if (_overlay.WheelEditing || _overlay.KeyEditing != null)
        {
            // Keep the focused list item intact during repeats; only opacity changes its text.
            if (_overlay.KeyEditing != null && MarkerList.SelectedItem is MarkerListRow row &&
                _profile.Markers.FirstOrDefault(m => m.Id == row.Id) is { } selected)
            {
                if (_overlay.KeyEditing is MarkerAction.Increase or MarkerAction.Decrease) row.UpdateOpacity(selected.Opacity);
            }
            _dirty = true; _flush.Stop(); _flush.Start(); return;
        }
        UpdateList(); SaveLocal();
    }
    private void ShowError(string text)
    {
        SaveError.Text = text;
        RetrySave.Visibility = SaveError.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private bool SaveLocal()
    {
        _flush.Stop();
        if (_loading) return false;
        _dirty = true;
        try
        {
            if (_host.SaveVisuals() is { } error) { ShowError(error); return false; }
            _dirty = false;
            ShowError("");
            return true;
        }
        catch (Exception ex) { ShowError(L.ErrorMessage(ex, "MarkerUnsaved")); return false; }
    }
    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (SaveLocal()) SetStatus(L.Get("MarkerSaved"));
    }
}
