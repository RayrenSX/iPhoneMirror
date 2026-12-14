using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Windows;

public partial class PreviewFileTransferWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private sealed record SharedApp(string Name, string BundleId);

    private readonly Func<string?, string?, CancellationToken, Task<JsonElement>> _request;
    private readonly string[] _files;
    private readonly Func<bool> _isCurrent;
    private readonly string? _deviceKey;
    private readonly CancellationTokenSource _loading = new();
    private CancellationTokenSource? _transferCancellation;
    private bool _sending;
    private bool _retry;
    private int _sent;
    internal bool UseAirDrop { get; private set; }

    internal PreviewFileTransferWindow(string deviceName, string[] files, int skipped, Func<bool> isCurrent,
        Func<string?, string?, CancellationToken, Task<JsonElement>> request, string? deviceId = null, bool allowAirDrop = true)
    {
        _request = request;
        _files = files;
        _isCurrent = isCurrent;
        _deviceKey = string.IsNullOrWhiteSpace(deviceId) ? null : AppleDeviceIdentity.Key(deviceId);
        InitializeComponent();
        AirDropButton.Visibility = allowAirDrop && (Application.Current as App)?.UpdateSettings.UseNekoDropForFileDrops == true
            ? Visibility.Visible : Visibility.Collapsed;
        AirDropButton.IsEnabled = files.Length > 0;
        TargetText.Text = LocalizationService.Format("PreviewFilesTarget", deviceName, files.Length);
        FileNames.ItemsSource = files.Take(4).Select(Path.GetFileName);
        RemainingFiles.Visibility = files.Length > 4 ? Visibility.Visible : Visibility.Collapsed;
        if (files.Length > 4)
            RemainingFiles.Text = LocalizationService.Format("PreviewFilesMore", files.Length - 4);
        SkippedText.Visibility = skipped > 0 && files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (skipped > 0 && files.Length > 0)
            SkippedText.Text = LocalizationService.Format("PreviewFilesSkipped", skipped);
        ContentRendered += LoadDestinations;
        Closing += (_, e) =>
        {
            if (!_sending) return;
            e.Cancel = true;
            CancelTransfer();
        };
        Closed += (_, _) => { _loading.Cancel(); _loading.Dispose(); };
    }

    private async void LoadDestinations(object? sender, EventArgs e)
    {
        ContentRendered -= LoadDestinations;
        var cancellation = _loading.Token;
        try
        {
            if (_files.Length == 0)
            {
                StatusText.Text = LocalizationService.Get("PreviewFilesNoFiles");
                return;
            }
            StatusText.Text = LocalizationService.Get("PreviewFilesLoading");
            var apps = await GetDestinationsAsync(cancellation);
            Destination.ItemsSource = apps;
            Destination.IsEnabled = apps.Length > 0;
            var previous = _deviceKey is not null && Application.Current is App app
                ? app.UpdateSettings.LastSharedDocumentAppByDevice.GetValueOrDefault(_deviceKey) : null;
            Destination.SelectedItem = apps.Length == 1 ? apps[0] : apps.FirstOrDefault(item => item.BundleId == previous);
            StatusText.Text = LocalizationService.Get(Destination.SelectedItem is not null ? "PreviewFilesSharedDocuments" :
                apps.Length == 0 ? "PreviewFilesNoApps" : "PreviewFilesChooseApp");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested) StatusText.Text = ErrorText(error);
        }
    }

    private async Task<SharedApp[]> GetDestinationsAsync(CancellationToken cancellation)
    {
        CheckTarget();
        var result = await _request(null, null, cancellation);
        cancellation.ThrowIfCancellationRequested();
        CheckTarget();
        return result.GetProperty("apps").EnumerateArray().Select(item => new SharedApp(
            item.GetProperty("name").GetString()!, item.GetProperty("bundleId").GetString()!)).ToArray();
    }

    private void RememberDestination(string bundleId)
    {
        if (_deviceKey is null || Application.Current is not App app) return;
        var previous = app.UpdateSettings.LastSharedDocumentAppByDevice;
        if (previous.GetValueOrDefault(_deviceKey) == bundleId) return;
        var updated = UpdateSettings.CopyDeviceSettings(previous);
        updated[_deviceKey] = bundleId;
        app.TrySetUpdatePreference(s => s.LastSharedDocumentAppByDevice, (s, v) => s.LastSharedDocumentAppByDevice = v, updated);
    }

    private void CheckTarget()
    {
        if (!_isCurrent()) throw new InvalidOperationException(LocalizationService.Get("PreviewFilesConnectionUnavailable"));
    }

    private void DestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        SendButton.IsEnabled = !_sending && Destination.SelectedItem is SharedApp;
        if (SendButton.IsEnabled)
            StatusText.Text = LocalizationService.Get("PreviewFilesSharedDocuments");
    }

    private async void SendClick(object sender, RoutedEventArgs e)
    {
        if (_sending || _sent == _files.Length || Destination.SelectedItem is not SharedApp app) return;
        _sending = true;
        using var cancellation = new CancellationTokenSource();
        _transferCancellation = cancellation;
        Destination.IsEnabled = false;
        SendButton.IsEnabled = false;
        SendButton.Visibility = Visibility.Collapsed;
        AirDropButton.IsEnabled = false;
        CloseButton.SetResourceReference(ContentProperty, "PreviewFilesStop");
        CloseButton.Focus();
        StatusText.Visibility = Visibility.Collapsed;
        TransferPanel.Visibility = Visibility.Visible;
        TransferTitle.Text = LocalizationService.Get("PreviewFilesSending");
        Progress.Maximum = _files.Length;
        CurrentFile.Visibility = Visibility.Visible;
        CurrentFile.Text = Path.GetFileName(_files[_sent]);
        UpdateTransferCount(_sent);
        try
        {
            if (_retry)
            {
                var available = await GetDestinationsAsync(cancellation.Token);
                if (!available.Any(item => item.BundleId == app.BundleId))
                    throw new InvalidOperationException(LocalizationService.Format("PreviewFilesRetryAppMissing", app.Name));
            }
            while (_sent < _files.Length)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                CheckTarget();
                var file = _files[_sent];
                var fileName = Path.GetFileName(file);
                CurrentFile.Text = fileName;
                if (!File.Exists(file))
                    throw new InvalidOperationException(LocalizationService.Format("PreviewFilesSourceUnavailable", fileName));
                await _request(app.BundleId, file, cancellation.Token);
                UpdateTransferCount(++_sent);
                if (_sent == 1) RememberDestination(app.BundleId);
            }
            TransferTitle.Text = LocalizationService.Get("PreviewFilesComplete");
            Progress.SetResourceReference(ForegroundProperty, "SuccessBrush");
            StatusText.Text = LocalizationService.Format("PreviewFilesSent", _sent, app.Name);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            TransferTitle.Text = LocalizationService.Get("PreviewFilesStopped");
            StatusText.Text = LocalizationService.Format("PreviewFilesCancelled", _sent, _files.Length);
        }
        catch (Exception error)
        {
            TransferTitle.Text = LocalizationService.Get("PreviewFilesIncomplete");
            StatusText.Text = LocalizationService.Format("PreviewFilesFailed", _sent, _files.Length, ErrorText(error));
        }
        finally
        {
            _sending = false;
            _transferCancellation = null;
            CloseButton.IsEnabled = HeaderClose.IsEnabled = true;
            CloseButton.SetResourceReference(ContentProperty, "Close");
            CurrentFile.Visibility = Visibility.Collapsed;
            StatusText.Visibility = Visibility.Visible;
            if (_sent < _files.Length)
            {
                _retry = true;
                SendButton.SetResourceReference(ContentProperty, "PreviewFilesRetryRemaining");
                SendButton.SetResourceReference(ToolTipProperty, "PreviewFilesRetryHint");
                SendButton.IsEnabled = true;
                SendButton.Visibility = Visibility.Visible;
            }
        }
    }

    private void UpdateTransferCount(int sent)
    {
        Progress.Value = sent;
        TransferCount.Text = LocalizationService.Format("PreviewFilesTransferCount", sent, _files.Length);
    }

    private static string ErrorText(Exception error) => error switch
    {
        AutomationException { Code: "PREVIEW_FILES_CONTROL_REQUIRED" } =>
            LocalizationService.Get("PreviewFilesControlRequired"),
        AutomationException { Code: "PREVIEW_FILES_BINDING_REQUIRED" } =>
            LocalizationService.Get("PreviewFilesBindingRequired"),
        AutomationException { Code: "CONTROL_NOT_AVAILABLE" or "apple_device_not_found" or "apple_device_connection_timeout" } =>
            LocalizationService.Get("PreviewFilesConnectionUnavailable"),
        AutomationException { Code: "FILE_IMPORT_FAILED" } =>
            LocalizationService.Get("DeviceHubPanelFileImportFailed"),
        AutomationException { Code: "apple_device_not_trusted" } =>
            LocalizationService.Get("UsbControlFailureNotTrusted"),
        AutomationException { Code: "CONTROL_LOCKED" or "MANAGEMENT_BUSY" } =>
            LocalizationService.Get("DeviceHubPanelBusyHint"),
        _ => error.Message,
    };

    private void CancelTransfer()
    {
        CloseButton.IsEnabled = HeaderClose.IsEnabled = false;
        TransferTitle.Text = LocalizationService.Get("PreviewFilesCancelling");
        _transferCancellation?.Cancel();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private void AirDropClick(object sender, RoutedEventArgs e)
    {
        if (_sending || !AirDropButton.IsVisible || _files.Length == 0 || (Application.Current as App)?.UpdateSettings.UseNekoDropForFileDrops != true) return;
        UseAirDrop = true;
        Close();
    }
}
