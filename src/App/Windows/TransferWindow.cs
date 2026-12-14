using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using Microsoft.Win32;

namespace IPhoneMirror.App.Windows;

internal partial class TransferWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private LanTransferService? _service;
    private bool _closing, _busy, _expired;
    private readonly ClipboardSyncState _textSync;
    private readonly System.Windows.Threading.DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private Task? _stop;
    private static string L(string key) => LocalizationService.Get(key);
    private bool Live => !_closing && _service is { Address.Length: > 0 } host && DateTimeOffset.UtcNow < host.ExpiresAt;

    private readonly string? _storageRoot;

    internal TransferWindow(string? storageRoot = null)
    {
        _storageRoot = storageRoot;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 20);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);
        _textSync = new ClipboardSyncState(text => Clipboard.SetDataObject(text, true), GetClipboardSequenceNumber,
            (_, source) => Live && _automatic.IsChecked == true && ReferenceEquals(_service, source), (_, _, _) => { });
        _textSync.SelectDevice("lan-transfer");
        _clock.Tick += (_, _) => CheckSession();
        ReloadAddresses(this, new());
        Closed += async (_, _) => await StopAsync();
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    internal Task StopAsync()
    {
        _closing = true;
        _clock.Stop();
        _textSync.Stop();
        return _stop ??= DisconnectAsync();
    }

    private async Task DisconnectAsync()
    {
        _clock.Stop();
        var host = _service;
        _service = null;
        _link.Clear();
        _code.Text = "";
        _automatic.IsChecked = false;
        if (host == null) return;
        try { await host.DisposeAsync(); }
        catch (Exception error) { DiagnosticLogger.Exception("transfer", "shutdown_failed", error); }
    }

    private void ReloadAddresses(object sender, RoutedEventArgs args)
    {
        if (_busy || Live) return;
        var selected = _addresses.SelectedItem;
        _addresses.Items.Clear();
        try
        {
            foreach (var ip in LanTransferService.GetAddresses()) _addresses.Items.Add(ip);
            if (_addresses.Items.Count > 0)
                _addresses.SelectedIndex = selected == null ? 0 : Math.Max(0, _addresses.Items.IndexOf(selected));
            _status.Text = _addresses.SelectedItem == null ? L("TransferNoNetwork") : "";
        }
        catch (Exception error) { Error(error); }
        UpdateState();
    }

    private void Error(Exception error)
    {
        if (!_closing) _status.Text = L("TransferError") + " " + error.Message;
    }

    private void InputChanged(object sender, RoutedEventArgs args)
    {
        if (IsLoaded) UpdateState();
    }

    private void UpdateState()
    {
        var live = Live;
        var ready = live && !_busy;
        SessionState.Text = L(live ? _service!.HasPairedBrowser ? "TransferPaired" : "TransferWaiting" :
            _expired ? "TransferExpired" : "TransferIdle");
        if (live && _service!.HasPairedBrowser && _status.Text == L("TransferReady")) _status.Text = "";
        CopyLink.IsEnabled = ready;
        Lifetime.Text = live ? LocalizationService.Format("TransferTimeLeft",
            Math.Max(1, Math.Ceiling((_service!.ExpiresAt - DateTimeOffset.UtcNow).TotalMinutes))) : "";
        _addresses.IsEnabled = !_busy && !live;
        RefreshAddresses.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        RefreshAddresses.IsEnabled = !_busy;
        _start.IsEnabled = !_busy && _addresses.SelectedItem is IPAddress;
        _start.Content = L(live ? "TransferRestart" : "TransferStart");
        EndSession.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        EndSession.IsEnabled = !_busy;
        Connection.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        Connection.IsEnabled = ready;
        _pendingPanel.Visibility = _pending.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _sharePending.IsEnabled = ready && _pending.Items.Count > 0;
        _sharePending.Content = LocalizationService.Format("TransferShareAll", _pending.Items.Count);
        RemoveFromQueue.IsEnabled = !_busy && _pending.SelectedItems.Count > 0;
        ClearQueue.IsEnabled = !_busy;
        ShareText.IsEnabled = ready && _send.Text.Length > 0;
        ShareImage.IsEnabled = ready;
        _automatic.IsEnabled = ready;
        CopyText.IsEnabled = _received.Text.Length > 0;
        OpenFolder.IsEnabled = _files.SelectedItem != null || live;
        _files.Visibility = _files.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CopyImage.IsEnabled = _files.SelectedItem is LanTransferService.SharedFile file &&
            Path.GetExtension(file.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff";
        CopyImage.Visibility = CopyImage.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        SentSummary.Text = live && _service!.OfferedFiles.Count > 0 ?
            LocalizationService.Format("TransferSentCount", _service.OfferedFiles.Count) : "";
    }

    private async void CheckSession()
    {
        if (_closing) return;
        if (!_busy && !Live && _service != null)
        {
            _busy = true;
            _expired = true;
            _status.Text = "";
            await DisconnectAsync();
            _busy = false;
        }
        UpdateState();
    }

    private async void OnStop(object sender, RoutedEventArgs args)
    {
        if (_busy || _closing) return;
        _busy = true;
        UpdateState();
        await DisconnectAsync();
        _expired = _busy = false;
        _status.Text = "";
        UpdateState();
    }

    private async void OnStart(object sender, RoutedEventArgs args)
    {
        if (_closing || _busy || _addresses.SelectedItem is not IPAddress ip) return;
        if (Live && !AppPromptWindow.ConfirmDestructive(Title, L("TransferRestartHint"), L("TransferRestart"), this)) return;
        _busy = true;
        _expired = false;
        _status.Text = L("TransferStarting");
        UpdateState();
        try
        {
            await DisconnectAsync();
            if (_closing) return;
            var host = new LanTransferService(_storageRoot);
            host.TextReceived += text =>
            {
                var sequence = _textSync.CaptureSequence();
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    if (!Live || !ReferenceEquals(_service, host)) return;
                    _received.Text = text;
                    UpdateState();
                    if (_automatic.IsChecked == true)
                    {
                        _textSync.Observe("lan-transfer", host, text, sequence);
                        await _textSync.FlushAsync();
                    }
                    if (ReferenceEquals(_service, host)) _status.Text = L("TransferTextReceived");
                });
            };
            host.FileReceived += file => _ = Dispatcher.InvokeAsync(() =>
            {
                if (_closing || !ReferenceEquals(_service, host)) return;
                _files.Items.Add(file);
                _files.SelectedItem = file;
                _status.Text = L("TransferFileReceived") + " " + file.Name;
                UpdateState();
            });
            try { await host.StartAsync(ip); }
            catch { await host.DisposeAsync(); throw; }
            if (_closing) { await host.DisposeAsync(); return; }
            _service = host;
            _link.Text = host.Address;
            _code.Text = L("TransferPairCode") + " " + host.PairCode;
            _status.Text = L("TransferReady");
            _clock.Start();
        }
        catch (Exception error) { Error(error); }
        finally { _busy = false; UpdateState(); }
    }

    private void CopyAddress(object sender, RoutedEventArgs e)
    {
        if (Live) CopyTextValue(_service!.Address + "/#" + _service.PairCode);
    }

    private void OpenAddress(object sender, RoutedEventArgs e)
    {
        if (Live) Open(_service!.Address + "/#" + _service.PairCode);
    }

    private void ShowFolder(object sender, RoutedEventArgs e)
    {
        var path = _files.SelectedItem is LanTransferService.SharedFile file
            ? Path.GetDirectoryName(file.Path) : _service?.ReceivedDirectory;
        if (path != null) Open(path);
    }

    private void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) { Error(error); }
    }

    private void ReadClipboard(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Clipboard.GetText();
            if (text.Length == 0) { _status.Text = L("ManualClipboardEmpty"); return; }
            _send.Text = text;
            _status.Text = "";
        }
        catch (Exception error) { Error(error); }
    }

    private void CopyReceived(object sender, RoutedEventArgs e) => CopyTextValue(_received.Text);

    private void CopyTextValue(string text)
    {
        try { Clipboard.SetDataObject(text, true); _status.Text = L("ManualTextDone"); }
        catch (Exception error) { Error(error); }
    }

    private void Publish(object sender, RoutedEventArgs e)
    {
        if (!Live) return;
        try { _service!.PublishText(_send.Text); _status.Text = L("TransferRefreshHint"); }
        catch (Exception error) { Error(error); }
    }

    private void QueueKeyDown(object sender, System.Windows.Input.KeyEventArgs args)
    {
        if (args.Key != System.Windows.Input.Key.Delete || !RemoveFromQueue.IsEnabled) return;
        args.Handled = true;
        RemovePending(sender, args);
    }

    private void RemovePending(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        var index = _pending.SelectedIndex;
        if (index < 0) return;
        foreach (var file in _pending.SelectedItems.Cast<FileInfo>().ToArray()) _pending.Items.Remove(file);
        if (_pending.Items.Count > 0) _pending.SelectedIndex = Math.Min(index, _pending.Items.Count - 1);
        UpdateState();
    }

    private void ClearPending(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _pending.Items.Clear();
        UpdateState();
    }

    // A drop is only a selection. Never expose a new file to an already paired
    // browser until the desktop user can review and explicitly share it.
    internal void StageFiles(IEnumerable<string> paths)
    {
        if (_closing) return;
        var existing = _pending.Items.Cast<FileInfo>().Select(file => file.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            {
                _status.Text = L("TransferFilesOnly");
                continue;
            }
            var file = new FileInfo(path);
            if (existing.Add(file.FullName)) _pending.Items.Add(file);
        }
        UpdateState();
        if (_pending.Items.Count > 0 && IsVisible) _pendingPanel.BringIntoView();
    }

    private async void OnSharePending(object sender, RoutedEventArgs args)
    {
        if (_busy || !Live || _service is not { } host) return;
        _busy = true;
        UpdateState();
        try
        {
            foreach (var file in _pending.Items.Cast<FileInfo>().ToArray())
            {
                if (!Live) { _status.Text = L("TransferExpired"); return; }
                _status.Text = L("TransferQueue") + " · " + file.Name;
                await host.OfferFileAsync(file.FullName);
                _pending.Items.Remove(file);
            }
            _status.Text = L("TransferRefreshHint");
        }
        catch (Exception error) { Error(error); }
        finally { _busy = false; CheckSession(); }
    }

    private void OnChooseFiles(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
        if (picker.ShowDialog(this) == true) StageFiles(picker.FileNames);
    }

    private async void OnShareImage(object sender, RoutedEventArgs args)
    {
        if (_busy || !Live || _service is not { } host) return;
        _busy = true;
        UpdateState();
        var temporary = Path.Combine(Path.GetTempPath(), "iPhoneMirror-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            var bitmap = Clipboard.GetImage();
            if (bitmap is null) { _status.Text = L("TransferNoImage"); return; }
            if ((long)bitmap.PixelWidth * bitmap.PixelHeight > 32000000) throw new IOException(L("TransferImageTooLarge"));
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Create(temporary)) encoder.Save(output);
            await host.OfferFileAsync(temporary, "clipboard.png");
            _status.Text = L("TransferRefreshHint");
        }
        catch (Exception error) { _status.Text = L("TransferError") + " " + error.Message; }
        finally
        {
            try { File.Delete(temporary); } catch (Exception error) { Error(error); }
            _busy = false;
            CheckSession();
        }
    }

    private void OnCopyImage(object sender, RoutedEventArgs args)
    {
        if (_files.SelectedItem is not LanTransferService.SharedFile file || !CopyImage.IsEnabled) return;
        try
        {
            var image = LoadImageForClipboard(file.Path, file.Size);
            var data = new DataObject();
            data.SetImage(image);
            Clipboard.SetDataObject(data, true);
            _status.Text = L("ImageDone");
        }
        catch (Exception error) { Error(error); }
    }

    internal static BitmapSource LoadImageForClipboard(string path, long size)
    {
        if (size > 64L * 1024 * 1024) throw new IOException(L("TransferImageTooLarge"));
        using var source = File.OpenRead(path);
        var metadata = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        if ((long)metadata.PixelWidth * metadata.PixelHeight > 32000000) throw new IOException(L("TransferImageTooLarge"));
        var scale = Math.Min(1.0, 4096.0 / Math.Max(metadata.PixelWidth, metadata.PixelHeight));
        source.Position = 0;
        var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = Math.Max(1, (int)(metadata.PixelWidth * scale));
        image.DecodePixelHeight = Math.Max(1, (int)(metadata.PixelHeight * scale));
        image.StreamSource = source; image.EndInit(); image.Freeze();
        return image;
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
