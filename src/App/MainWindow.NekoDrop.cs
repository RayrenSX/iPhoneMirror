using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.Windows;
using Microsoft.Win32;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private bool CanUseDeviceNekoDrop(DeviceViewModel? device) =>
        !_bossKeyHidden && !_shutdownStarted && UseNekoDropForFileDrops &&
        device is { IsMediaCast: false } && _viewModel.Devices.Contains(device);

    private static FileTransferMethod CurrentFileTransfer =>
        (Application.Current as App)?.UpdateSettings.FileTransfer ?? FileTransferMethod.SharedDocuments;
    private static bool UseNekoDropForFileDrops => CurrentFileTransfer == FileTransferMethod.NekoDrop;

    private void OnDeviceNekoDropClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || ItemsControl.ItemsControlFromItemContainer(item) is not MenuItem group ||
            ItemsControl.ItemsControlFromItemContainer(group) is not ContextMenu menu ||
            DeviceMenuTarget(menu) is not { } device) return;
        switch (item.Tag)
        {
            case "Send": OpenNekoDrop(device); break;
            case "Receive": OpenNekoDrop(device, []); break;
            case "History": OpenNekoDrop(device, [], showHistory: true); break;
        }
    }

    private bool HandleDeviceFileDrop(DragEventArgs e, bool drop)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return false;
        var row = ItemsControl.ContainerFromElement(DeviceListBox, e.OriginalSource as DependencyObject) as ListBoxItem;
        var device = row?.DataContext as DeviceViewModel;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (device is not { IsMediaCast: false } || _bossKeyHidden || _shutdownStarted || _previewFileDropOpen ||
            !e.AllowedEffects.HasFlag(DragDropEffects.Copy) ||
            !_viewModel.IsDeviceHubReady(device)) return true;
        if (drop)
        {
            if (e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] { Length: > 0 } paths) return true;
            bool Current() => !_mappingClosing && !_shutdownStarted && !_bossKeyHidden && _viewModel.Devices.Contains(device);
            if (!QueueFileTransfer(device, _windowSource?.Handle ?? 0, paths, Current, fromCard: true)) return true;
        }
        e.Effects = DragDropEffects.Copy;
        return true;
    }

    private void OnNekoDropSettingsLoaded(object sender, RoutedEventArgs e) => RefreshNekoDropSettings();

    private void RefreshNekoDropSettings()
    {
        var settings = ((App)Application.Current).UpdateSettings;
        NekoDropPathPanel.Visibility = UseNekoDropForFileDrops ? Visibility.Visible : Visibility.Collapsed;
        var safari = CurrentFileTransfer == FileTransferMethod.Safari;
        SafariTransferButton.Visibility = safari ? Visibility.Visible : Visibility.Collapsed;
        FileDropBehaviorPicker.SelectedItem = safari ? SafariDropOption :
            UseNekoDropForFileDrops ? NekoDropOption : SharedFilesDropOption;
        FileDropBehaviorHint.SetResourceReference(TextBlock.TextProperty,
            safari ? "LanHelp" : UseNekoDropForFileDrops ? "FileDropNekoHint" : "FileDropSharedHint");
        if (!UseNekoDropForFileDrops) return;
        var path = NekoDropClient.FindExecutable(settings.NekoDropExecutablePath);
        if (path is not null) NekoDropPathLabel.Text = path;
        else if (!string.IsNullOrWhiteSpace(settings.NekoDropExecutablePath))
            NekoDropPathLabel.Text = LocalizationService.Format("NekoDropInvalidPath", settings.NekoDropExecutablePath, NekoDropClient.MinimumVersion);
        else NekoDropPathLabel.SetResourceReference(TextBlock.TextProperty, "NekoDropMissing");
    }

    private void OnFileDropBehaviorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Application.Current is not App app ||
            FileDropBehaviorPicker?.SelectedItem is not ComboBoxItem option) return;
        var method = option == SafariDropOption ? FileTransferMethod.Safari :
            option == NekoDropOption ? FileTransferMethod.NekoDrop : FileTransferMethod.SharedDocuments;
        if (method == app.UpdateSettings.FileTransfer) return;
        if (!app.TrySetUpdatePreference(s => s.FileTransfer, (s, value) => s.FileTransfer = value, method))
            AppPromptWindow.Inform(LocalizationService.Get("FileDropBehavior"), LocalizationService.Get("SetupSaveFailed"), this);
        RefreshNekoDropSettings();
    }

    private void SaveNekoDropSetting<T>(Func<UpdateSettings, T> read, Action<UpdateSettings, T> write, T value)
    {
        if (!((App)Application.Current).TrySetUpdatePreference(read, write, value))
            AppPromptWindow.Inform(LocalizationService.Get("AirDropTitle"), LocalizationService.Get("SetupSaveFailed"), this);
        RefreshNekoDropSettings();
    }

    private void OnNekoDropAutoClick(object sender, RoutedEventArgs e) =>
        SaveNekoDropSetting(s => s.NekoDropExecutablePath, (s, value) => s.NekoDropExecutablePath = value, "");

    private void OnNekoDropBrowseClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = LocalizationService.Get("NekoDropBrowse"), Filter = "NekoDrop (nekodrop.exe)|nekodrop.exe" };
        if (picker.ShowDialog(this) != true) return;
        if (NekoDropClient.FindExecutable(picker.FileName) is null)
        {
            AppPromptWindow.Inform("NekoDrop", LocalizationService.Format("NekoDropInvalidPath", picker.FileName, NekoDropClient.MinimumVersion), this);
            return;
        }
        SaveNekoDropSetting(s => s.NekoDropExecutablePath, (s, value) => s.NekoDropExecutablePath = value, picker.FileName);
    }

    private void OpenNekoDrop(DeviceViewModel device, IReadOnlyList<string>? files = null, bool showHistory = false)
    {
        if (!CanUseDeviceNekoDrop(device)) return;
        var title = LocalizationService.Get("AirDropTitle");
        try
        {
            var configured = ((App)Application.Current).UpdateSettings.NekoDropExecutablePath;
            var executable = NekoDropClient.FindExecutable(configured);
            if (executable is null)
            {
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    AppPromptWindow.Inform(title, LocalizationService.Format("NekoDropInvalidPath", configured, NekoDropClient.MinimumVersion), this);
                    return;
                }
                var message = LocalizationService.Format("AirDropOpenRelease", NekoDropClient.MinimumVersion);
                if (AppPromptWindow.Confirm(title, message, this))
                {
                    using var browser = Process.Start(new ProcessStartInfo(NekoDropClient.ReleasePage) { UseShellExecute = true });
                }
                return;
            }

            if (files is null)
            {
                var picker = new OpenFileDialog
                {
                    Title = LocalizationService.Get("PreviewFilesPick"), Multiselect = true, CheckFileExists = true,
                };
                if (picker.ShowDialog(this) != true) return;
                files = picker.FileNames;
            }

            // --send has no target argument. Never present the selected device as the recipient.
            if (files.Count > 0 && !AppPromptWindow.ConfirmDestructive(title,
                    LocalizationService.Format("AirDropConfirmFiles", files.Count),
                    LocalizationService.Get("NekoDropHandOff"), this)) return;
            if (!CanUseDeviceNekoDrop(device)) return;
            // Files can disappear while the recipient confirmation is open.
            // Never hand off a partial batch to an external sender.
            if (files.Any(path => !System.IO.File.Exists(path)))
            {
                AppPromptWindow.Inform(title, LocalizationService.Get("NekoDropFilesOnly"), this);
                return;
            }
            using var process = Process.Start(NekoDropClient.CreateStartInfo(executable, files, showHistory));
            if (process is null) AppPromptWindow.Inform(title, LocalizationService.Get("AirDropLaunchFailed"), this);
        }
        catch (Exception error)
        {
            DiagnosticLogger.Error("airdrop", "nekodrop_launch_failed", ("error_type", error.GetType().Name));
            AppPromptWindow.Inform(title, LocalizationService.Get("AirDropLaunchFailed"), this);
        }
    }
}
