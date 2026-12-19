using IPhoneMirror.UI.Controls;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using Microsoft.Win32;

namespace IPhoneMirror.App.Windows;

public partial class MediaOutputSettingsWindow : IPhoneMirror.UI.Controls.RoundedWindow
{
    private readonly MainViewModel _viewModel;
    private readonly bool _previewOnly;
    private bool _savePromptOpen;
    private bool _discardPromptOpen;
    private readonly HashSet<string> _promptedRecordingPaths = new(StringComparer.OrdinalIgnoreCase);
    private (uint Width, uint Height)? _lastDefaultSize;
    private (uint Width, uint Height)? _lastDefaultCameraSize;
    private readonly CancellationTokenSource _microphoneCancellation = new();
    private bool _microphoneRefreshRunning;
    private IReadOnlyList<MicrophoneDevice> _availableMicrophones = [];
    private (bool Recording, bool Streaming) _activeMicrophoneSlots;
    private string? _idleRecordingMicrophone, _idleStreamingMicrophone;
    private sealed record OutputDraft(string RecordWidth, string RecordHeight, string RecordFps, string RecordBitrate, bool FollowPreview,
        string StreamWidth, string StreamHeight, string StreamBitrate,
        int Protocol, string Destination, string Authorization, string? RecordingMicrophone, string? StreamingMicrophone);
    private readonly Dictionary<string, OutputDraft> _drafts = new(StringComparer.OrdinalIgnoreCase);
    private bool _showingLiveStreamMode;
    private string? _draftSource;

    internal MediaOutputSettingsWindow(MainViewModel viewModel, bool previewOnly = false)
    {
        InitializeComponent();
        StreamFpsBox.Text = "30";
        InterpolatedStreamFpsBox.Text = MediaOutputRequest.InterpolatedStreamRate.ToString();
        StreamInterpolateBox.IsEnabled = !previewOnly;
        UpdateStreamingFields();
        _viewModel = viewModel;
        _previewOnly = previewOnly;
        SetMicrophones([]);
        OutputDeviceBox.IsEnabled = !previewOnly;
        _draftSource = viewModel.SelectedDevice?.Udid;
        DataContext = viewModel;
        RestoreRateDraft();
        RestoreAudioOffsets();
        SynchronizeStreamMode();
        LocalizationService.RefreshWhenLanguageChanges(this, () =>
        {
            FeedbackText.Text = LocalizationService.RefreshText(FeedbackText.Text);
            RefreshMicrophoneChoices();
            if (VirtualCameraCurrentResolutionItem.Content is string caption)
                VirtualCameraCurrentResolutionItem.Content = LocalizationService.RefreshText(caption);
            UpdateStartButtons();
        });
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPreviewOutputDefaults(force: true);
        RestoreRecordingPreferences();
        StreamBitrateBox.Text = "6000";
        VirtualCameraFpsBox.SelectedIndex = 0;
        SynchronizeStreamMode();
        if (_viewModel.IsVirtualCameraOutputRunning) CameraTab.IsSelected = true;
        if (_previewOnly)
        {
            SetFeedback(LocalizationService.Get("DeveloperReadOnlyPreview"));
            UpdateStartButtons();
            return;
        }
        // Re-probe on each opening so a user can install FFmpeg or update PATH
        // without restarting the entire application.
        await RunAsync(() => _viewModel.EnsureMediaOutputCapabilitiesAsync(force: true));
        if (_microphoneCancellation.IsCancellationRequested) return;
        SelectFirstSupportedProtocol();
        UpdateStartButtons();
        await RefreshMicrophonesAsync();
        if (_microphoneCancellation.IsCancellationRequested) return;
        if (!_viewModel.IsRecordingMediaOutput &&
            _viewModel.PendingRecordingPath is not null)
            await PromptToSaveRecordingAsync();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        RememberRateDraft();
        RememberAudioOffsets();
        Loaded -= OnLoaded;
        Closing -= OnClosing;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _microphoneCancellation.Cancel();
        _microphoneCancellation.Dispose();
    }

