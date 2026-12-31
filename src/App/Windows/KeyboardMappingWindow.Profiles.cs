using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IPhoneMirror.App.Markers;
using IPhoneMirror.App.Services;
using Microsoft.Win32;
using L = IPhoneMirror.App.Localization.LocalizationService;
using static IPhoneMirror.App.Windows.ProfileLibraryActions;

namespace IPhoneMirror.App.Windows;

public partial class KeyboardMappingWindow
{
    private sealed record ProfileRow(GameProfile Profile, string Details, bool Current, bool Enabled)
    {
        public Visibility CurrentVisibility => Current ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SwitchVisibility => Current ? Visibility.Collapsed : Visibility.Visible;
    }
    private readonly Func<KeyboardMappingSettings, string?> _saveVisuals;
    private ProfileLibrary _library = new();
    private string? _libraryError;
    private string? _legacyPath;
    internal ProfileLibrary Profiles => _library;
    internal KeyboardMappingSettings CurrentMapping => _settings;
    internal bool Covers(MappingPreviewSurface surface) => _markers?.Covers(surface) == true;

    internal TextBox ProfileSearch => ProfileFilter.Input;
    private void LoadProfiles(string? directory)
    {
        ProfileSearch.TextChanged += FilterProfiles;
        try
        {
            if (directory != null)
            {
                var store = new ProfileStore(directory);
                _legacyPath = store.LibraryPath;
                _library = store.Load(_settings);
                return;
            }
        }
        catch (Exception error)
        {
            _libraryError = L.ErrorMessage(error, "MarkerConflict");
            ErrorText.Text = _libraryError;
        }
        _library.Add(new GameProfile { Name = L.Get("MappingDefault"), Controls = MappingSnapshot.From(_settings) });
    }

    private string? Commit(KeyboardMappingSettings next, ProfileLibrary library, bool visualOnly)
    {
        if (_libraryError != null && (visualOnly || library != _library)) return _libraryError;
        if (_libraryError == null)
        {
            try { next.ProfileLibrary = ProfileStore.Snapshot(library); }
            catch (Exception serialization) when (serialization is JsonException or ArgumentException)
            { return L.Get("MarkerInvalid"); }
        }
        var error = visualOnly ? _saveVisuals(next) : _apply(next);
        if (error != null) return error;
        library.Current.Controls = MappingSnapshot.From(next);
        _settings = next.Clone();
        _library = library;
        return null;
    }

    internal string? SaveVisuals() => Commit(_settings.Clone(), _library, visualOnly: true);

    internal string? MoveBindings(KeyboardMappingSettings next)
    {
        var error = Commit(next, _library, visualOnly: false);
        if (error == null) Refresh();
        return error;
    }

    internal void BindMarker(Marker marker, MappingPreviewSurface? surface)
    {
        if (marker.BindingId is { } id)
        {
            if (_settings.Mappings.FirstOrDefault(m => m.Id == id) is { } binding) Edit(binding);
            return;
        }
        // Reuse the ordinary key capture, conflict checks and confirmation.
        // Moving to a swipe action still requires picking the full gesture.
        var (x, y) = surface?.ToDevice(marker.XRatio, marker.YRatio) ?? (marker.XRatio, marker.YRatio);
        OpenMappingEditor(new KeyboardMappingEntry { X = x, Y = y, DeviceCoordinates = surface != null }, marker);
    }

    private void RefreshProfileHeader()
    {
        ProfileName.Text = _library.Current.Name;
        NameError.Text = L.RefreshText(NameError.Text);
        ProfileError.Text = L.RefreshText(ProfileError.Text);
        ProfileStatus.Text = L.RefreshText(ProfileStatus.Text);
        if (ProfilePage.Visibility == Visibility.Visible) PopulateProfiles();
    }

