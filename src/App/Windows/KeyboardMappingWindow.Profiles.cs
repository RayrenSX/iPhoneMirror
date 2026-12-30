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
    private sealed record ProfileRow(GameProfile Profile, string Details, string Action);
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
        ProfileError.Text = L.RefreshText(ProfileError.Text);
        ProfileStatus.Text = L.RefreshText(ProfileStatus.Text);
        if (ProfilePage.Visibility == Visibility.Visible) PopulateProfiles();
    }

    private void SetLibraryPage(bool library)
    {
        ProfilePage.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        Workspace.Visibility = HelpButton.Visibility =
            library ? Visibility.Collapsed : Visibility.Visible;
        DoneButton.SetResourceReference(ContentControl.ContentProperty, library ? "MappingBack" : "MarkerFinish");
        PageTitle.SetResourceReference(TextBlock.TextProperty, library ? "MappingLibrary" : "MappingTitle");
        if (!library) return;
        ProfileStatus.Text = "";
        ProfileError.Text = _libraryError ?? "";
        PopulateProfiles();
        ProfileSearch.Focus();
        ProfileSearch.SelectAll();
    }

    internal void ShowProfiles(object sender, RoutedEventArgs e)
    {
        if (_editor != null || _pickingGame) return;
        if (ProfilePage.Visibility != Visibility.Visible) _markers?.Suspend();
        SetLibraryPage(true);
    }

    private void LibraryKeys(object sender, KeyEventArgs e)
    {
        if (_editor != null || _pickingGame || !IsEnabled || !MappingRoot.IsEnabled) return;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            ShowProfiles(this, e);
        else if (ProfilePage.IsVisible && e.Key == Key.Escape && ProfileSearch.Text.Length != 0)
            ClearSearch(this, e);
        else if (ProfilePage.IsVisible && (e.Key == Key.Escape ||
            e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)) SetLibraryPage(false);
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
            var count = profile.Markers.Count(m => !m.Linked) + bindings.Length + (controls?.Game.Enabled == true ? 2 : 0);
            var details = L.Format("MappingProfileDetails", bindings.Length, count);
            if (profile == _library.Current) details = L.Get("MappingCurrent") + "  ·  " + details;
            if (keys.Length > 0) details += "  ·  " + keys.Trim();
            rows.Add(new(profile, details, L.Get(profile == _library.Current ? "MappingEdit" : "MappingUse")));
        }
        ProfileItems.ItemsSource = rows;
        NoProfiles.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterProfiles(object sender, TextChangedEventArgs e) => PopulateProfiles();
    private void ClearSearch(object sender, RoutedEventArgs e) { ProfileSearch.Clear(); ProfileSearch.Focus(); }

    private bool ChangeLibrary(Action<ProfileLibrary> change, bool switchProfile)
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
        if (switchProfile) SetLibraryPage(false);
        return true;
    }

    private void UseProfile(object sender, RoutedEventArgs e) => SwitchTo(((ProfileRow)((Button)sender).DataContext).Profile);
    private void SwitchTo(GameProfile profile)
    {
        if (_library.Current == profile) SetLibraryPage(false);
        else ChangeLibrary(lib => lib.ActiveId = profile.Id, true);
    }

    private void NewProfile(object sender, RoutedEventArgs e) => NameProfile(null, false);
    private void NameProfile(GameProfile? source, bool rename)
    {
        string title = rename ? "MarkerRename" : source == null ? "MappingNewProfile" : "MappingCopyProfile";
        var name = TextInputWindow.Show(DialogOwner, title, "MappingProfileName",
            source == null ? "" : rename ? source.Name : L.Format("MarkerDuplicateName", source.Name));
        if (name == null) return;
        if (name.Length > 80 || name.Any(char.IsControl) || _library.Profiles.Any(p =>
            (!rename || p != source) && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ProfileError.Text = L.Get("MarkerNameError");
            return;
        }
        ChangeLibrary(lib =>
        {
            if (rename) lib.Profiles.Single(p => p.Id == source!.Id).Name = name;
            else
            {
                var profile = source?.Copy() ?? new GameProfile();
                profile.Id = Guid.NewGuid().ToString();
                foreach (var marker in profile.Markers) marker.Id = Guid.NewGuid().ToString();
                profile.Name = name;
                lib.Add(profile);
            }
        }, !rename);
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
        if (_library.Profiles.Count > 1)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuEntry(L.Get("MappingDelete"), () =>
            {
                if (!AppPromptWindow.ConfirmDestructive(L.Get("MappingLibrary"), L.Format("MappingDeleteProfile", profile.Name),
                    L.Get("MappingDelete"), DialogOwner)) return;
                ChangeLibrary(lib =>
                {
                    lib.Profiles.RemoveAll(item => item.Id == profile.Id);
                    if (profile == _library.Current) lib.ActiveId = lib.Profiles[0].Id;
                }, profile == _library.Current);
            }));
        }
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
            if (ChangeLibrary(lib =>
                {
                    foreach (var item in items) lib.Add(item);
                    lib.ActiveId = _library.ActiveId;
                }, false)) ProfileStatus.Text = L.Format("MarkerImported", items.Count);
        }
        catch (Exception error) { ProfileError.Text = L.ErrorMessage(error, "MarkerInvalid"); }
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