    private void SwitchOutputDraft()
    {
        var source = _viewModel.SelectedDevice?.Udid;
        if (string.Equals(source, _draftSource, StringComparison.OrdinalIgnoreCase)) return;
        RememberIdleMicrophones();
        RememberRateDraft();
        RememberAudioOffsets();
        if (_draftSource is not null)
            _drafts[_draftSource] = new(RecordWidthBox.Text, RecordHeightBox.Text, RecordFpsBox.Text, RecordBitrateBox.Text,
                RecordFollowPreviewBox.IsChecked == true,
                StreamWidthBox.Text, StreamHeightBox.Text, StreamBitrateBox.Text,
                StreamProtocolBox.SelectedIndex, StreamDestinationBox.Text, StreamAuthorizationBox.Text,
                _idleRecordingMicrophone, _idleStreamingMicrophone);
        _draftSource = source;
        RestoreAudioOffsets();
        SetFeedback("");
        var draft = source is null ? null : _drafts.GetValueOrDefault(source);
        _lastDefaultSize = null;
        ApplyPreviewOutputDefaults(force: true);
        if (draft is not null)
        {
            RecordWidthBox.Text = draft.RecordWidth;
            RecordHeightBox.Text = draft.RecordHeight;
            RecordFpsBox.Text = draft.RecordFps;
            RecordBitrateBox.Text = draft.RecordBitrate;
            RecordFollowPreviewBox.IsChecked = draft.FollowPreview;
            StreamWidthBox.Text = draft.StreamWidth;
            StreamHeightBox.Text = draft.StreamHeight;
            StreamProtocolBox.SelectedIndex = draft.Protocol;
        }
        else
        {
            RestoreRecordingPreferences();
            SelectFirstSupportedProtocol();
        }
        _showingLiveStreamMode = false;
        RestoreRateDraft();
        SynchronizeStreamMode();
        StreamBitrateBox.Text = draft?.StreamBitrate ?? "6000";
        StreamDestinationBox.Text = draft?.Destination ?? "";
        StreamAuthorizationBox.Text = draft?.Authorization ?? "";
        _idleRecordingMicrophone = draft?.RecordingMicrophone;
        _idleStreamingMicrophone = draft?.StreamingMicrophone;
        ApplyMicrophoneChoices();
    }

    private void RestoreRecordingPreferences()
    {
        var saved = MainViewModel.SavedRecordingFor(_draftSource);
        if (saved is not null)
        {
            RecordWidthBox.Text = saved.Width.ToString();
            RecordHeightBox.Text = saved.Height.ToString();
            if (!_viewModel.IsRecordingMediaOutput)
                RecordOffsetBox.Text = saved.AudioOffsetMs.ToString();
        }
        RecordFpsBox.Text = (saved?.FrameRate ?? 30).ToString();
        RecordBitrateBox.Text = (saved?.BitrateKbps ?? 6000).ToString();
        RecordFollowPreviewBox.IsChecked = saved?.FollowPreview ?? false;
    }

    private bool CanEditRecordingPreferences => !_previewOnly && _draftSource is not null &&
        !_viewModel.IsRecordingMediaOutput && !_viewModel.IsMediaOutputTransitioning;

    private void OnSaveRecordingPreferences(object sender, RoutedEventArgs e)
    {
        if (!CanEditRecordingPreferences) return;
        var follow = RecordFollowPreviewBox.IsChecked == true;
        if (!TryReadOutputSettings(RecordWidthBox, RecordHeightBox, RecordFpsBox, RecordBitrateBox,
                out var width, out var height, out var fps, out var bitrate, follow) ||
            !TryReadAudioOffset(RecordOffsetBox, out var offset)) return;
        // Preserve the manual rate behind the variable-rate control.
        if (follow && (!int.TryParse(RecordFpsBox.Text, out fps) || fps is < 10 or > 60))
            fps = MainViewModel.SavedRecordingFor(_draftSource)?.FrameRate ?? 30;
        if (StoreRecordingPreferences(new(width, height, fps, bitrate, follow, offset)))
            RestoreRecordingPreferences();
    }

    private void OnResetRecordingPreferences(object sender, RoutedEventArgs e)
    {
        if (!CanEditRecordingPreferences || !StoreRecordingPreferences(null)) return;
        var size = _viewModel.SuggestedMediaOutputSize();
        RecordWidthBox.Text = size.Width.ToString();
        RecordHeightBox.Text = size.Height.ToString();
        RecordOffsetBox.Text = "0";
        RememberAudioOffsets();
        RestoreRecordingPreferences();
    }

    private bool StoreRecordingPreferences(RecordingPreferences? preferences)
    {
        if (Application.Current is not App app || _draftSource is not { } source) return false;
        var updated = UpdateSettings.CopyDeviceSettings(app.UpdateSettings.RecordingByDevice);
        if (preferences is null) updated.Remove(source);
        else updated[source] = preferences;
        var saved = app.TrySetUpdatePreference(settings => settings.RecordingByDevice,
            (settings, value) => settings.RecordingByDevice = value, updated);
        SetFeedback(LocalizationService.Get(!saved ? "SetupSaveFailed" :
            preferences is null ? "RecordingPreferencesReset" : "RecordingPreferencesSaved"),
            saved ? StatusTone.Success : StatusTone.Error);
        return saved;
    }

