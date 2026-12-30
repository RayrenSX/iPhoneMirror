using Microsoft.Win32;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using IPhoneMirror.App.Windows;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class MarkerWindow
{
    private readonly ProfileStore _store;
    private readonly DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(275) };
    private ProfileLibrary _library = new();
    private GameProfile _profile = new();
    private bool _loading = true, _dirty;

    private void LoadProfiles()
    {
        try { _library = _store.Load(); }
        catch (Exception ex)
        {
            _library.Add(new GameProfile { Name = L.Get("MarkerLayout") });
            ShowError(L.ErrorMessage(ex, "MarkerConflict"));
        }
        RefreshShortcutHelp();
        _library.Locked = true;
        _overlay.SetPassThrough(true);
        MarkingModeSwitch.Checked += ModeChanged;
        MarkingModeSwitch.Unchecked += ModeChanged;
        OpacitySlider.ValueChanged += (_, _) =>
        {
            OpacityValue.Text = $"{OpacitySlider.Value:0}%";
            if (_loading) return;
            _profile.OverallOpacity = _overlay.OverallOpacity = (float)(OpacitySlider.Value / 100);
            _profile.ScreenshotOverallOpacity = _profile.OverallOpacity;
            _overlay.RefreshDrawing();
            _dirty = true; _flush.Stop(); _flush.Start();
        };
        _flush.Tick += (_, _) => SaveLocal();
        ActivateProfile(false);
    }
    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        _library.Locked = MarkingModeSwitch.IsChecked != true;
        _overlay.SetPassThrough(_library.Locked);
        if (!_library.Locked) ShowBox.IsChecked = true;
        UpdateOverlay();
        SetStatus(L.Get(_library.Locked ? "MarkerLocked" : "MarkerEditing"));
    }
    private void ActivateProfile(bool save = true)
    {
        _overlay.FinishGesture();
        _loading = true;
        try
        {
            _profile = _library.Current;
            ProfileBox.ItemsSource = _library.Profiles.ToArray();
            ProfileBox.SelectedValue = _profile.Id;
            RemoveProfileButton.IsEnabled = _library.Profiles.Count > 1;
            _overlay.OverallOpacity = _profile.ScreenshotOverallOpacity ?? _profile.OverallOpacity;
            OpacitySlider.Value = _overlay.OverallOpacity * 100d;
            OpacityValue.Text = $"{OpacitySlider.Value:0}%";
            _overlay.SetMarkers(_profile.Markers);
            UpdateList();
        }
        finally { _loading = false; }
        if (save) SaveLocal();
        SetStatus("");
    }
    private void MarkersChanged()
    {
        if (_loading) return;
        _profile.Markers = _overlay.Markers.Select(m => m.Copy()).ToList();
        if (_overlay.CurrentBounds is { } area && (_profile.ReferenceWidthPx <= 0 || _profile.ReferenceHeightPx <= 0))
        {
            _profile.ReferenceWidthPx = area.Width; _profile.ReferenceHeightPx = area.Height;
        }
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
        SaveError.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private bool SaveLocal()
    {
        _flush.Stop();
        if (_loading) return false;
        _dirty = true;
        try { _store.Save(_library); _dirty = false; ShowError(""); return true; }
        catch (Exception ex) { ShowError(L.ErrorMessage(ex, "MarkerUnsaved")); return false; }
    }
    private void Save_OnClick(object sender, RoutedEventArgs e)
    {
        if (SaveLocal()) SetStatus(L.Get("MarkerSaved"));
    }
    private void Profile_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProfileBox.SelectedItem is not GameProfile next || next.Id == _profile.Id) return;
        _library.ActiveId = next.Id;
        ActivateProfile();
    }
    private string? AskName(string title, string value, bool rename = false)
    {
        var input = new TextBox { Text = value, MaxLength = 64, Padding = new Thickness(7, 6, 7, 6), FontSize = 14 };
        var ok = new Button { Content = L.Get("Save"), IsDefault = true, MinWidth = 70, Padding = new Thickness(8, 5, 8, 5) };
        var cancel = new Button { Content = L.Get("Cancel"), IsCancel = true, MinWidth = 70, Margin = new Thickness(0, 0, 8, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(cancel); row.Children.Add(ok);
        var hint = new TextBlock { Foreground = (System.Windows.Media.Brush)FindResource("ErrorBrush"), Margin = new Thickness(0, 3, 0, 4), MinHeight = 16 };
        var box = new StackPanel { Margin = new Thickness(16) };
        box.Children.Add(input); box.Children.Add(hint); box.Children.Add(row);
        var dialog = new Window
        {
            Title = title,
            Width = 342,
            SizeToContent = SizeToContent.Height,
            Owner = this,
            Content = box,
            Background = (System.Windows.Media.Brush)FindResource("WindowBackgroundBrush"),
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        ok.Click += (_, _) =>
        {
            string name = input.Text.Trim();
            if (name.Length == 0) hint.Text = L.Get("MarkerNameError");
            else if (_library.Profiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && (!rename || p != _profile))) hint.Text = L.Get("MarkerNameError");
            else dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }
    private void New_OnClick(object sender, RoutedEventArgs e)
    {
        if (AskName(L.Get("MarkerNew"), L.Get("MarkerLayout") + " " + (_library.Profiles.Count + 1)) is not { } name) return;
        _library.Add(new GameProfile { Name = name }); ActivateProfile();
    }
    private void Clone_OnClick(object sender, RoutedEventArgs e) { _library.Duplicate(); ActivateProfile(); }
    private void Rename_OnClick(object sender, RoutedEventArgs e)
    {
        if (AskName(L.Get("MarkerRename"), _profile.Name, rename: true) is not { } name) return;
        _profile.Name = name;
        _loading = true;
        try { ProfileBox.ItemsSource = _library.Profiles.ToArray(); ProfileBox.SelectedValue = _profile.Id; }
        finally { _loading = false; }
        SaveLocal();
    }
    private void RemoveProfile_OnClick(object sender, RoutedEventArgs e)
    {
        if (_library.Profiles.Count <= 1 || !AppPromptWindow.ConfirmDestructive(L.Get("MarkerTitle"),
            L.Format("MarkerRemove", _profile.Name), L.Get("MappingDelete"), this)) return;
        _library.RemoveCurrent();
        ActivateProfile();
    }

    private const string JsonFilter = "JSON (*.json)|*.json";
    private void Import_OnClick(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Title = L.Get("FlowImport"), Filter = JsonFilter, Multiselect = true };
        if (open.ShowDialog(this) != true) return;
        try
        {
            var items = open.FileNames.SelectMany(path => ProfileStore.Parse(File.ReadAllText(path))).ToList();
            foreach (var item in items) _library.Add(item);
            _library.ActiveId = items[0].Id;
            ActivateProfile();
            if (!_dirty) SetStatus(L.Format("MarkerImported", items.Count));
        }
        catch (Exception ex) { SetStatus(L.ErrorMessage(ex, "MarkerInvalid")); }
    }

    private void Export_OnClick(object sender, RoutedEventArgs e) => Export(false);
    private void ExportAll_OnClick(object sender, RoutedEventArgs e) => Export(true);
    private void Export(bool all)
    {
        string name = all ? "Mirract-markers" : string.Join("_", _profile.Name.Split(Path.GetInvalidFileNameChars()));
        var save = new SaveFileDialog
        {
            Title = L.Get(all ? "MarkerExportAll" : "MarkerExport"),
            Filter = JsonFilter,
            FileName = name + ".json"
        };
        if (save.ShowDialog(this) != true) return;
        try
        {
            if (string.Equals(Path.GetFullPath(_store.LibraryPath), Path.GetFullPath(save.FileName), StringComparison.OrdinalIgnoreCase))
                throw new IOException(L.Get("MarkerConflict"));
            var json = all ? JsonSerializer.Serialize(_library, ProfileStore.Json) : JsonSerializer.Serialize(_profile, ProfileStore.Json);
            ProfileStore.AtomicWrite(save.FileName, json);
            SetStatus(L.Format("MarkerExported", Path.GetFileName(save.FileName)));
        }
        catch (Exception ex) { SetStatus(L.ErrorMessage(ex, "MarkerUnsaved")); }
    }
}
