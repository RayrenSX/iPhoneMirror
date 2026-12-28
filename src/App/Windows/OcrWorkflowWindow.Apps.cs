using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

internal sealed record WorkflowInstalledApp(string Id, string Name)
{
    internal const string FilesId = "com.apple.DocumentsApp";
    private static readonly string[] FilesNames = ["文件", "檔案", "Files", "Documents", "ファイル", "Archivos"];
    internal bool IsFiles => Id == FilesId;
    public string DisplayName => IsFiles ? LocalizationService.Get("DeviceHubPanelFilesTab") : Name;

    internal bool Matches(string query) =>
        Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        (IsFiles ? MatchesFiles(query) : Id.Contains(query, StringComparison.OrdinalIgnoreCase));

    internal static bool MatchesFiles(string query) =>
        FilesId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        FilesNames.Any(alias => alias.Contains(query, StringComparison.OrdinalIgnoreCase));

    internal static bool IsFilesQuery(string query) =>
        FilesId.Equals(query, StringComparison.OrdinalIgnoreCase) ||
        FilesNames.Contains(query, StringComparer.OrdinalIgnoreCase);
}

internal partial class OcrWorkflowWindow
{
    private sealed record AppResult(string Id, string DisplayName);
    private WorkflowInstalledApp[]? _installedApps;
    private AppResult? _pinnedFiles;
    private CancellationTokenSource? _appLoad;

    private async void PickInstalledApp(object sender, RoutedEventArgs e)
    {
        if (_listApps is null || _cancel != null || sender is not Button button) return;
        AppPicker.PlacementTarget = button;
        AppSearch.Clear();
        AppSearchStatus.Text = L("StatusWaiting");
        AppSearchStatus.Visibility = Visibility.Visible;
        using var load = new CancellationTokenSource();
        _appLoad = load;
        AppPicker.IsOpen = true;
        try
        {
            var apps = await _listApps(_fixedDevice ?? _targets.FirstOrDefault(), load.Token);
            if (load.IsCancellationRequested || !AppPicker.IsOpen || _appLoad != load) return;
            if (button.DataContext is Step { Action: WorkflowAction.Launch })
            {
                var title = L("DeviceHubPanelFilesTab") + " · Apple";
                if (!apps.Any(app => app.IsFiles))
                    title = LocalizationService.Format("FlowUnlistedAppFormat", title);
                _pinnedFiles = new(WorkflowInstalledApp.FilesId, title);
            }
            _installedApps = apps;
            RefreshAppResults();
        }
        catch (Exception error)
        {
            if (load.IsCancellationRequested) return;
            AppPicker.IsOpen = false;
            if (!_closed) Report(LocalizationService.ErrorMessage(error, "MappingControlNotReady"), true);
        }
        finally
        {
            if (_appLoad == load) _appLoad = null;
        }
    }

    private void AppPickerOpened(object sender, EventArgs e) => AppSearch.Focus();

    private void AppPickerClosed(object sender, EventArgs e)
    {
        _appLoad?.Cancel();
        _installedApps = null;
        _pinnedFiles = null;
        AppResults.ItemsSource = null;
        AppPicker.PlacementTarget = null;
    }

    private void FilterApps(object sender, TextChangedEventArgs e)
    {
        AppSearchPlaceholder.Visibility = AppSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshAppResults();
    }

    private void RefreshAppResults()
    {
        if (_installedApps == null) return;
        var query = AppSearch.Text.Trim();
        var filesQuery = WorkflowInstalledApp.IsFilesQuery(query);
        var matches = query.Length == 0 ? _installedApps.AsEnumerable() :
            _installedApps.Where(app => app.Matches(query))
                .OrderByDescending(app => filesQuery && app.IsFiles)
                .ThenByDescending(app => app.Id.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    app.Name.Equals(query, StringComparison.CurrentCultureIgnoreCase));
        // Match every reported alias before collapsing Files rows. Never deduplicate
        // by display name: third-party file managers can have the same title.
        var results = new List<AppResult>();
        var showFiles = WorkflowInstalledApp.MatchesFiles(query);
        foreach (var app in matches)
        {
            if (_pinnedFiles != null && app.IsFiles)
                showFiles = true;
            else
                results.Add(new(app.Id, app.DisplayName));
        }
        if (showFiles && _pinnedFiles != null) results.Insert(0, _pinnedFiles);
        AppResults.ItemsSource = results;
        AppSearchStatus.Text = L("DeviceHubPanelNoResults");
        AppSearchStatus.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (results.Count == 0) return;
        AppResults.SelectedIndex = 0;
        AppResults.ScrollIntoView(results[0]);
    }

    private void AppPickerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) AppPicker.IsOpen = false;
        else if (e.Key == Key.Enter) ChooseApp();
        else if (e.Key is Key.Up or Key.Down && AppResults.Items.Count > 0)
        {
            AppResults.SelectedIndex = Math.Clamp(AppResults.SelectedIndex + (e.Key == Key.Up ? -1 : 1),
                0, AppResults.Items.Count - 1);
            AppResults.ScrollIntoView(AppResults.SelectedItem);
        }
        else return;
        e.Handled = true;
    }

    private void AppResultClicked(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(AppResults, e.OriginalSource as DependencyObject) is ListBoxItem { IsSelected: true })
            ChooseApp();
    }

    private void ChooseApp()
    {
        if (_cancel != null || AppResults.SelectedValue is not string id ||
            AppPicker.PlacementTarget is not Button { DataContext: Step step }) return;
        AppPicker.IsOpen = false;
        var index = Steps.Items.IndexOf(step);
        if (index < 0) return;
        var items = Entries;
        items[index] = items[index] with { Value = id };
        SetSteps(items, index);
    }
}