    private void SetLibraryPage(bool library)
    {
        if (library) _markers?.Suspend();
        SetOptions(false);
        RenameCurrent.Visibility = library ? Visibility.Collapsed : Visibility.Visible;
        PageTitle.Visibility = ProfilePage.Visibility = CloseLibrary.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        Workspace.Visibility = ProfileButton.Visibility = DoneButton.Visibility = OptionsButton.Visibility =
            library ? Visibility.Collapsed : Visibility.Visible;
        if (!library)
        {
            MappingScroll.ScrollToTop();
            _markers?.Resume();
            return;
        }
        ProfileStatus.Text = "";
        ProfileError.Text = _libraryError ?? "";
        ProfileSearch.Clear();
        PopulateProfiles();
        AddProfileButton.Focus();
    }

    internal void ShowProfiles(object sender, RoutedEventArgs e)
    {
        if (HasMappingEditor || !MappingRoot.IsEnabled || NamePage.IsVisible) return;
        if (_markers?.Flush() == false) return;
        SetLibraryPage(true);
        if (e is KeyEventArgs) FocusSearch();
    }

    private void FocusSearch()
    {
        if (!ProfileFilter.IsVisible) return;
        ProfileSearch.Focus();
        ProfileSearch.SelectAll();
    }

    private void LibraryKeys(object sender, KeyEventArgs e)
    {
        if (HasMappingEditor || !IsEnabled || !MappingRoot.IsEnabled) return;
        if (ControlOptions.IsVisible && (e.Key == Key.Escape ||
            e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt))
            CloseOptions(sender, e);
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (ProfilePage.IsVisible) FocusSearch();
            else ShowProfiles(this, e);
        }
        else if (ProfilePage.IsVisible && e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
            NewProfile(this, e);
        else if (ProfilePage.IsVisible && e.Key == Key.Escape && ProfileSearch.Text.Length != 0)
            ProfileSearch.Clear();
        else if (ProfilePage.IsVisible && e.Key == Key.Escape) Close();
        else if (!ProfilePage.IsVisible && e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
            ShowProfiles(this, e);
        else if (ProfilePage.IsVisible && e.Key == Key.Enter && ProfileSearch.IsKeyboardFocusWithin &&
                 ProfileItems.Items.Count == 1) SwitchTo(((ProfileRow)ProfileItems.Items[0]).Profile);
        else return;
        e.Handled = true;
    }

    private void PopulateProfiles()
    {
        var query = ProfileSearch.Text.Trim();
        var rows = new List<ProfileRow>();
        foreach (var profile in _library.Profiles.OrderByDescending(p => p == _library.Current)
                     .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var controls = profile.Controls;
            var bindings = controls?.Mappings ?? [];
            var keys = string.Join(" ", bindings.Select(m => KeyboardMappingKeys.Display(m.Key)));
            if (controls?.Game.Enabled == true) keys += " WASD F2";
            if (!Matches(query, profile.Name, string.Join(" ", profile.Markers.Select(m => m.Label)), keys)) continue;
            int count = bindings.Length + profile.Markers.Count(m => !m.Linked) + (controls?.Game.Enabled == true ? 2 : 0);
            var details = L.Format("MappingKeyCount", count);
            if (profile == _library.Current) details = L.Get("MappingCurrent") + "  ·  " + details;
            if (keys.Length > 0) details += "  ·  " + keys.Trim();
            bool current = profile == _library.Current;
            rows.Add(new(profile, details, current, current && _settings.Enabled));
        }
        ProfileItems.ItemsSource = rows;
        bool empty = _library.Profiles.Count == 0;
        LibraryCount.Text = _library.Profiles.Count.ToString();
        EmptyLibrary.Visibility = empty && _libraryError == null ? Visibility.Visible : Visibility.Collapsed;
        ProfileFilter.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        NoProfiles.Visibility = !empty && rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterProfiles(object sender, TextChangedEventArgs e) => PopulateProfiles();
    private void ToggleCurrent(object sender, RoutedEventArgs e)
    {
        var next = _settings.Clone();
        next.Enabled = ((CheckBox)sender).IsChecked == true;
        ProfileError.Text = Save(next, next.Enabled ? "enabled" : "disabled") ?? "";
    }

    private bool ChangeLibrary(Action<ProfileLibrary> change, bool switchProfile, bool edit = true)
    {
        if (_markers?.Flush() == false)
        {
            ProfileError.Text = _markers.SaveError.Text;
            return false;
        }
        var copy = _library.Copy();
        change(copy);
        var next = switchProfile ? copy.Current.Controls?.Paused() ?? new() : _settings.Clone();
        if (Commit(next, copy, visualOnly: !switchProfile) is { } error)
        {
            ProfileError.Text = error;
            return false;
        }
        _markers?.ActivateProfile();
        ProfileError.Text = ProfileStatus.Text = "";
        ProfileSearch.Clear();
        Refresh();
        if (switchProfile && edit) SetLibraryPage(false);
        return true;
    }

    private void EditProfile(object sender, RoutedEventArgs e) => SwitchTo(((ProfileRow)((Button)sender).DataContext).Profile);
    private void UseProfile(object sender, RoutedEventArgs e)
    {
        var row = (ProfileRow)((Button)sender).DataContext;
        if (!row.Current) ChangeLibrary(lib => lib.ActiveId = row.Profile.Id, true, edit: false);
    }
    private void SwitchTo(GameProfile profile)
    {
        if (_library.Current == profile) SetLibraryPage(false);
        else ChangeLibrary(lib => lib.ActiveId = profile.Id, true);
    }

    private void NewProfile(object sender, RoutedEventArgs e)
    {
        if (!ProfilePage.IsVisible) return;
        // A usable name immediately. Only ask for text when the user chooses Rename.
        int number = 1;
        string name;
        do { name = $"{L.Get("MarkerLayout")} {number++}"; }
        while (_library.Profiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)));
        ChangeLibrary(lib => lib.Add(new GameProfile { Name = name }), true);
    }

