using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

internal partial class OcrWorkflowWindow
{
    private sealed record LibraryRow(SavedWorkflow Profile, string Details, bool ShowShortcut)
    {
        public Visibility ShortcutVisibility => ShowShortcut ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _inLibrary;
    private bool _loadFailed;

    private void SetPage(bool library)
    {
        _inLibrary = library;
        var editing = library ? Visibility.Collapsed : Visibility.Visible;
        LibraryPage.Visibility = NewButton.Visibility = ImportButton.Visibility =
            library ? Visibility.Visible : Visibility.Collapsed;
        EditorPage.Visibility = LibraryTools.Visibility = ExportButton.Visibility = SaveButton.Visibility = editing;
        LibraryButton.Visibility = _library == null ? Visibility.Collapsed : editing;
        Run.Visibility = library || _cancel != null ? Visibility.Collapsed : Visibility.Visible;
        ActiveWorkflow.Visibility = Visibility.Collapsed;
        Report("");
    }

    // Direct runs only expose the live preview and confirmation controls.
    // The editor holds the parked draft and must stay out of the run.
    private void ShowRunPreview(bool show)
    {
        LibraryPage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        EditorPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        StepPanel.Visibility = RangeTools.Visibility = RefreshButton.Visibility =
            show ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(PreviewCard, show ? 3 : 1);
    }

    private void ShowLibrary(object sender, RoutedEventArgs e)
    {
        if (_cancel != null || _library == null) return;
        ClearPreview();
        SetPage(true);
        ReloadLibrary(sender, e);
        if (_revealSaved is Guid id) RevealSaved(id);
    }

    private void ReloadLibrary(object sender, RoutedEventArgs e)
    {
        Report("");
        LoadLibrary();
        UpdateLibraryUi();
    }

    private Guid? _revealSaved;

    private void RevealSaved(Guid id)
    {
        _revealSaved = null;
        if (!LibraryItems.Items.Cast<LibraryRow>().Any(r => r.Profile.Id == id)) LibrarySearch.Clear();
        var row = LibraryItems.Items.Cast<LibraryRow>().FirstOrDefault(r => r.Profile.Id == id);
        if (row == null) return;
        LibraryItems.UpdateLayout();
        (LibraryItems.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement)?.BringIntoView();
    }

    private void PopulateLibrary()
    {
        var devices = _devices();
        string DeviceName(string id) => devices.FirstOrDefault(d =>
            string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ??
            LocalizationService.Format("FlowDisconnectedTarget", id);

        var query = LibrarySearch.Text.Trim();
        var rows = new List<LibraryRow>();
        foreach (var profile in _saved.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var target = _fixedDevice != null ? DeviceName(_fixedDevice) : profile.Targets.Length == 0
                ? L("FlowCurrentDevice") : string.Join(" · ", profile.Targets.Select(DeviceName));
            var shortcut = _fixedDevice == null && profile.Hotkey.Length > 0;
            if (!profile.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !target.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !(shortcut && profile.Hotkey.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
            rows.Add(new(profile, LocalizationService.Format("FlowRowDetails", profile.Plan.Steps.Length, target), shortcut));
        }
        LibraryItems.ItemsSource = rows;
        LibraryCount.Text = query.Length == 0 ? _saved.Length.ToString() : $"{rows.Count} / {_saved.Length}";
        LibraryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = L(_loadFailed ? "FlowLibraryError" : _saved.Length == 0 ? "FlowLibraryEmpty" : "FlowNoResults");
        EmptyHelpPanel.Visibility = !_loadFailed && _saved.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DraftBar.Visibility = HasChanges() ? Visibility.Visible : Visibility.Collapsed;
        DraftTitle.Text = ProfileLabel.Text;
        SearchPlaceholder.Visibility = LibrarySearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = LibrarySearch.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FilterLibrary(object sender, TextChangedEventArgs e)
    {
        if (!_inLibrary) return;
        LibraryScroll.ScrollToTop();
        PopulateLibrary();
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        LibrarySearch.Clear();
        LibrarySearch.Focus();
    }

    private void NewWorkflow(object sender, RoutedEventArgs e)
    {
        if (ReplaceDraft()) UseDraft(null, null);
    }

    private void DiscardDraft(object sender, RoutedEventArgs e)
    {
        if (!AppPromptWindow.ConfirmDestructive(L("FlowDiscardDraft"), L("WizardDiscardHint"), L("FlowDiscardDraft"), this)) return;
        ResetDraft();
        ReloadLibrary(sender, e);
    }

    private void ResetDraft()
    {
        _original = null;
        Hotkey.Clear();
        _targets.Clear();
        Seconds.Text = "15";
        _area = Full;
        SetSteps([]);
    }

    private void ResumeDraft(object sender, RoutedEventArgs e)
    {
        SetPage(false);
        SetSteps(Entries);
        UpdateLibraryUi();
        RefreshFrame(sender, e);
    }

    private void EditSaved(object sender, RoutedEventArgs e)
    {
        var saved = ((LibraryRow)((Button)sender).DataContext).Profile;
        try
        {
            if (!CanUpdate(saved)) return;
            if (saved.SameRevision(_original) && HasChanges()) ResumeDraft(sender, e);
            else if (ReplaceDraft()) UseDraft(saved.Plan, saved);
        }
        catch (Exception error) { Report(LocalizationService.ErrorMessage(error, "FlowLibraryError"), true); }
    }

    private async void RunSaved(object sender, RoutedEventArgs e) =>
        await RunSavedAsync(((LibraryRow)((Button)sender).DataContext).Profile);

    private void ShowSavedMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var saved = ((LibraryRow)button.DataContext).Profile;
        var menu = MakeMenu(button);
        if (_save != null)
        {
            menu.Items.Add(MenuEntry(L("FlowSaveAs"), () => CopySaved(saved)));
            if (!RequiresCopy(saved)) menu.Items.Add(MenuEntry(L("FlowRenameSaved"), () => RenameSaved(saved)));
        }
        menu.Items.Add(MenuEntry(L("FlowExport"), () => ExportPlan(saved.Plan with
            { Steps = EditableSteps(saved.Plan, saved.ConfirmTaps) }, saved.Name)));
        if (_delete != null && !RequiresCopy(saved))
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuEntry(L("FlowDeleteSaved"), () => DeleteSaved(saved)));
        }
        menu.IsOpen = true;
    }

    private void CopySaved(SavedWorkflow saved)
    {
        var name = TextInputWindow.Show(this, "FlowSaveAs", "FlowName", saved.Name);
        if (name == null || _save == null) return;
        try
        {
            if (!CanUpdate(saved)) return;
            var copy = saved with { Id = Guid.NewGuid(), Name = name, Hotkey = "",
                Targets = _fixedDevice == null ? saved.Targets : [_fixedDevice] };
            if (!copy.Valid) throw new InvalidOperationException(L("FlowName"));
            _save(copy);
            LoadLibrary();
            UpdateLibraryUi();
            RevealSaved(copy.Id);
            Report(LocalizationService.Format("FlowLibrarySaved", name));
        }
        catch (Exception error) { Report(LocalizationService.ErrorMessage(error, "FlowLibraryError"), true); }
    }
}