    private void RememberRateDraft()
    {
        if (!_previewOnly && !_showingLiveStreamMode && _draftSource is { } source)
            _viewModel.StoreStreamRateDraft(source, StreamFpsBox.Text, StreamInterpolateBox.IsChecked == true);
    }

    private void RememberAudioOffsets()
    {
        if (!_previewOnly && _draftSource is { } source)
            _viewModel.StoreAudioOffsets(source, RecordOffsetBox.Text, StreamOffsetBox.Text);
    }

    private void RestoreAudioOffsets()
    {
        var offsets = _viewModel.ReadAudioOffsets(_draftSource);
        RecordOffsetBox.Text = offsets.Recording;
        StreamOffsetBox.Text = offsets.Streaming;
    }

    private bool TryReadAudioOffset(TextBox box, out int value)
    {
        if (int.TryParse(box.Text.Replace('\u2212', '-'), out value) &&
            value is >= -MediaOutputRequest.MaxAudioOffsetMs and <= MediaOutputRequest.MaxAudioOffsetMs)
        {
            RememberAudioOffsets();
            return true;
        }
        SetFeedback(LocalizationService.Get("OutputAudioOffsetInvalid"), StatusTone.Warning);
        box.Focus();
        box.SelectAll();
        return false;
    }

    private void RestoreRateDraft()
    {
        var draft = _viewModel.ReadStreamRateDraft(_draftSource);
        StreamFpsBox.Text = draft.FrameRate;
        StreamInterpolateBox.SetCurrentValue(CheckBox.IsCheckedProperty, draft.Interpolate);
    }