    private GameProfile? _nameSource;
    private bool _rename;
    private void RenameActive(object sender, RoutedEventArgs e) => NameProfile(_library.Current, true);

    private void NameProfile(GameProfile source, bool rename)
    {
        if (_markers?.Flush() == false) return;
        _nameSource = source;
        _rename = rename;
        NameTitle.SetResourceReference(TextBlock.TextProperty, rename ? "MarkerRename" : "MappingCopyProfile");
        NameInput.Text = rename ? source.Name : L.Format("MarkerDuplicateName", source.Name);
        NameError.Text = "";
        MappingRoot.IsEnabled = false;
        MappingRoot.Opacity = 0;
        _markers?.EnableCanvas(false);
        NamePage.Visibility = Visibility.Visible;
        NameInput.Focus();
        NameInput.SelectAll();
    }

    private void NameKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CancelName(sender, e);
        else if (e.Key == Key.Enter) SaveName(sender, e);
        else return;
        e.Handled = true;
    }

    private void CancelName(object sender, RoutedEventArgs e)
    {
        _nameSource = null;
        NamePage.Visibility = Visibility.Collapsed;
        MappingRoot.IsEnabled = true;
        MappingRoot.Opacity = 1;
        _markers?.EnableCanvas(true);
    }

    private void SaveName(object sender, RoutedEventArgs e)
    {
        if (_nameSource is not { } source) return;
        var name = NameInput.Text.Trim();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl) || _library.Profiles.Any(p =>
            (!_rename || p != source) && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            NameError.Text = L.Get("MarkerNameError");
            NameInput.Focus();
            return;
        }
        if (!ChangeLibrary(lib =>
        {
            if (_rename) lib.Profiles.Single(p => p.Id == source.Id).Name = name;
            else
            {
                var profile = source.Copy();
                profile.Id = Guid.NewGuid().ToString();
                foreach (var marker in profile.Markers) marker.Id = Guid.NewGuid().ToString();
                profile.Name = name;
                lib.Add(profile);
            }
        }, !_rename))
        {
            NameError.Text = ProfileError.Text;
            return;
        }
        CancelName(sender, e);
    }

    private void DeleteProfile(GameProfile profile)
    {
        if (!AppPromptWindow.ConfirmDestructive(L.Get("MappingLibrary"), L.Format("MappingDeleteProfile", profile.Name),
            L.Get("MappingDelete"), DialogOwner)) return;
        ChangeLibrary(lib =>
        {
            lib.Profiles.RemoveAll(item => item.Id == profile.Id);
            if (profile == _library.Current) lib.ActiveId = lib.Profiles.FirstOrDefault()?.Id ?? "";
        }, profile == _library.Current, edit: false);
    }

    private void MoreProfileActions(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var profile = ((ProfileRow)button.DataContext).Profile;
        var menu = MakeMenu(button);
        menu.Items.Add(MenuEntry(L.Get("MappingCopyProfile"), () => NameProfile(profile, false)));
        menu.Items.Add(MenuEntry(L.Get("MarkerRename"), () => NameProfile(profile, true)));
        menu.Items.Add(MenuEntry(L.Get("FlowExport"), () => ExportProfiles(profile)));
        menu.Items.Add(MenuEntry(L.Get("MarkerExportAll"), () => ExportProfiles(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry(L.Get("MappingDelete"), () => DeleteProfile(profile)));
        menu.IsOpen = true;
    }

    private const string JsonFilter = "JSON (*.json)|*.json";
    private void ImportProfiles(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Title = L.Get("FlowImport"), Filter = JsonFilter, Multiselect = true };
        if (open.ShowDialog(DialogOwner) != true) return;
        try
        {
            var items = open.FileNames.SelectMany(path => ProfileStore.Parse(File.ReadAllText(path))).ToList();
            if (AppendProfiles(items)) ProfileStatus.Text = L.Format("MarkerImported", items.Count);
        }
        catch (Exception error) { ProfileError.Text = L.ErrorMessage(error, "MarkerInvalid"); }
    }

    internal bool AppendProfiles(List<GameProfile> items)
    {
        if (items.Count == 0) return false;
        bool first = _library.Profiles.Count == 0;
        return ChangeLibrary(lib =>
        {
            foreach (var item in items) lib.Add(item);
            lib.ActiveId = first ? lib.Profiles[0].Id : _library.ActiveId;
        }, first, edit: false);
    }

    private void ExportProfiles(GameProfile? profile)
    {
        string name = profile == null ? "Mirract-keyboard" : string.Join("_", profile.Name.Split(Path.GetInvalidFileNameChars()));
        var save = new SaveFileDialog { Title = L.Get("FlowExport"), Filter = JsonFilter, FileName = name + ".json" };
        if (save.ShowDialog(DialogOwner) != true) return;
        try
        {
            if (string.Equals(_legacyPath, save.FileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.Combine(Updater.UpdateSettingsStore.UserDataDirectory, "workflows.json"),
                    save.FileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.Combine(Updater.UpdateSettingsStore.UserDataDirectory, "settings.json"),
                    save.FileName, StringComparison.OrdinalIgnoreCase)) throw new IOException(L.Get("MarkerConflict"));
            var bytes = profile == null ? JsonSerializer.SerializeToUtf8Bytes(_library, ProfileStore.Json) :
                JsonSerializer.SerializeToUtf8Bytes(profile, ProfileStore.Json);
            LibraryFile.Write(save.FileName, bytes);
            ProfileStatus.Text = L.Format("MarkerExported", Path.GetFileName(save.FileName));
        }
        catch (Exception error) { ProfileError.Text = L.ErrorMessage(error, "MarkerUnsaved"); }
    }
}