    private void SynchronizeStreamMode()
    {
        if (_viewModel.CurrentStreamingMode is { } mode)
        {
            if (!_showingLiveStreamMode) RememberRateDraft();
            _showingLiveStreamMode = true;
            StreamInterpolateBox.SetCurrentValue(CheckBox.IsCheckedProperty, mode.InterpolateStream);
            if (!mode.InterpolateStream) StreamFpsBox.Text = mode.FrameRate.ToString();
            else InterpolatedStreamFpsBox.Text = mode.FrameRate.ToString();
        }
        else if (_showingLiveStreamMode)
        {
            _showingLiveStreamMode = false;
            RestoreRateDraft();
        }

        var editable = !_previewOnly && !_viewModel.IsStreamingMediaOutput && !_viewModel.IsMediaOutputTransitioning;
        StreamInterpolateBox.IsEnabled = editable;
        StreamFpsBox.IsReadOnly = !editable;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedDevice)) SwitchOutputDraft();
        if (e.PropertyName is nameof(MainViewModel.IsRecordingMediaOutput) or nameof(MainViewModel.IsStreamingMediaOutput) &&
            _activeMicrophoneSlots != (_viewModel.IsRecordingMediaOutput, _viewModel.IsStreamingMediaOutput) &&
            string.Equals(_draftSource, _viewModel.SelectedDevice?.Udid, StringComparison.OrdinalIgnoreCase))
            RefreshMicrophoneChoices();
        if (e.PropertyName is nameof(MainViewModel.MediaOutputStatus) or nameof(MainViewModel.MediaOutputTone) &&
            _viewModel.MediaOutputTone == "Failed")
            SetFeedback(_viewModel.MediaOutputStatus, StatusTone.Error);
        else if (e.PropertyName == nameof(MainViewModel.MediaOutputTone))
            SetFeedback("");
        if (e.PropertyName is nameof(MainViewModel.CanStartMediaOutput) or
            nameof(MainViewModel.CanRecordMediaOutput) or
            nameof(MainViewModel.CanStartRecording) or
            nameof(MainViewModel.CanStartStreaming) or
            nameof(MainViewModel.CurrentSessionHandle) or
            nameof(MainViewModel.IsMediaCasting) or
            nameof(MainViewModel.IsMediaCastSelected) or
            nameof(MainViewModel.IsAudioOnlyAirPlay) or
            nameof(MainViewModel.MediaOutputTone) or
            nameof(MainViewModel.MediaOutputCapabilitiesText) or
            nameof(MainViewModel.CanStreamRtmp) or
            nameof(MainViewModel.CanStreamSrt) or
            nameof(MainViewModel.CanStreamWhip) or
            nameof(MainViewModel.CanUseVirtualCamera) or
            nameof(MainViewModel.CanInstallVirtualCamera) or
            nameof(MainViewModel.CanUninstallVirtualCamera) or
            nameof(MainViewModel.VirtualCameraStartVisibility) or
            nameof(MainViewModel.VirtualCameraInstallVisibility) or
            nameof(MainViewModel.CanStopMediaOutput) or
            nameof(MainViewModel.IsRecordingMediaOutput) or
            nameof(MainViewModel.IsStreamingMediaOutput) or
            nameof(MainViewModel.IsMediaOutputTransitioning) or
            nameof(MainViewModel.IsVirtualCameraOutputRunning) or
            nameof(MainViewModel.CanDiscardRecording))
            UpdateStartButtons();
        if (e.PropertyName == nameof(MainViewModel.SourceVideoHeight) &&
            !_viewModel.IsMediaOutputRunning)
            ApplyPreviewOutputDefaults(force: false);
        if (e.PropertyName == nameof(MainViewModel.IsRecordingMediaOutput) &&
            !_viewModel.IsRecordingMediaOutput && _viewModel.PendingRecordingPath is { } pending)
            _ = Dispatcher.BeginInvoke(async () =>
            {
                if (string.Equals(pending, _viewModel.PendingRecordingPath, StringComparison.OrdinalIgnoreCase))
                    await PromptToSavePathAsync(pending, false);
            });
    }

    private void ApplyPreviewOutputDefaults(bool force)
    {
        if (!IsLoaded && !force) return;
        var size = _viewModel.SuggestedMediaOutputSize();
        var cameraSize = _viewModel.SuggestedVirtualCameraSize();
        var previous = _lastDefaultSize;
        var updateRecording = force || MainViewModel.SavedRecordingFor(_draftSource) is null && (previous is null ||
            (RecordWidthBox.Text == previous.Value.Width.ToString() &&
             RecordHeightBox.Text == previous.Value.Height.ToString()));
        var updateStreaming = force || previous is null ||
            (StreamWidthBox.Text == previous.Value.Width.ToString() &&
             StreamHeightBox.Text == previous.Value.Height.ToString());
        var previousResolution = _lastDefaultCameraSize is { } previousCamera
            ? $"{previousCamera.Width}x{previousCamera.Height}" : null;
        var selectedResolution =
            (VirtualCameraResolutionBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var updateVirtualCamera = force || previous is null ||
            string.Equals(selectedResolution, previousResolution,
                StringComparison.OrdinalIgnoreCase);

        if (updateRecording)
        {
            RecordWidthBox.Text = size.Width.ToString();
            RecordHeightBox.Text = size.Height.ToString();
        }
        if (updateStreaming)
        {
            StreamWidthBox.Text = size.Width.ToString();
            StreamHeightBox.Text = size.Height.ToString();
        }
        SelectVirtualCameraResolution(cameraSize.Width, cameraSize.Height,
            updateVirtualCamera);
        _lastDefaultSize = size;
        _lastDefaultCameraSize = cameraSize;
    }

    private void SelectVirtualCameraResolution(uint width, uint height,
        bool updateSelection)
    {
        var value = $"{width}x{height}";
        var preset = VirtualCameraResolutionBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => !ReferenceEquals(
                    item, VirtualCameraCurrentResolutionItem) &&
                string.Equals(item.Tag as string, value,
                    StringComparison.OrdinalIgnoreCase));
        if (preset is not null)
        {
            VirtualCameraCurrentResolutionItem.Visibility = Visibility.Collapsed;
            if (updateSelection) VirtualCameraResolutionBox.SelectedItem = preset;
            return;
        }

        VirtualCameraCurrentResolutionItem.Tag = value;
        VirtualCameraCurrentResolutionItem.Content = LocalizationService.Format(
            "CurrentPreviewResolutionFormat", width, height);
        VirtualCameraCurrentResolutionItem.Visibility = Visibility.Visible;
        if (updateSelection)
            VirtualCameraResolutionBox.SelectedItem =
                VirtualCameraCurrentResolutionItem;
    }

    private void OnStreamProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WhipAuthorizationFields is null) return;
        UpdateStreamingFields();
        UpdateStartButtons();
    }

    private void UpdateStreamingFields()
    {
        var address = StreamProtocolBox.SelectedIndex switch
        {
            1 => "StreamSrtAddress",
            2 => "StreamWhipAddress",
            _ => "StreamRtmpAddress",
        };
        StreamAddressLabel.SetResourceReference(TextBlock.TextProperty, address);
        StreamAddressHint.Text = StreamProtocolBox.SelectedIndex switch
        {
            1 => "srt://…",
            2 => "https://…",
            _ => "rtmp://…",
        };
        StreamDestinationBox.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, address);
        WhipAuthorizationFields.Visibility = StreamProtocolBox.SelectedIndex == 2
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOutputTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, OutputTabs)) UpdateStartButtons();
    }

    private void OnFooterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateFooterLayout();
    }

    private void UpdateFooterLayout()
    {
        if (OutputFooter is null || OutputActions is null || OutputFeedback is null) return;
        var fontSize = (double)FindResource("BodyFontSize");
        var stack = OutputFooter.ActualWidth < Math.Max(460, fontSize * 24);
        Grid.SetRow(OutputActions, stack ? 1 : 0);
        Grid.SetColumn(OutputActions, stack ? 0 : 1);
        Grid.SetColumnSpan(OutputActions, stack ? 2 : 1);
        Grid.SetColumnSpan(OutputFeedback, stack ? 2 : 1);
        OutputActions.Margin = stack ? new Thickness(0, 6, 0, 0) : new Thickness(12, 0, 0, 0);
    }

    private void SelectFirstSupportedProtocol()
    {
        if (SelectedProtocolSupported()) return;
        StreamProtocolBox.SelectedItem = new[]
        {
            RtmpProtocolItem,
            SrtProtocolItem,
            WhipProtocolItem,
        }.FirstOrDefault(item => item.IsEnabled);
    }

    private void UpdateStartButtons()
    {
        if (!IsLoaded) return;
        var pendingRecording = _viewModel.CanDiscardRecording;
        RecoverRecordingButton.Visibility = !_previewOnly && _viewModel.RecoveredRecordingPath is not null
            ? Visibility.Visible : Visibility.Collapsed;
        StartRecordingButton.SetResourceReference(ContentControl.ContentProperty,
            _viewModel.IsRecordingMediaOutput ? "StopRecordingOnly" : pendingRecording ? "RecordSaveTitle" : "StartRecording");
        StartStreamingButton.SetResourceReference(ContentControl.ContentProperty,
            _viewModel.IsStreamingMediaOutput ? "StopStreamingOnly" : "StartStreaming");
        StartVirtualCameraButton.SetResourceReference(ContentControl.ContentProperty,
            _viewModel.IsVirtualCameraOutputRunning ? "StopVirtualCamera" : "StartVirtualCamera");
        StartRecordingButton.IsEnabled = !_previewOnly && (_viewModel.IsRecordingMediaOutput
            ? _viewModel.CanStopRecording : pendingRecording || _viewModel.CanStartRecording && _viewModel.CanRecordMediaOutput);
        StartStreamingButton.IsEnabled = !_previewOnly && (_viewModel.IsStreamingMediaOutput
            ? _viewModel.CanStopStreaming : _viewModel.CanStartStreaming && SelectedProtocolSupported());
        RecordOffsetBox.IsEnabled = !_previewOnly && _viewModel.CanStartRecording;
        SaveRecordingPreferencesButton.IsEnabled = ResetRecordingPreferencesButton.IsEnabled = CanEditRecordingPreferences;
        StreamOffsetBox.IsEnabled = !_previewOnly && _viewModel.CanStartStreaming;
        StartVirtualCameraButton.IsEnabled = !_previewOnly && (_viewModel.IsVirtualCameraOutputRunning
            ? _viewModel.CanStopVirtualCamera : _viewModel.CanUseVirtualCamera);
        SynchronizeStreamMode();
        StopAllOutputsButton.IsEnabled = !_previewOnly && _viewModel.CanStopMediaOutput;
        DiscardRecordingButton.Visibility = RecordingTab.IsSelected && pendingRecording ? Visibility.Visible : Visibility.Collapsed;
        InstallVirtualCameraButton.Visibility = CameraTab.IsSelected
            ? _viewModel.VirtualCameraInstallVisibility : Visibility.Collapsed;
        StartVirtualCameraButton.Visibility = CameraTab.IsSelected
            ? _viewModel.VirtualCameraStartVisibility : Visibility.Collapsed;
        var cameraNeedsSetup = CameraTab.IsSelected && StartVirtualCameraButton.Visibility != Visibility.Visible;
        var hasSource = _viewModel.CurrentSessionHandle != 0 ||
            (_viewModel.IsMediaCasting && _viewModel.IsMediaCastSelected);
        var needsSource = !cameraNeedsSetup && !_viewModel.IsMediaOutputRunning &&
            !(CameraTab.IsSelected && _viewModel.IsVirtualCameraOutputRunning) &&
            !(RecordingTab.IsSelected && pendingRecording) &&
            (!hasSource || _viewModel.IsAudioOnlyAirPlay);
        var needsCapability = !needsSource && !_viewModel.IsMediaOutputRunning &&
            (OutputTabs.SelectedIndex == 1 ? !SelectedProtocolSupported() :
             OutputTabs.SelectedIndex == 0 && !_viewModel.CanRecordMediaOutput);
        OutputSourceHint.Text = needsSource
            ? LocalizationService.Get(_viewModel.IsAudioOnlyAirPlay ? "MediaOutputRequiresVideo" : "MediaOutputNoSession")
            : "";
        OutputSourceHint.Visibility = needsSource ? Visibility.Visible : Visibility.Collapsed;
        var startHint = needsSource ? OutputSourceHint.Text : needsCapability ? _viewModel.MediaOutputCapabilitiesText : null;
        StartRecordingButton.ToolTip = StartRecordingButton.IsEnabled ? null : startHint;
        StartStreamingButton.ToolTip = StartStreamingButton.IsEnabled ? null : startHint;
        StartVirtualCameraButton.ToolTip = StartVirtualCameraButton.IsEnabled ? null : startHint;
        OutputCapabilityHint.Visibility = needsCapability ? Visibility.Visible : Visibility.Collapsed;
        var showStatus = (_viewModel.IsMediaOutputRunning || _viewModel.IsMediaOutputTransitioning) &&
            _viewModel.MediaOutputTone != "Failed";
        OutputStatusText.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        UpdateFooterLayout();
    }

    private bool SelectedProtocolSupported() => StreamProtocolBox.SelectedIndex switch
    {
        0 => _viewModel.CanStreamRtmp,
        1 => _viewModel.CanStreamSrt,
        2 => _viewModel.CanStreamWhip,
        _ => false,
    };

    private async void OnStartRecordingClick(object sender, RoutedEventArgs e)
    {
        if (_previewOnly || _viewModel.IsMediaOutputTransitioning) return;
        if (_viewModel.IsRecordingMediaOutput)
        {
            var source = _viewModel.SelectedDevice?.Udid;
            await RunAsync(() => _viewModel.StopRecordingAsync(source));
            if (_viewModel.PendingRecordingFor(source) is { } pending)
                await PromptToSavePathAsync(pending, false);
            return;
        }
        if (_viewModel.PendingRecordingPath is not null)
        {
            await PromptToSaveRecordingAsync(force: true);
            return;
        }
        var followPreview = RecordFollowPreviewBox.IsChecked == true;
        if (!TryReadAudioOffset(RecordOffsetBox, out var audioOffset)) return;
        if (!TryReadOutputSettings(RecordWidthBox, RecordHeightBox, RecordFpsBox,
                RecordBitrateBox, out var width, out var height, out var fps, out var bitrate, followPreview))
            return;
        var result = await _viewModel.StartRecordingAsync(width, height, followPreview ? 30 : fps, bitrate,
            microphoneDevice: RecordMicrophoneBox.SelectedValue is string { Length: > 0 } id ? id : null,
            followPreview: followPreview, deviceAudioOffsetMs: audioOffset);
        SetFeedback(result.Message, result.Success ? StatusTone.Success : StatusTone.Error);
    }

    private async void OnStartStreamingClick(object sender, RoutedEventArgs e)
    {
        if (_previewOnly || _viewModel.IsMediaOutputTransitioning) return;
        if (_viewModel.IsStreamingMediaOutput)
        {
            await RunAsync(() => _viewModel.StopStreamingAsync());
            return;
        }
        RememberRateDraft();
        if (!TryReadAudioOffset(StreamOffsetBox, out var audioOffset)) return;
        var interpolateStream = StreamInterpolateBox.IsChecked == true;
        if (!TryReadOutputSettings(StreamWidthBox, StreamHeightBox, StreamFpsBox,
                StreamBitrateBox, out var width, out var height, out var fps, out var bitrate,
                interpolateStream: interpolateStream))
            return;
        var kind = StreamProtocolBox.SelectedIndex switch
        {
            1 => MediaOutputKind.Srt,
            2 => MediaOutputKind.Whip,
            _ => MediaOutputKind.Rtmp,
        };
        var result = await _viewModel.StartStreamingAsync(kind,
            StreamDestinationBox.Text.Trim(), kind == MediaOutputKind.Whip ? StreamAuthorizationBox.Text.Trim() : "",
            width, height, fps, bitrate, MicrophoneBox.SelectedValue as string, interpolateStream, audioOffset);
        SetFeedback(result.Message, result.Success ? StatusTone.Success : StatusTone.Error);
    }

    private async void OnRefreshMicrophonesClick(object sender, RoutedEventArgs e) =>
        await RefreshMicrophonesAsync();

    private void SelectMicrophone(ComboBox picker, string? id, bool active)
    {
        var choices = new List<MicrophoneDevice> { new(LocalizationService.Get("MicrophoneOff"), "") };
        choices.AddRange(_availableMicrophones);
        // A temporarily missing, in-use device belongs only in its own
        // read-only selector. Never offer it as a new recording/stream input.
        if (active && !string.IsNullOrEmpty(id) && !choices.Any(device => device.Id == id))
        {
            var last = picker.SelectedItem as MicrophoneDevice;
            choices.Add(last?.Id == id ? last : new(id, id));
        }
        picker.ItemsSource = choices;
        picker.SelectedValue = id ?? "";
        if (picker.SelectedIndex < 0) picker.SelectedIndex = 0;
    }

    private void SetMicrophones(IEnumerable<MicrophoneDevice> devices)
    {
        _availableMicrophones = devices.ToArray();
        RefreshMicrophoneChoices();
    }

    private void RememberIdleMicrophones()
    {
        if (!_activeMicrophoneSlots.Recording) _idleRecordingMicrophone = RecordMicrophoneBox.SelectedValue as string;
        if (!_activeMicrophoneSlots.Streaming) _idleStreamingMicrophone = MicrophoneBox.SelectedValue as string;
    }

    private void RefreshMicrophoneChoices()
    {
        RememberIdleMicrophones();
        ApplyMicrophoneChoices();
    }

    private void ApplyMicrophoneChoices()
    {
        // A draft belongs to an idle slot. A running output owns its microphone.
        _activeMicrophoneSlots = (_viewModel.IsRecordingMediaOutput, _viewModel.IsStreamingMediaOutput);
        SelectMicrophone(RecordMicrophoneBox, _activeMicrophoneSlots.Recording
            ? _viewModel.RecordingMicrophone : _idleRecordingMicrophone, _activeMicrophoneSlots.Recording);
        SelectMicrophone(MicrophoneBox, _activeMicrophoneSlots.Streaming
            ? _viewModel.StreamingMicrophone : _idleStreamingMicrophone, _activeMicrophoneSlots.Streaming);
    }

    private async Task RefreshMicrophonesAsync()
    {
        if (_previewOnly || _microphoneRefreshRunning || _microphoneCancellation.IsCancellationRequested) return;
        _microphoneRefreshRunning = true;
        RefreshRecordMicrophonesButton.IsEnabled = RefreshMicrophonesButton.IsEnabled = false;
        try
        {
            var devices = await _viewModel.GetMicrophonesAsync(_microphoneCancellation.Token);
            if (_microphoneCancellation.IsCancellationRequested) return;
            SetMicrophones(devices);
            if (devices.Count == 0) SetFeedback(LocalizationService.Get("MicrophoneNotFound"), StatusTone.Warning);
        }
        catch (OperationCanceledException) when (_microphoneCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("media_output", "microphone_refresh_failed", error);
            SetFeedback(LocalizationService.ErrorMessage(error, "MicrophoneRefreshFailed"), StatusTone.Error);
        }
        finally
        {
            _microphoneRefreshRunning = false;
            if (!_microphoneCancellation.IsCancellationRequested)
                RefreshRecordMicrophonesButton.IsEnabled = RefreshMicrophonesButton.IsEnabled = true;
        }
    }

    private async void OnStartVirtualCameraClick(object sender, RoutedEventArgs e)
    {
        if (_previewOnly || _viewModel.IsMediaOutputTransitioning) return;
        if (_viewModel.IsVirtualCameraOutputRunning)
        {
            await RunAsync(() => _viewModel.StopVirtualCameraAsync());
            return;
        }
        if (VirtualCameraResolutionBox.SelectedItem is not ComboBoxItem
                { Tag: string resolution } ||
            VirtualCameraFpsBox.SelectedItem is not ComboBoxItem
                { Tag: string frameRateText } ||
            !TryParseResolution(resolution, out var width, out var height) ||
            !int.TryParse(frameRateText, out var frameRate))
        {
            SetFeedback(LocalizationService.Get("MediaOutputInvalidSettings"), StatusTone.Warning);
            return;
        }
        var result = await _viewModel.StartVirtualCameraAsync(
            width, height, frameRate);
        SetFeedback(result.Message, result.Success ? StatusTone.Success : StatusTone.Error);
    }

    private static bool TryParseResolution(string value,
        out uint width, out uint height)
    {
        width = height = 0;
        var parts = value.Split('x', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && uint.TryParse(parts[0], out width) &&
            uint.TryParse(parts[1], out height);
    }

    private async void OnInstallVirtualCameraClick(object sender, RoutedEventArgs e)
    {
        var result = await _viewModel.InstallVirtualCameraAsync();
        SetFeedback(result.Message, result.Success ? StatusTone.Success : StatusTone.Error);
    }

    private async void OnUninstallVirtualCameraClick(object sender, RoutedEventArgs e)
    {
        var result = await _viewModel.UninstallVirtualCameraAsync();
        SetFeedback(result.Message, result.Success ? StatusTone.Success : StatusTone.Error);
    }

    private void OnDiscardClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.PendingRecordingPath is not { } pending || _savePromptOpen || _discardPromptOpen) return;
        _discardPromptOpen = true;
        try
        {
            if (!AppPromptWindow.ConfirmDestructive(LocalizationService.Get("DiscardRecording"),
                    LocalizationService.Get("DiscardRecordingConfirmation"),
                    LocalizationService.Get("DiscardRecording"), this))
                return;
            var discarded = _viewModel.DiscardPendingRecording(pending);
            SetFeedback(LocalizationService.Get(discarded ? "RecordingDiscarded" : "RecordingDiscardFailed"),
                discarded ? StatusTone.Success : StatusTone.Error);
        }
        finally { _discardPromptOpen = false; }
    }

    private async void OnStopAllClick(object sender, RoutedEventArgs e)
    {
        if (_previewOnly || !_viewModel.CanStopMediaOutput) return;
        await RunAsync(_viewModel.StopMediaOutputAsync);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    internal async Task PromptToSaveRecordingAsync(bool force = false)
    {
        if (_viewModel.IsRecordingMediaOutput || _viewModel.PendingRecordingPath is not { } pending) return;
        await PromptToSavePathAsync(pending, force);
    }

    private async void OnRecoverRecordingClick(object sender, RoutedEventArgs e)
    {
        if (!_previewOnly && _viewModel.RecoveredRecordingPath is { } pending)
            await PromptToSavePathAsync(pending, true);
    }

    private async Task PromptToSavePathAsync(string pending, bool force)
    {
        if (_previewOnly || _savePromptOpen || _discardPromptOpen || !IsLoaded) return;
        if (!_promptedRecordingPaths.Add(pending) && !force) return;
        _savePromptOpen = true;
        try
        {
            var name = Path.GetFileNameWithoutExtension(pending);
            if (name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                name = name[..^".partial".Length];
            var suffix = name.LastIndexOf('_');
            if (suffix > 0 && Guid.TryParseExact(name[(suffix + 1)..], "N", out _))
                name = name[..suffix];
            var dialog = new SaveFileDialog
            {
                Title = LocalizationService.Get("RecordSaveTitle"),
                Filter = LocalizationService.Get("RecordMp4Filter"),
                DefaultExt = ".mp4",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = Environment.GetFolderPath(
                    Environment.SpecialFolder.MyVideos),
                FileName = name + ".mp4",
            };
            if (dialog.ShowDialog(this) != true)
            {
                SetFeedback(LocalizationService.Get("RecordingPendingSave"), StatusTone.Warning);
                return;
            }

            try
            {
                var result = await PendingRecordingStore.SaveAsync(pending, dialog.FileName);
                _viewModel.MarkPendingRecordingSaved(pending);
                if (result == RecordingSaveResult.SavedWithRetainedCopy)
                    SetFeedback(LocalizationService.Format("RecordingSavedCopyRetainedFormat",
                        dialog.FileName, pending), StatusTone.Warning);
                else
                    SetFeedback(LocalizationService.Format("RecordingSavedFormat", dialog.FileName), StatusTone.Success);
            }
            catch (Exception error)
            {
                DiagnosticLogger.Exception("recording", "save_failed", error,
                    ("file", Path.GetFileName(dialog.FileName)));
                SetFeedback(LocalizationService.Get("RecordingSaveRetry"), StatusTone.Error);
            }
        }
        finally { _savePromptOpen = false; }
    }

    private void SetFeedback(string message, StatusTone tone = StatusTone.Neutral)
    {
        FeedbackText.Text = message;
        StatusAppearance.SetTone(FeedbackText, tone);
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("media_output", "settings_action_failed", error);
            SetFeedback(LocalizationService.ErrorMessage(error, "MediaOutputOperationFailed"), StatusTone.Error);
        }
    }

    internal bool TryReadOutputSettings(TextBox widthBox, TextBox heightBox,
        TextBox fpsBox, TextBox bitrateBox, out uint width, out uint height,
        out int fps, out int bitrate, bool followPreview = false, bool interpolateStream = false)
    {
        width = height = 0;
        fps = interpolateStream ? MediaOutputRequest.InterpolatedStreamRate : 0;
        bitrate = 0;
        if (uint.TryParse(widthBox.Text, out width) &&
            uint.TryParse(heightBox.Text, out height) &&
            (interpolateStream || followPreview || int.TryParse(fpsBox.Text, out fps)) &&
            int.TryParse(bitrateBox.Text, out bitrate) &&
            width is >= 160 and <= 3840 && height is >= 160 and <= 2160 &&
            (width & 1U) == 0 && (height & 1U) == 0 &&
            (interpolateStream || followPreview || fps is >= 10 and <= 60) &&
            bitrate is >= 500 and <= 50000)
            return true;
        SetFeedback(LocalizationService.Get(interpolateStream ? "MediaOutputInvalidStreamingSettings" :
            "MediaOutputInvalidSettings"), StatusTone.Warning);
        return false;
    }
}
