using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.ViewModels;

internal sealed class ResolutionPreset(string resourceKey, uint width, uint height) : INotifyPropertyChanged
{
    public uint Width { get; } = width;
    public uint Height { get; } = height;
    public string Label => LocalizationService.Get(resourceKey);
    public override string ToString() => Label;
    public string ShortLabel => Width == 0 ? LocalizationService.Get("ResolutionNativeShort") : $"{Height}p";
    internal void NotifyLanguageChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShortLabel)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record ClipboardHistoryEntry(string Text, DateTime TimestampUtc);

internal sealed class UsbProjectionModeOption(UsbProjectionMode mode, string labelResourceKey,
    string advantageResourceKey, string disadvantageResourceKey,
    string noticeResourceKey) : INotifyPropertyChanged
{
    public UsbProjectionMode Mode { get; } = mode;
    public string Label => LocalizationService.Get(labelResourceKey);
    public string CompactLabel => Mode == UsbProjectionMode.AirPlay ? "AirPlay" : LocalizationService.Get("ProtocolDemoLabel");
    public string Advantage => LocalizationService.Get(advantageResourceKey);
    public string Disadvantage => LocalizationService.Get(disadvantageResourceKey);
    public string Notice => LocalizationService.Get(noticeResourceKey);
    internal void NotifyLanguageChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CompactLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Advantage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Disadvantage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Notice)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class PreviewAdapterOption(uint key, string name) : INotifyPropertyChanged
{
    public uint Key { get; } = key;
    // Bit mask from im_get_preview_adapter_capabilities in CoreApi.h.
    internal uint Capabilities { get; set; }
    internal bool IsNvidia => (Capabilities & 1) != 0;
    internal bool Supports(int engine) => Key == 0 || engine switch
    {
        11 => (Capabilities & 2) != 0,
        12 => (Capabilities & 4) != 0,
        _ => true
    };
    public bool IsCompatible { get; private set; } = true;
    internal void UpdateCompatibility(int engine)
    {
        if (IsCompatible == Supports(engine)) return;
        IsCompatible = Supports(engine);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompatible)));
    }
    public string Label => Key == 0 ? LocalizationService.Get("InterpolationSystemGpu") : name;
    internal void NotifyLanguageChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class DecoderPreferenceOption(
    DecoderPreference preference, string labelResourceKey) : INotifyPropertyChanged
{
    public DecoderPreference Preference { get; } = preference;
    public string Label => LocalizationService.Get(labelResourceKey);
    internal void NotifyLanguageChanged() => PropertyChanged?.Invoke(this,
        new PropertyChangedEventArgs(nameof(Label)));
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class BluetoothMouseDirectionOption(
    BluetoothMouseDirection direction,
    string labelResourceKey) : INotifyPropertyChanged
{
    public BluetoothMouseDirection Direction { get; } = direction;
    public string Label => LocalizationService.Get(labelResourceKey);
    internal void NotifyLanguageChanged() => PropertyChanged?.Invoke(this,
        new PropertyChangedEventArgs(nameof(Label)));
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed partial class MainViewModel : INotifyPropertyChanged
{
    internal ControlStatusService ControlStatus { get; } = new();
    public AirPlayMusicCard AirPlayMusic { get; }
    // Synthetic handle used by the output services for the WPF media-cast
    // source. It is deliberately outside the native session handle range.
    internal const ulong MediaCastOutputHandle = 0x4D434153544F5554UL;

    private readonly record struct SessionStartSettings(
        uint RenderWidth,
        uint RenderHeight,
        int FrameRate,
        PreviewInterpolationOptions Interpolation,
        bool PlayAudio,
        double Volume,
        ProjectionAudioBuffer AudioBuffer,
        bool SyncAudioPreview,
        bool AudioOnDevice,
        uint AdvancedUsbWidth,
        uint AdvancedUsbHeight,
        UsbProjectionMode UsbProjectionMode,
        DecoderPreference DecoderPreference,
        double Brightness,
        double Contrast,
        double Saturation,
        double Gamma);

    internal event Action<string, uint, uint>? DeviceVideoSizeChanged;
    internal event Action? DeviceInventoryReconciled;
    internal event Action<MediaCastRequest>? MediaCastCommandReceived;
    internal event Action? MediaCastStopRequested;
    internal event Action<bool, double>? MediaCastAudioSettingsChanged;
    internal event Action<string, ulong>? DeviceSessionHandleChanged;
    internal event Action<string, bool>? DeviceUsbOrientationWarningChanged;
    internal event Action<string, bool>? DeviceSessionRecoveryStateChanged;
    internal event Action<string, ProtectedContentPresentation>?
        DeviceProtectionStateChanged;
    internal event Action<string>? ProjectionSettingsRequested;
    internal event Action? MediaOutputSettingsRequested;
    private readonly NativeCore _core;
    private readonly Func<NativeSessionHandle, NativeCaptureStatus> _captureStatusReader;
    private readonly IPhoneFilterDriverService _filterDriver = new();
    private readonly DriverManagerLauncher _driverManager = new();
    private readonly WirelessReceiverController _wireless;
    private readonly MediaCastReceiverController _mediaCast;
    // Serializes every native-core operation that can race USB teardown,
    // device enumeration, restart, or application shutdown.
    private readonly SemaphoreSlim _coreGate = new(1, 1);
    // Keeps duplicate commands for one device out of the USB queue while still
    // allowing commands for another selected device to queue behind it.
    private readonly object _sessionLifecycleGate = new();
    private readonly HashSet<string> _sessionLifecycleDevices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly NativeLogTailReader _logReader = new();
    private readonly CaptureShutdownCoordinator _shutdownCoordinator = new();
    private readonly DeviceSessionManager _sessions;
    private readonly Dictionary<string, CaptureStatusNoticeWindow?> _usbOrientationNotices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly UsbRestoreRecoveryTracker _usbRestoreRecovery = new();
    private readonly Dictionary<string, MediaOutputCoordinator> _deviceOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pendingRecordings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _streamDestinations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Text, string Tone)> _deviceOutputStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _recoveredRecordings = PendingRecordingStore.FindCompleted().ToList();
    private readonly VirtualCameraService _virtualCamera;
    private readonly BluetoothHidMouseService _bluetoothControl = new();
    private readonly DeviceBindingManager _reverseBindings;
    internal DeviceBindingManager DeviceBindings => _reverseBindings;
    private readonly PairedDeviceDiscovery _pairedDeviceDiscovery = new();
    private readonly ReverseControlInputRouter _reverseInputRouter = new();
    private readonly DeviceIdentityResolver _identityResolver;
    private UsbTouchBridgeHost? _usbTouchBridge => SelectedControl?.WiredBridge ?? null;
    private UsbTouchBridgeHost? _wirelessTouchBridge => SelectedControl?.WirelessBridge ?? null;
    private bool _wirelessControlEnabled => SelectedControl?.WirelessEnabled ?? false;
    private bool _wirelessControlConnected => SelectedControl?.WirelessConnected ?? false;
    private string? _wirelessControlDeviceUdid => SelectedControl?.WirelessTarget ?? null;
    private ClipboardSyncState? _clipboardSyncState;
    private readonly List<ClipboardHistoryEntry> _clipboardHistory = [];
    private const int MaxClipboardHistory = 20;
    private readonly BluetoothControlNoticePolicy _bluetoothNoticePolicy = new();
    private readonly Dictionary<string, ImageSettingsWindow> _imageSettingsWindows =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _mediaOutputGate = new(1, 1);
    // Apple Mobile Device Service can drop one Lockdown socket when two
    // independent clients negotiate concurrently. Serialize only the startup
    // handshakes; the established CoreDevice tunnel then carries control data.
    private readonly SemaphoreSlim _lockdownHandshakeGate = new(1, 1);
    private IReadOnlyList<NativeDeviceInfo> _lastUsbDevices = [];
    private HashSet<string> _capturePreparationRequired = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;
    private DeviceViewModel? _selectedDevice;
    private string _environmentStatus = string.Empty;
    private string _captureStatus = string.Empty;
    private string _driverState = string.Empty;
    private bool _isCapturing;
    private bool _isAudioOnlyAirPlay;
    private bool _isBusy;
    private bool _isSettingsDialogOpen;
    private bool _isMediaOutputTransitioning;
    private bool _bluetoothControlStarting;
    private bool _bluetoothControlStopping;
    private bool _usbControlStarting => SelectedControl?.Starting ?? false;
    private bool _usbControlStopping => SelectedControl?.Stopping ?? false;
    private int _activeSessionStatusPolls;
    private string? _activeCaptureUdid;
    private int _manualRefreshPending;
    private const string NoStatistic = "—";
    private string _resolution = NoStatistic;
    private uint _sourceVideoWidth;
    private uint _sourceVideoHeight;
    private string _fpsDisplay = NoStatistic;
    private string _previewFpsDisplay = NoStatistic;
    internal Func<nint>? MainPreviewHandle { get; init; }
    public string PreviewFpsDisplay { get => _previewFpsDisplay; private set => Set(ref _previewFpsDisplay, value); }
    private string _latencyDisplay = NoStatistic;
    private string _audioDisplay = NoStatistic;
    private string _protectedAudioDisplay = string.Empty;
    private ResolutionPreset _selectedResolutionPreset = null!;
    private int _selectedFrameRate = 60;
    private double _playbackVolume = 100;
    private bool _playAudio = true;
    private bool _advancedMode;
    private string _settingsStatus = string.Empty;
    private string _decoderStatus = string.Empty;
    private string _decoderStatusTone = "Hidden";
    private string _mediaOutputStatus = string.Empty;
    private string _mediaOutputTone = "Hidden";
    private string _mediaOutputCapabilitiesText = string.Empty;
    private bool _mediaOutputCapabilitiesLoaded;
    private MediaOutputCapabilities _mediaOutputCapabilities = new(
        false, false, false, false, false, false, false,
        string.Empty, string.Empty, string.Empty);
    private readonly Func<VirtualCameraCapabilities> _virtualCameraCapabilityReader = VirtualCameraService.Probe;
    private VirtualCameraCapabilities _virtualCameraCapabilities = new(
        false, false, false, false, false, string.Empty);
    private string _virtualCameraStatusText = string.Empty;
    private string? _virtualCameraUdid;
    private string? _virtualCameraSourceName;
    private string? _settingsStatusKey = "StatusDefaultSettings";
    private object?[] _settingsStatusArguments = [];
    private string _logText = string.Empty;
    private string _selectedLanguage = LocalizationService.SystemLanguage;
    private NativeEnvironmentInfo? _lastEnvironment;
    private NativeCaptureStatus? _lastCaptureStatus;
    private ulong _lastCaptureStatusHandle;
    private IPhoneFilterDriverStatus _filterDriverStatus = new(
        IPhoneFilterDriverState.NoDevice, null, string.Empty);
    private string _wirelessStatus = string.Empty;
    private IPhoneMirror.UI.Controls.StatusTone _wirelessStatusTone = IPhoneMirror.UI.Controls.StatusTone.Info;
    public IPhoneMirror.UI.Controls.StatusTone WirelessStatusTone
    { get => _wirelessStatusTone; private set => Set(ref _wirelessStatusTone, value); }
    public IPhoneMirror.UI.Controls.StatusTone MediaCastStatusTone => _mediaCast.Ready
        ? IPhoneMirror.UI.Controls.StatusTone.Success : IPhoneMirror.UI.Controls.StatusTone.Warning;
    private WirelessReceiverBackend _selectedWirelessReceiverBackend =
        WirelessReceiverBackend.Original;
    private string _mediaCastStatus = string.Empty;
    private string _bluetoothControlStatus = string.Empty;
    private string _usbControlStatus => SelectedControl?.Status ?? LocalizationService.Get("UsbControlOff");
    private bool _usbControlFailed => SelectedControl?.Failed ?? false;
    private bool _bluetoothControlEnabled;
    // StartAsync completes from the authoritative GATT Started event. Keep
    // that result separate from IsAdvertising because Windows can lag when
    // its AdvertisementStatus property is queried immediately afterwards.
    private bool _bluetoothControlStartSucceeded;
    private bool _reverseControlSetupActive;
    private bool _bluetoothControlConnected;
    private bool _bluetoothControlCalibrated;
    private bool _bluetoothCalibrationInProgress;
    private CancellationTokenSource? _bluetoothInputCountdownCts;
    private bool _bluetoothControlInputEnabled;
    private bool _bluetoothControlInputPaused;
    private long _bluetoothControlInputSession;
    private long _bluetoothControlInputGeneration;
    private readonly SemaphoreSlim _bluetoothControlInputGate = new(1, 1);
    private bool _bluetoothControlNoticePending;
    private int _bluetoothBindingPromptInFlight;
    private int _bluetoothWaitingPromptInFlight;
    private int _bluetoothConnectedPromptInFlight;
    private int _reverseControlErrorPromptInFlight;
    private readonly HashSet<string> _bluetoothBindingPromptedTargets =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _bluetoothControlDeviceUdid;
    private string? _usbControlDeviceUdid => SelectedControl?.WiredTarget ?? null;
    private bool _usbControlEnabled => SelectedControl?.WiredEnabled ?? false;
    private bool _usbControlConnected => SelectedControl?.WiredConnected ?? false;
    internal const int ControlPrerequisiteShowLimit = 3;
    private long _usbTouchSequence;
    private double _bluetoothMouseSensitivity = 500;
    private double _bluetoothWheelSensitivity = 1000;
    private BluetoothMouseDirection _bluetoothPortraitMouseDirection;
    private BluetoothMouseDirection _bluetoothLandscapeMouseDirection =
        BluetoothMouseDirection.Right;
    private bool _bluetoothMouseReverseHorizontal;
    private bool _bluetoothMouseReverseVertical;
    private double _appliedBluetoothMouseSensitivity = 500;
    private double _appliedBluetoothWheelSensitivity = 1000;
    private BluetoothMouseDirection _appliedBluetoothPortraitMouseDirection;
    private BluetoothMouseDirection _appliedBluetoothLandscapeMouseDirection =
        BluetoothMouseDirection.Right;
    private bool _appliedBluetoothMouseReverseHorizontal;
    private bool _appliedBluetoothMouseReverseVertical;
    private ulong _lastMediaCastCommandId;
    private bool _isMediaCasting;
    private DeviceViewModel? _mediaCastDevice;
    private string? _selectionBeforeMediaCast;
    private uint _mediaCastWidth;
    private uint _mediaCastHeight;
    private bool _mediaCastAudioEnabled = true;
    private bool _mediaCastPlayAudio = true;
    private double _mediaCastPlaybackVolume = 100;
    private readonly HashSet<string> _knownWirelessDeviceIds =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly WirelessStallRecoveryTracker _wirelessStallRecovery = new();
    private readonly HashSet<ulong> _wirelessRecoveryInFlight = [];
    private readonly WifiSyncInsertionTracker _wifiSyncInsertionTracker = new();
    // AirPlay discovery is heartbeat based. A missed IPC/Bonjour heartbeat
    // must not remove a device (and stop its preview) immediately; retain the
    // last card for a few refreshes while the receiver reconnects.
    private readonly Dictionary<string, int> _wirelessMissingRefreshes =
        new(StringComparer.OrdinalIgnoreCase);
    private const int WirelessDiscoveryGraceRefreshes = 3;
    private readonly Queue<string> _visibleLogLines = new();
    private readonly Stopwatch _lifetime = Stopwatch.StartNew();
    private Func<uint, uint, Nv12VideoFrame?>? _mediaCastNv12FrameProvider;
    private Func<uint, uint, VideoFrame?>? _mediaCastVideoFrameProvider;
    private Func<ulong, AudioPacket?>? _mediaCastAudioPacketProvider;
    private long _refreshSequence;
    private string? _lastInventorySignature;
    private string? _lastRefreshError;
    private string? _lastWirelessStatusSignature;
    private string? _lastMediaCastStatusSignature;
    private string? _lastMediaPollError;
    private string? _lastLogReadError;
    private string? _lastVideoOutputSignature;
    private CaptureState? _lastLoggedCaptureState;
    private ulong _lastLoggedCaptureHandle;

    public ObservableCollection<DeviceViewModel> Devices { get; } = [];
    public IReadOnlyList<ResolutionPreset> ResolutionPresets { get; } =
    [
        // These values cap only the local D3D preview texture/output. The USB
        // H.264 stream and HPD1 DisplaySize request are deliberately untouched.
        new("ResolutionNative", 0, 0),
        new("Resolution1080p", 1920, 1080),
        new("Resolution720p", 1280, 720),
        new("Resolution540p", 960, 540),
    ];
    public IReadOnlyList<int> FrameRates { get; } = [120, 60, 30, 24];
    public IReadOnlyList<int> WirelessFrameRates => WirelessReceiverConfiguration.FrameRates;
    public IReadOnlyList<WirelessDisplayProfile> WirelessDisplayProfiles { get; } =
        WirelessReceiverConfiguration.DisplayProfiles;
    public IReadOnlyList<WirelessReceiverBackendOption> WirelessReceiverBackends { get; } =
        WirelessReceiverConfiguration.BackendOptions;
    public IReadOnlyList<UsbProjectionModeOption> UsbProjectionModes { get; } =
    [
        new(UsbProjectionMode.AirPlay, "UsbModeAirPlayLabel", "UsbModeAirPlayAdvantage",
            "UsbModeAirPlayDisadvantage", "UsbModeAirPlayNotice"),
        new(UsbProjectionMode.Demo, "UsbModeDemoLabel", "UsbModeDemoAdvantage",
            "UsbModeDemoDisadvantage", "UsbModeDemoNotice"),
    ];
    public IReadOnlyList<DecoderPreferenceOption> DecoderPreferences { get; } =
    [
        new(DecoderPreference.Auto, "DecoderAuto"),
        new(DecoderPreference.HardwarePreferred, "DecoderHardwarePreferred"),
        new(DecoderPreference.SoftwareCompatible, "DecoderSoftwareCompatible"),
    ];
    public IReadOnlyList<BluetoothMouseDirectionOption> BluetoothMouseDirections { get; } =
    [
        new(BluetoothMouseDirection.Up, "BluetoothMouseDirectionUp"),
        new(BluetoothMouseDirection.Right, "BluetoothMouseDirectionRight"),
        new(BluetoothMouseDirection.Down, "BluetoothMouseDirectionDown"),
        new(BluetoothMouseDirection.Left, "BluetoothMouseDirectionLeft"),
    ];
    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand MediaCastStopCommand { get; }
    internal UsbInventoryChanges UsbChanges { get; } = new(TimeProvider.System);
    public RelayCommand RefreshUsbHealthCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ApplyVideoSettingsCommand { get; }
    public RelayCommand MoreImageSettingsCommand { get; }
    public RelayCommand MediaOutputSettingsCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand AdvancedSettingsCommand { get; }
    public RelayCommand ApplyWirelessSettingsCommand { get; }
    public RelayCommand ApplyBluetoothMouseSettingsCommand { get; }
    public RelayCommand ApplyMouseDirectionSettingsCommand { get; }
    public RelayCommand ApplyBluetoothSensitivitySettingsCommand { get; }
    public RelayCommand OpenDriverManagerCommand { get; }
    public RelayCommand StartBluetoothControlCommand { get; }
    public RelayCommand StopBluetoothControlCommand { get; }
    public RelayCommand ToggleBluetoothControlCommand { get; }
    public RelayCommand ToggleUsbControlCommand { get; }
    public string BluetoothControlStatus => LocalizationService.RefreshText(_bluetoothControlStatus);
    public bool IsBluetoothControlEnabled => _bluetoothControlEnabled;
    internal string? BluetoothControlTargetUdid => _bluetoothControlDeviceUdid;
    public bool BluetoothControlIsInputEnabled => _bluetoothControlEnabled &&
        _bluetoothControlConnected && _bluetoothControlInputEnabled &&
        // This property is read from the process-wide keyboard hook as well
        // as the WPF dispatcher. Do not query WinRT GATT objects from that
        // hook thread; the connection event already publishes this state.
        !_bluetoothControl.HasTransportFailure;
    public bool CanStartBluetoothControl => CanEnableBluetoothControlFor(
        SelectedDevice?.Udid);
    public bool CanStopBluetoothControl => _bluetoothControlEnabled &&
        !_bluetoothControlStarting && !_bluetoothControlStopping;
    public bool CanToggleBluetoothControl => !_bluetoothControlStarting &&
        !_bluetoothControlStopping &&
        (_bluetoothControlEnabled || CanEnableBluetoothControlFor(SelectedDevice?.Udid));
    public string BluetoothConnectionActionText => LocalizationService.Get(
        _bluetoothControlEnabled ? "StopBluetoothControl" : "StartBluetoothControl");
    public string BluetoothControlActionText => LocalizationService.Get(
        _bluetoothControlEnabled
            ? (_bluetoothControlInputPaused ? "ResumeBluetoothControl" : "PauseBluetoothControl")
            : "StartBluetoothControl");
    public bool IsUsbControlEnabled => _usbControlEnabled || _wirelessControlEnabled;
    internal bool IsWirelessControlEnabled => _wirelessControlEnabled;
    public bool UsbControlIsInputEnabled => (_usbControlEnabled && _usbControlConnected) ||
        (_wirelessControlEnabled && _wirelessControlConnected);
    internal string? UsbControlTargetUdid => _usbControlDeviceUdid ?? _wirelessControlDeviceUdid;
    public string UsbControlStatus => !HasWiredUsbControlDevice && !_usbControlEnabled && !_wirelessControlEnabled &&
        !_usbControlStarting
        ? LocalizationService.Get("UsbControlPrerequisite")
        : LocalizationService.RefreshText(_usbControlStatus);
    public bool CanToggleUsbControl => !_usbControlStarting && !_usbControlStopping &&
        (_usbControlEnabled || CanStartUsbControl || CanToggleWirelessControl);
    public bool CanStartUsbControl => !_usbControlStarting && !_usbControlStopping &&
        !_usbControlEnabled && !_wirelessControlEnabled &&
        HasMirroringVideo && CanEnableUsbControlFor(SelectedDevice);
    public bool CanStartWirelessControl => !_usbControlStarting && !_usbControlStopping &&
        !_usbControlEnabled && !_wirelessControlEnabled &&
        HasMirroringVideo && CanEnableWirelessControlFor(SelectedDevice);
    public bool CanToggleWiredControl => !_usbControlStarting && !_usbControlStopping &&
        (_usbControlEnabled || (!_wirelessControlEnabled && HasWiredControlSource(SelectedDevice, CurrentDeviceSession) &&
            CanEnableUsbControlFor(SelectedDevice)));
    public bool CanToggleWirelessControl => !_usbControlStarting && !_usbControlStopping &&
        !ProjectionManagesWirelessControl(SelectedDevice?.Udid) &&
        (_wirelessControlEnabled || CanStartWirelessControl);
    public string WiredControlActionText => LocalizationService.Get(
        _usbControlEnabled ? "WiredControlDisable" :
        HasWiredControlSource(SelectedDevice, CurrentDeviceSession) ? "WiredControlEnable" : "MirroringActionStartFirst");
    public string WirelessControlButtonText => LocalizationService.Get(
        _wirelessControlConnected && ProjectionManagesWirelessControl(SelectedDevice?.Udid)
            ? "ReverseControlWirelessEnabled" : "WirelessControlLabel");
    public string WirelessControlActionText => LocalizationService.Get(
        ProjectionManagesWirelessControl(SelectedDevice?.Udid) ? "CoreDeviceMirrorStopFirst" :
        _wirelessControlEnabled ? "WirelessControlDisable" : HasMirroringVideo ? "WirelessControlEnable" : "MirroringActionStartFirst");
    public string UsbControlActionText => _usbControlStarting ? LocalizationService.Get("UsbControlStarting") :
        _usbControlStopping ? LocalizationService.Get("UsbControlStopping") :
        !HasWiredUsbControlDevice && !_usbControlEnabled ? LocalizationService.Get("UsbControlNeedsConnection") :
        _usbControlFailed ? LocalizationService.Get("UsbControlRetry") :
        _wirelessControlEnabled ? LocalizationService.Get("UsbControlDisableWireless") : _usbControlEnabled ? LocalizationService.Get("UsbControlDisable") : LocalizationService.Get("UsbControlDefault");

    private enum TemporaryTrayReason { None, WindowClosed, Automation }
    private TemporaryTrayReason _temporaryTrayReason;
    internal bool IsAutomationBackground => _temporaryTrayReason == TemporaryTrayReason.Automation;
    internal bool IsInteractiveTrayMode => IsTrayApplicationMode && !IsAutomationBackground;
    internal bool IsUpdatingApplicationDisplayMode { get; private set; }

    public bool CanCustomizeInterfaceVisibility => SelectedApplicationDisplayMode == ApplicationDisplayMode.Complete;
    public string? ApplicationModeToolTip => CanCustomizeInterfaceVisibility ? null : ApplicationModeVisibilityHint;
    public string ApplicationModeVisibilityHint => IsLightweightApplicationMode
        ? LocalizationService.Get("ApplicationModeLightweightVisibilityHint")
        : IsTrayApplicationMode ? LocalizationService.Get("ApplicationModeTrayVisibilityHint") : string.Empty;

    public bool HideInterfaceDescriptions
    {
        get => !CanCustomizeInterfaceVisibility || Application.Current is not App app || app.UpdateSettings.HideInterfaceDescriptions;
        set
        {
            if (!CanCustomizeInterfaceVisibility) { OnPropertyChanged(); return; }
            if (Application.Current is not App app || app.UpdateSettings.HideInterfaceDescriptions == value) return;
            var previous = app.UpdateSettings.HideInterfaceDescriptions;
            app.UpdateSettings.HideInterfaceDescriptions = value;
            if (!app.SaveUpdateSettings())
            {
                app.UpdateSettings.HideInterfaceDescriptions = previous;
                ApplicationSettingsStatus = LocalizationService.Get("SetupSaveFailed");
            }
            else ApplicationSettingsStatus = string.Empty;
            app.RefreshInterfaceDescriptionVisibility();
            OnPropertyChanged();
        }
    }

    public bool HidePreviewToolbar
    {
        get => !CanCustomizeInterfaceVisibility || Application.Current is App app && app.UpdateSettings.HidePreviewToolbar;
        set => SetPreviewBarPreference(value, static settings => settings.HidePreviewToolbar,
            static (settings, hidden) => settings.HidePreviewToolbar = hidden);
    }

    public bool HidePreviewStatusBar
    {
        get => !CanCustomizeInterfaceVisibility || Application.Current is App app && app.UpdateSettings.HidePreviewStatusBar;
        set => SetPreviewBarPreference(value, static settings => settings.HidePreviewStatusBar,
            static (settings, hidden) => settings.HidePreviewStatusBar = hidden);
    }

    public bool MainPreviewRoundedCorners
    {
        get => Application.Current is not App app || app.UpdateSettings.MainPreviewRoundedCorners;
        set
        {
            if (Application.Current is not App app || MainPreviewRoundedCorners == value) return;
            var saved = app.TrySetUpdatePreference(
                settings => (settings.MainPreviewRoundedCorners, settings.MainPreviewPhoneFrame),
                (settings, appearance) =>
                {
                    settings.MainPreviewRoundedCorners = appearance.Item1;
                    settings.MainPreviewPhoneFrame = appearance.Item2;
                }, (value, false));
            MainPreviewAppearanceSaveFailed = !saved;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MainPreviewPhoneFrame));
        }
    }

    public bool MainPreviewPhoneFrame
    {
        get => MainPreviewRoundedCorners && Application.Current is App app && app.UpdateSettings.MainPreviewPhoneFrame;
        set
        {
            if (value && !MainPreviewRoundedCorners)
            {
                OnPropertyChanged();
                return;
            }
            if (Application.Current is not App app || MainPreviewPhoneFrame == value) return;
            MainPreviewAppearanceSaveFailed = !app.TrySetUpdatePreference(settings => settings.MainPreviewPhoneFrame,
                (settings, enabled) => settings.MainPreviewPhoneFrame = enabled, value);
            OnPropertyChanged();
        }
    }

    private bool _mainPreviewAppearanceSaveFailed;
    public bool MainPreviewAppearanceSaveFailed
    {
        get => _mainPreviewAppearanceSaveFailed;
        private set => Set(ref _mainPreviewAppearanceSaveFailed, value);
    }

    private bool _mainPreviewPhoneFrameApplyFailed;
    public bool MainPreviewPhoneFrameApplyFailed
    {
        get => _mainPreviewPhoneFrameApplyFailed;
        internal set => Set(ref _mainPreviewPhoneFrameApplyFailed, value);
    }

    private void SetPreviewBarPreference(bool value, Func<UpdateSettings, bool> get,
        Action<UpdateSettings, bool> set, [CallerMemberName] string? propertyName = null)
    {
        if (!CanCustomizeInterfaceVisibility) { OnPropertyChanged(propertyName); return; }
        if (Application.Current is not App app) return;
        var settings = app.UpdateSettings;
        var previous = get(settings);
        if (previous == value) return;
        set(settings, value);
        if (!app.SaveUpdateSettings())
        {
            set(settings, previous);
            ApplicationSettingsStatus = LocalizationService.Get("SetupSaveFailed");
        }
        else ApplicationSettingsStatus = string.Empty;
        OnPropertyChanged(propertyName);
    }

    public bool CloseMainWindowToTray
    {
        get => Application.Current is App app && app.UpdateSettings.CloseMainWindowToTray;
        set
        {
            if (Application.Current is not App app ||
                app.UpdateSettings.CloseMainWindowToTray == value) return;
            var previous = app.UpdateSettings.CloseMainWindowToTray;
            app.UpdateSettings.CloseMainWindowToTray = value;
            if (!app.SaveUpdateSettings()) app.UpdateSettings.CloseMainWindowToTray = previous;
            OnPropertyChanged();
        }
    }

    private ApplicationDisplayMode SavedApplicationDisplayMode =>
        (Application.Current as App)?.UpdateSettings.ApplicationDisplayMode ?? ApplicationDisplayMode.Complete;

    public bool CanRestoreMainWindowFromTray => _temporaryTrayReason != TemporaryTrayReason.None &&
        SavedApplicationDisplayMode != ApplicationDisplayMode.Tray;

    internal void EnterTrayOnMainWindowClose()
    {
        if (IsTrayApplicationMode) return;
        // Closing to tray is temporary; preserve the user's startup mode.
        _temporaryTrayReason = TemporaryTrayReason.WindowClosed;
        NotifyApplicationDisplayModeChanged();
    }

    internal void EnterAutomationBackground()
    {
        if (IsAutomationBackground) return;
        _temporaryTrayReason = TemporaryTrayReason.Automation;
        NotifyApplicationDisplayModeChanged();
    }

    internal void RestoreMainWindowFromTray()
    {
        if (!CanRestoreMainWindowFromTray) return;
        _temporaryTrayReason = TemporaryTrayReason.None;
        NotifyApplicationDisplayModeChanged();
    }

    private void NotifyApplicationDisplayModeChanged()
    {
        // Compact modes control effective visibility without replacing the
        // user's saved complete-mode preferences, including temporary tray use.
        IsUpdatingApplicationDisplayMode = true;
        try
        {
            if (Application.Current is App app) app.RefreshInterfaceDescriptionVisibility(HideInterfaceDescriptions);
            OnPropertyChanged(nameof(CanCustomizeInterfaceVisibility));
            OnPropertyChanged(nameof(ApplicationModeVisibilityHint));
            OnPropertyChanged(nameof(ApplicationModeToolTip));
            OnPropertyChanged(nameof(HideInterfaceDescriptions));
            OnPropertyChanged(nameof(HidePreviewToolbar));
            OnPropertyChanged(nameof(HidePreviewStatusBar));
            OnPropertyChanged(nameof(SelectedApplicationDisplayMode));
            OnPropertyChanged(nameof(IsLightweightApplicationMode));
            OnPropertyChanged(nameof(IsTrayApplicationMode));
            OnPropertyChanged(nameof(CanRestoreMainWindowFromTray));
        }
        finally { IsUpdatingApplicationDisplayMode = false; }
    }

    public ApplicationDisplayMode SelectedApplicationDisplayMode
    {
        get => _temporaryTrayReason == TemporaryTrayReason.None ? SavedApplicationDisplayMode : ApplicationDisplayMode.Tray;
        set
        {
            if (Application.Current is not App app ||
                (app.UpdateSettings.ApplicationDisplayMode == value && _temporaryTrayReason == TemporaryTrayReason.None)) return;
            if (!app.TrySetUpdatePreference(s => s.ApplicationDisplayMode, (s, mode) => s.ApplicationDisplayMode = mode, value))
            {
                ApplicationSettingsStatus = LocalizationService.Get("SetupSaveFailed");
                OnPropertyChanged(nameof(SelectedApplicationDisplayMode));
                return;
            }
            ApplicationSettingsStatus = string.Empty;
            _temporaryTrayReason = TemporaryTrayReason.None;
            NotifyApplicationDisplayModeChanged();
            AddDiagnosticLog(AppLog.Event("application_display_mode_changed",
                ("mode", value.ToString())));
        }
    }

    public bool IsLightweightApplicationMode =>
        SelectedApplicationDisplayMode == ApplicationDisplayMode.Lightweight;

    public bool IsTrayApplicationMode =>
        SelectedApplicationDisplayMode == ApplicationDisplayMode.Tray;

    private bool CanEnableBluetoothControlFor(string? deviceUdid) =>
        !_bluetoothControlEnabled && !_bluetoothControlStarting &&
        !_bluetoothControlStopping && !IsBusy && !IsDeviceControlBusy(deviceUdid) &&
        !string.IsNullOrWhiteSpace(deviceUdid) &&
        _sessions.TryGet(deviceUdid, out var session) && IsSessionPresentable(session);

    private bool CanEnableUsbControlFor(DeviceViewModel? device) =>
        !_bluetoothControlStarting && !_bluetoothControlStopping &&
        device?.IsPairedNetwork != true &&
        IsControlDeviceAvailable(device) && !IsDeviceControlBusy(device!.Udid);

    private bool CanEnableWirelessControlFor(DeviceViewModel? device) =>
        !_bluetoothControlStarting && !_bluetoothControlStopping &&
        IsControlDeviceAvailable(device) && !IsDeviceControlBusy(device!.Udid);

    private bool IsControlDeviceAvailable(DeviceViewModel? device) =>
        !_disposed && device is not null && !string.IsNullOrWhiteSpace(device.Udid) &&
        !device.IsMediaCast && device.State != ConnectionState.Disconnected && Devices.Contains(device);

    // AirPlay supplies the picture, but direct touch always goes through a
    // physically connected and trusted Apple USB device.
    private bool HasWiredUsbControlDevice => Devices.Any(device =>
        !device.IsWireless && !device.IsMediaCast && !device.IsPairedNetwork &&
        device.State != ConnectionState.UsbPresentNoMux);

    private string? GetUsbControlBinding(string mirrorUdid)
    {
        var identity = _identityResolver.Resolve(Devices.FirstOrDefault(d =>
            DeviceViewModel.UdidEquals(d.Udid, mirrorUdid)));
        return identity.AppleUdid;
    }

    private bool HasBluetoothControlTargetSession =>
        !string.IsNullOrWhiteSpace(_bluetoothControlDeviceUdid) &&
        _sessions.TryGet(_bluetoothControlDeviceUdid, out var session) &&
        IsSessionPresentable(session);
    public double BluetoothMouseSensitivity
    {
        get => _bluetoothMouseSensitivity;
        set
        {
            if (!double.IsFinite(value)) return;
            var clamped = Math.Clamp(value, 10, 1000);
            if (Set(ref _bluetoothMouseSensitivity, clamped))
            {
                NotifyMouseSettingsPending();
            }
        }
    }
    public double BluetoothWheelSensitivity
    {
        get => _bluetoothWheelSensitivity;
        set
        {
            if (!double.IsFinite(value)) return;
            if (Set(ref _bluetoothWheelSensitivity, Math.Clamp(value, 10, 1000)))
            {
                NotifyMouseSettingsPending();
            }
        }
    }
    public BluetoothMouseDirectionOption? SelectedBluetoothPortraitMouseDirection
    {
        get => BluetoothMouseDirections.FirstOrDefault(option =>
            option.Direction == _bluetoothPortraitMouseDirection);
        set
        {
            if (value is null ||
                !Set(ref _bluetoothPortraitMouseDirection, value.Direction)) return;
            NotifyMouseSettingsPending();
        }
    }
    public BluetoothMouseDirectionOption? SelectedBluetoothLandscapeMouseDirection
    {
        get => BluetoothMouseDirections.FirstOrDefault(option =>
            option.Direction == _bluetoothLandscapeMouseDirection);
        set
        {
            if (value is null ||
                !Set(ref _bluetoothLandscapeMouseDirection, value.Direction)) return;
            NotifyMouseSettingsPending();
        }
    }
    public bool BluetoothMouseReverseHorizontal
    {
        get => _bluetoothMouseReverseHorizontal;
        set
        {
            if (Set(ref _bluetoothMouseReverseHorizontal, value))
            {
                NotifyMouseSettingsPending();
            }
        }
    }
    public bool BluetoothMouseReverseVertical
    {
        get => _bluetoothMouseReverseVertical;
        set
        {
            if (Set(ref _bluetoothMouseReverseVertical, value))
            {
                NotifyMouseSettingsPending();
            }
        }
    }
    public string BluetoothDeviceOrientationDisplay =>
        LocalizationService.Format("BluetoothCurrentOrientationFormat",
            LocalizationService.Get(BluetoothMouseOrientationMapper.Detect(
                SourceVideoWidth, SourceVideoHeight) switch
            {
                BluetoothDeviceOrientation.Portrait => "BluetoothDeviceOrientationPortrait",
                BluetoothDeviceOrientation.Landscape => "BluetoothDeviceOrientationLandscape",
                _ => "BluetoothDeviceOrientationUnknown",
            }),
            SourceVideoWidth > 0 && SourceVideoHeight > 0
                ? $"{SourceVideoWidth}×{SourceVideoHeight}" : "—");
    internal double AppliedBluetoothMouseSensitivity => _appliedBluetoothMouseSensitivity;
    internal double AppliedBluetoothWheelSensitivity => _appliedBluetoothWheelSensitivity;
    internal BluetoothMouseDirection AppliedBluetoothPortraitMouseDirection =>
        _appliedBluetoothPortraitMouseDirection;
    internal BluetoothMouseDirection AppliedBluetoothLandscapeMouseDirection =>
        _appliedBluetoothLandscapeMouseDirection;
    internal bool AppliedBluetoothMouseReverseHorizontal =>
        _appliedBluetoothMouseReverseHorizontal;
    internal bool AppliedBluetoothMouseReverseVertical =>
        _appliedBluetoothMouseReverseVertical;
    public bool CanConfigureBluetoothWindowMouse => !_bluetoothControlEnabled &&
        !_bluetoothControlStarting && !_bluetoothControlStopping;
    public bool CanSelectPointerMode => CanConfigureBluetoothWindowMouse ||
        (_bluetoothControlEnabled && !_bluetoothControlStarting && !_bluetoothControlStopping &&
            !_reverseControlSetupActive && !BluetoothWindowMouseEnabled && !BluetoothUsesAbsoluteMouse);
    internal bool BluetoothUsesAbsoluteMouse => _bluetoothControl.UsesAbsoluteMouse;
    private string _visualMessage = "";
    public string VisualMessage
    {
        get => _visualMessage;
        internal set => Set(ref _visualMessage, value);
    }

    internal bool VisualPointer => PointerMode == BluetoothPointerMode.Visual;
    internal bool BluetoothWindowMouseEnabled => PointerMode == BluetoothPointerMode.Absolute;
    internal bool ShowDesktopPointer => PointerMode != BluetoothPointerMode.Hidden;

    private void NotifyBluetoothModeAvailability()
    {
        OnPropertyChanged(nameof(CanConfigureBluetoothWindowMouse));
        OnPropertyChanged(nameof(CanSelectPointerMode));
    }

    public BluetoothPointerMode PointerMode
    {
        get => (Application.Current as App)?.UpdateSettings.PointerMode ?? BluetoothPointerMode.Hidden;
        set
        {
            if (value == PointerMode) return;
            if (Application.Current is not App app || !Enum.IsDefined(value) || !CanSelectPointerMode ||
                (value == BluetoothPointerMode.Absolute && !CanConfigureBluetoothWindowMouse))
            {
                OnPropertyChanged(nameof(PointerMode));
                return;
            }
            if (!app.TrySetUpdatePreference(s => s.PointerMode, (s, v) => s.PointerMode = v, value))
            {
                MouseSettingsStatus = LocalizationService.Get("BluetoothMouseSettingsSaveFailed");
                SetRawSettingsStatus(MouseSettingsStatus);
                BluetoothSensitivitySettingsStatus = MouseSettingsStatus;
            }
            else
            {
                ClearMouseSettingsStatus();
                BluetoothSensitivitySettingsStatus = string.Empty;
            }
            OnPropertyChanged(nameof(PointerMode));
            NotifyBluetoothModeAvailability();
        }
    }

    private string _applicationSettingsStatus = string.Empty;
    public string ApplicationSettingsStatus
    {
        get => LocalizationService.RefreshText(_applicationSettingsStatus);
        internal set => Set(ref _applicationSettingsStatus, value);
    }

    public bool HasPendingBluetoothSensitivitySettings => SelectedDevice is { IsMediaCast: false } && Application.Current is App &&
        (Math.Abs(_bluetoothMouseSensitivity - ControlPreferencesFor(SelectedDevice?.Udid).MouseSensitivity) > 0.001 ||
         Math.Abs(_bluetoothWheelSensitivity - ControlPreferencesFor(SelectedDevice?.Udid).WheelSensitivity) > 0.001);
    public bool HasPendingMouseDirectionSettings => SelectedDevice is { IsMediaCast: false } && Application.Current is App &&
        ((int)_bluetoothPortraitMouseDirection != ControlPreferencesFor(SelectedDevice?.Udid).PortraitDirection ||
         (int)_bluetoothLandscapeMouseDirection != ControlPreferencesFor(SelectedDevice?.Udid).LandscapeDirection ||
         _bluetoothMouseReverseHorizontal != ControlPreferencesFor(SelectedDevice?.Udid).ReverseHorizontal ||
         _bluetoothMouseReverseVertical != ControlPreferencesFor(SelectedDevice?.Udid).ReverseVertical);
    public bool HasPendingBluetoothMouseSettings =>
        HasPendingBluetoothSensitivitySettings || HasPendingMouseDirectionSettings;

    private void NotifyMouseSettingsPending()
    {
        OnPropertyChanged(nameof(HasPendingBluetoothMouseSettings));
        OnPropertyChanged(nameof(HasPendingBluetoothSensitivitySettings));
        OnPropertyChanged(nameof(HasPendingMouseDirectionSettings));
        ApplyBluetoothMouseSettingsCommand?.NotifyCanExecuteChanged();
        ApplyMouseDirectionSettingsCommand?.NotifyCanExecuteChanged();
        ApplyBluetoothSensitivitySettingsCommand?.NotifyCanExecuteChanged();
    }

    private string _mouseDirectionSettingsStatus = string.Empty;
    public string MouseDirectionSettingsStatus
    {
        get => LocalizationService.RefreshText(_mouseDirectionSettingsStatus);
        private set => Set(ref _mouseDirectionSettingsStatus, value);
    }
    private string _bluetoothSensitivitySettingsStatus = string.Empty;
    public string BluetoothSensitivitySettingsStatus
    {
        get => LocalizationService.RefreshText(_bluetoothSensitivitySettingsStatus);
        private set => Set(ref _bluetoothSensitivitySettingsStatus, value);
    }

    private string _mouseSettingsStatus = string.Empty;
    public string MouseSettingsStatus
    {
        get => LocalizationService.RefreshText(_mouseSettingsStatus);
        private set => Set(ref _mouseSettingsStatus, value);
    }

    private void ClearMouseSettingsStatus()
    {
        if (MouseSettingsStatus.Length > 0 && SettingsStatus == MouseSettingsStatus)
            SetRawSettingsStatus(string.Empty);
        MouseSettingsStatus = string.Empty;
    }

    private void ApplyBluetoothMouseSettings() => ApplyMouseSettings(direction: true, sensitivity: true);

    private void ApplyMouseSettings(bool direction, bool sensitivity)
    {
        if (Application.Current is not App app) return;
        var snapshot = app.UpdateSettings.Clone();
        var preferences = ControlPreferencesFor(SelectedDevice?.Udid);
        if (sensitivity) preferences = preferences with
            { MouseSensitivity = _bluetoothMouseSensitivity, WheelSensitivity = _bluetoothWheelSensitivity };
        if (direction) preferences = preferences with
        {
            PortraitDirection = (int)_bluetoothPortraitMouseDirection,
            LandscapeDirection = (int)_bluetoothLandscapeMouseDirection,
            ReverseHorizontal = _bluetoothMouseReverseHorizontal, ReverseVertical = _bluetoothMouseReverseVertical,
        };
        if (SelectedDevice?.Udid is not { } target) return;
        app.UpdateSettings.DeviceControlPreferences[target] = preferences;
        if (!app.SaveUpdateSettings())
        {
            app.RestoreUpdateSettings(snapshot);
            MouseSettingsStatus = LocalizationService.Get("BluetoothMouseSettingsSaveFailed");
            SetRawSettingsStatus(MouseSettingsStatus);
            if (direction) MouseDirectionSettingsStatus = MouseSettingsStatus;
            if (sensitivity) BluetoothSensitivitySettingsStatus = MouseSettingsStatus;
            NotifyMouseSettingsPending();
            return;
        }
        _appliedDeviceControlPreferences[target] = preferences;
        ClearMouseSettingsStatus();
        if (sensitivity)
        {
            _appliedBluetoothMouseSensitivity = _bluetoothMouseSensitivity;
            _appliedBluetoothWheelSensitivity = _bluetoothWheelSensitivity;
            BluetoothSensitivitySettingsStatus = string.Empty;
        }
        if (direction)
        {
            _appliedBluetoothPortraitMouseDirection = _bluetoothPortraitMouseDirection;
            _appliedBluetoothLandscapeMouseDirection = _bluetoothLandscapeMouseDirection;
            _appliedBluetoothMouseReverseHorizontal = _bluetoothMouseReverseHorizontal;
            _appliedBluetoothMouseReverseVertical = _bluetoothMouseReverseVertical;
            MouseDirectionSettingsStatus = string.Empty;
        }
        AddDiagnosticLog(AppLog.Event("bluetooth_mouse_settings_applied",
            ("direction_applied", direction), ("sensitivity_applied", sensitivity),
            ("mouse_sensitivity", _appliedBluetoothMouseSensitivity),
            ("wheel_sensitivity", _appliedBluetoothWheelSensitivity),
            ("portrait_direction", (int)_appliedBluetoothPortraitMouseDirection),
            ("landscape_direction", (int)_appliedBluetoothLandscapeMouseDirection),
            ("reverse_horizontal", _appliedBluetoothMouseReverseHorizontal),
            ("reverse_vertical", _appliedBluetoothMouseReverseVertical)));
        NotifyMouseSettingsPending();
    }
    public bool IsAdvancedMode { get => _advancedMode; private set { if (Set(ref _advancedMode, value)) OnPropertyChanged(nameof(AdvancedSettingsVisibility)); } }
    public bool IsWirelessSelected => SelectedDevice?.IsWireless == true;
    public bool IsMediaCasting => _isMediaCasting;
    public bool IsMediaCastSelected => SelectedDevice?.IsMediaCast == true;
    public Visibility WiredVideoLimitSettingsVisibility => IsWirelessSelected || IsMediaCastSelected
        ? Visibility.Collapsed : Visibility.Visible;
    public Visibility VideoSettingsVisibility => SelectedDevice is not null &&
        !IsMediaCastSelected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WirelessActualVideoSettingsVisibility => IsWirelessSelected && !IsMediaCastSelected
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProjectionProtocolSettingsVisibility => IsMediaCastSelected
        ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UsbProjectionSettingsVisibility =>
        SelectedDevice is { IsWireless: false, IsMediaCast: false, IsPairedNetwork: false }
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AdvancedSettingsVisibility => IsAdvancedMode && !IsWirelessSelected &&
        !IsMediaCastSelected &&
        CurrentUsbProjectionMode == UsbProjectionMode.AirPlay
        ? Visibility.Visible : Visibility.Collapsed;

    public DeviceViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set => SetSelectedDevice(value, updateDriverStatus: true);
    }

    public string EnvironmentStatus { get => LocalizationService.RefreshText(_environmentStatus); private set => Set(ref _environmentStatus, value); }
    public string CaptureStatus { get => LocalizationService.RefreshText(_captureStatus); private set => Set(ref _captureStatus, value); }
    private bool _wirelessVideoStalled;
    public Visibility CaptureWarningVisibility => _wirelessVideoStalled
        ? Visibility.Visible : Visibility.Collapsed;
    private bool _usbOrientationWarning;
    public Visibility UsbOrientationWarningVisibility => _usbOrientationWarning
        ? Visibility.Visible : Visibility.Collapsed;
    public string DriverState { get => LocalizationService.RefreshText(_driverState); private set => Set(ref _driverState, value); }
    // Editing either settings window must not affect automatic receiver starts.
    private string _wirelessReceiverName = WirelessReceiverConfiguration.DefaultReceiverName;
    internal WirelessDisplayProfile WirelessProfileDraft { get; private set; } =
        WirelessReceiverConfiguration.DefaultDisplayProfile;
    public string WirelessReceiverName
    {
        get => _wirelessReceiverName;
        set
        {
            if (string.Equals(_wirelessReceiverName, value, StringComparison.Ordinal)) return;
            _wirelessReceiverName = value;
            OnPropertyChanged();
            ApplyWirelessSettingsCommand.NotifyCanExecuteChanged();
        }
    }
    private string _activeWirelessReceiverName = string.Empty;
    public string ActiveWirelessReceiverName
    {
        get => _activeWirelessReceiverName;
        private set
        {
            if (Set(ref _activeWirelessReceiverName, value))
                OnPropertyChanged(nameof(AirPlaySelectionInstruction));
        }
    }
    public string AirPlaySelectionInstruction => string.IsNullOrEmpty(ActiveWirelessReceiverName)
        ? string.Empty
        : LocalizationService.Format("ConnectHomeAirPlaySelectName", ActiveWirelessReceiverName);
    public string WirelessStatus { get => LocalizationService.RefreshText(_wirelessStatus); private set => Set(ref _wirelessStatus, value); }
    private bool _isWirelessReceiverStarting;
    public bool IsWirelessReceiverStarting
    { get => _isWirelessReceiverStarting; private set => Set(ref _isWirelessReceiverStarting, value); }
    private string _wirelessRaopPortText = WirelessReceiverConfiguration.DefaultRaopPort.ToString(CultureInfo.InvariantCulture);
    private int? _wirelessRaopUnavailablePort;
    public string WirelessRaopPortText
    {
        get => _wirelessRaopPortText;
        set
        {
            if (!Set(ref _wirelessRaopPortText, value)) return;
            _wirelessRaopUnavailablePort = null;
            OnPropertyChanged(nameof(WirelessRaopPortValidation));
            OnPropertyChanged(nameof(WirelessRaopPortValidationVisibility));
        }
    }
    public Visibility WirelessRaopPortVisibility => _selectedWirelessReceiverBackend == WirelessReceiverBackend.Original
        ? Visibility.Visible : Visibility.Collapsed;
    private bool TryGetWirelessRaopPort(out int port) =>
        int.TryParse(WirelessRaopPortText, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
        WirelessReceiverConfiguration.IsValidRaopPort(port);
    public string WirelessRaopPortValidation => !TryGetWirelessRaopPort(out var port)
        ? LocalizationService.Get("WirelessRaopPortInvalid") : _wirelessRaopUnavailablePort == port
        ? LocalizationService.Format("WirelessRaopPortUnavailableFormat", port) : string.Empty;
    public Visibility WirelessRaopPortValidationVisibility => string.IsNullOrEmpty(WirelessRaopPortValidation)
        ? Visibility.Collapsed : Visibility.Visible;
    public string MediaCastReceiverName => WirelessReceiverConfiguration.MediaReceiverName;
    public string MediaCastStatus { get => LocalizationService.RefreshText(_mediaCastStatus); private set => Set(ref _mediaCastStatus, value); }
    public WirelessReceiverBackendOption SelectedWirelessReceiverBackend
    {
        get => WirelessReceiverConfiguration.GetBackendOption(
            _selectedWirelessReceiverBackend);
        set
        {
            if (value is null) return;
            var backend = WirelessReceiverConfiguration.NormalizeBackend(value.Backend);
            if (_selectedWirelessReceiverBackend == backend) return;
            _selectedWirelessReceiverBackend = backend;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WirelessRaopPortVisibility));
            ApplyWirelessSettingsCommand.NotifyCanExecuteChanged();
        }
    }
    public WirelessDisplayProfile SelectedWirelessDisplayProfile
    {
        get => WirelessReceiverConfiguration.ProfileForSavedId(WirelessProfileDraft.Id);
        set
        {
            if (value is null || WirelessProfileDraft.Id == value.Id) return;
            WirelessProfileDraft = value.WithFrameRate(SelectedWirelessFrameRate);
            OnPropertyChanged();
            ApplyWirelessSettingsCommand.NotifyCanExecuteChanged();
            if (!SetupActive && WirelessReceiverConfiguration.RequiresOriginalQualityWarning(value))
            {
                AppPromptWindow.Inform(
                    LocalizationService.Get("WirelessOriginalQualityWarningTitle"),
                    LocalizationService.Get("WirelessOriginalQualityWarningBody"));
            }
        }
    }
    public int SelectedWirelessFrameRate
    {
        get => (int)WirelessProfileDraft.FrameRate;
        set
        {
            if (value == SelectedWirelessFrameRate || !WirelessFrameRates.Contains(value)) return;
            WirelessProfileDraft = WirelessProfileDraft.WithFrameRate(value);
            OnPropertyChanged();
            ApplyWirelessSettingsCommand.NotifyCanExecuteChanged();
        }
    }
    public string AppliedWirelessProfileDisplay => _wireless.Ready ? LocalizationService.Format(
        "WirelessProfileAppliedFormat", _wireless.AppliedProfile.Label) : string.Empty;
    private DeviceCaptureState? CurrentDeviceSession => SelectedDevice is null ? null :
        _sessions.Get(SelectedDevice.Udid);
    // Keep the preview available while draining a recording, but never present
    // or query the handle once native teardown begins. Exposed as ulong for
    // binding/interop consumers; the SafeHandle itself stays in DeviceCaptureState.
    public ulong CurrentSessionHandle => IsSessionPresentable(CurrentDeviceSession)
        ? CurrentDeviceSession!.Handle?.RawHandle ?? 0
        : 0;
    public bool HasCaptureSession => CurrentDeviceSession?.HasSession == true;
    public bool IsCaptureStopping => CurrentDeviceSession?.IsStopping == true;
    internal bool HasAnyCaptureSession => _sessions.AnySession;
    // Media casting is a virtual source, so it has no native capture session
    // handle. Keep the preview/output surface visible while that source is
    // active instead of tying the toolbar to USB/AirPlay sessions only.
    public Visibility PreviewAndObsVisibility => CurrentSessionHandle != 0 ||
        IsMediaCasting ? Visibility.Visible : Visibility.Collapsed;
    public bool IsCapturing { get => _isCapturing; private set { if (Set(ref _isCapturing, value)) { StartCommand.NotifyCanExecuteChanged(); StopCommand.NotifyCanExecuteChanged(); } } }
    public bool IsAudioOnlyAirPlay => _isAudioOnlyAirPlay;
    public bool IsVideoProtected => CurrentDeviceSession?.VideoProtected == true;
    public bool CanUseVisualPreviewTools =>
        (HasCaptureSession || IsMediaCasting) && !IsAudioOnlyAirPlay &&
        !IsVideoProtected;
    public bool CanOpenPreviewMediaOutput => CanUseVisualPreviewTools || IsVirtualCameraOutputRunning;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            _reconnectControlCommand?.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            StartBluetoothControlCommand?.NotifyCanExecuteChanged();
            StopBluetoothControlCommand?.NotifyCanExecuteChanged();
            ToggleBluetoothControlCommand?.NotifyCanExecuteChanged();
            ToggleUsbControlCommand?.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanStartBluetoothControl));
            OnPropertyChanged(nameof(CanStopBluetoothControl));
            OnPropertyChanged(nameof(CanToggleBluetoothControl));
            OnPropertyChanged(nameof(CanToggleUsbControl));
            ApplyVideoSettingsCommand.NotifyCanExecuteChanged();
            MoreImageSettingsCommand.NotifyCanExecuteChanged();
            ApplyWirelessSettingsCommand.NotifyCanExecuteChanged();
            MediaCastStopCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanChangeUsbProjectionMode));
            OnPropertyChanged(nameof(CanChangeVideoPipeline));
            OnPropertyChanged(nameof(CanChangeDecoderPipeline));
            OnPropertyChanged(nameof(CanOpenImageSettings));
            NotifyMediaOutputStateChanged();
            foreach (var window in _imageSettingsWindows.Values.ToArray())
                window.SetEditingEnabled(!value);
        }
    }
    private bool IsSettingsInteractionBlocked => IsBusy || _isSettingsDialogOpen;
    public string DeviceCount => LocalizationService.Format("DeviceCountFormat", DeviceCards.Count);
    public string SelectedName => SelectedDevice?.DisplayName ?? LocalizationService.Get("NoDeviceSelected");
    public string SelectedModel => SelectedDevice?.ModelDisplay ?? "—";
    public string SelectedOs => SelectedDevice?.OsDisplay ?? "—";
    public string SelectedUdid => SelectedDevice?.Udid ?? "—";
    public string SelectedConnection => SelectedDevice?.ConnectionType ?? "USB";
    public string SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _selectedLanguage) return;
            if (LocalizationService.SetLanguage(value)) return;
            OnPropertyChanged(nameof(SelectedLanguage));
            SetSettingsStatus("SetupSaveFailed");
        }
    }
    public string Resolution { get => _resolution; private set => Set(ref _resolution, value); }
    public uint SourceVideoWidth => _sourceVideoWidth;
    public uint SourceVideoHeight => _sourceVideoHeight;
    public string FpsDisplay { get => _fpsDisplay; private set => Set(ref _fpsDisplay, value); }
    public string LatencyDisplay { get => _latencyDisplay; private set => Set(ref _latencyDisplay, value); }
    public string AudioDisplay
    {
        get => LocalizationService.RefreshText(_audioDisplay);
        private set
        {
            if (Set(ref _audioDisplay, value)) OnPropertyChanged(nameof(AudioDetailDisplay));
        }
    }
    public string ProtectedAudioDisplay
    {
        get => LocalizationService.RefreshText(_protectedAudioDisplay);
        private set => Set(ref _protectedAudioDisplay, value);
    }
    public string AudioDetailDisplay => IsMediaCastSelected
        ? LocalizationService.Get("MediaCastSystemDecoder")
        : IsAudioOnlyAirPlay ? LocalizationService.Get("WirelessMusicAudioFormat")
        : _audioDisplay == NoStatistic ? LocalizationService.Get("AudioStatisticsDescription") : "PCM";
    public ResolutionPreset SelectedResolutionPreset
    {
        get => _selectedResolutionPreset;
        set
        {
            if (value is null || IsSettingsInteractionBlocked) return;
            var state = SelectedDevice is { IsMediaCast: false } selected ? GetOrCreateDeviceState(selected) : null;
            if (!Set(ref _selectedResolutionPreset, value)) return;
            if (state is { } session)
            {
                var previousWidth = session.RenderWidth;
                var previousHeight = session.RenderHeight;
                session.RenderWidth = value.Width;
                session.RenderHeight = value.Height;
                SaveAndApplyInlineVideoSettings(session, () =>
                {
                    session.RenderWidth = previousWidth;
                    session.RenderHeight = previousHeight;
                });
            }
            OnPropertyChanged(nameof(TargetResolutionDisplay));
        }
    }

    private IReadOnlyList<PreviewAdapterOption>? _previewAdapters;
    public IReadOnlyList<PreviewAdapterOption> PreviewAdapters => _previewAdapters ??=
        [new(0, string.Empty), .. NativeCore.GetPreviewAdapters().Select(gpu => new PreviewAdapterOption(gpu.Key, gpu.Name))];

    private Task? _adapterProbe;
    // Visibility changes can run on the UI thread without a synchronization
    // context. Keep the post-probe property notifications on the dispatcher.
    internal Task ProbeInterpolationAdaptersAsync()
    {
        if (_disposed) return Task.CompletedTask;
        return _adapterProbe ??= Application.Current.Dispatcher.InvokeAsync(ProbeAsync).Task.Unwrap();
    }

    private async Task ProbeAsync()
    {
        if (_disposed) return;
        var adapters = PreviewAdapters.Where(a => a.Key != 0).ToArray();
        var token = _shutdownCancellation.Token;
        var capabilities = await Task.Run(() =>
        {
            var results = new uint[adapters.Length];
            for (var i = 0; i < adapters.Length; i++)
            {
                if (token.IsCancellationRequested) break;
                results[i] = NativeCore.GetPreviewAdapterCapabilities(adapters[i].Key);
            }
            return results;
        });
        if (_disposed || token.IsCancellationRequested) return;
        for (var i = 0; i < adapters.Length; i++) adapters[i].Capabilities = capabilities[i];
        _adaptersReady = true;
        UpdateAdapterCompatibility();
        OnPropertyChanged(nameof(HasNvidiaAdapter));
        OnPropertyChanged(nameof(HasDlss));
        OnPropertyChanged(nameof(HasFsr));
        OnPropertyChanged(nameof(DlssLabel));
        OnPropertyChanged(nameof(FsrLabel));
        NotifyMfg();
        NotifyPreviewRate();
    }

    private bool _adaptersReady;
    private void UpdateAdapterCompatibility()
    {
        if (_previewAdapters is null) return;
        foreach (var adapter in _previewAdapters)
            adapter.UpdateCompatibility(CurrentDeviceSession?.InterpolationMode ?? 0);
    }

    public PreviewAdapterOption? SelectedInterpolationAdapter
    {
        get => PreviewAdapters.FirstOrDefault(gpu => gpu.Key == CurrentDeviceSession?.InterpolationAdapter)
            ?? PreviewAdapters[0];
        set
        {
            if (value is null || CurrentDeviceSession is not { } state || value.Key == state.InterpolationAdapter) return;
            if (!value.Supports(state.InterpolationMode))
            {
                OnPropertyChanged(nameof(SelectedInterpolationAdapter));
                return;
            }
            ChangeInterpolation(state, adapter: value.Key);
        }
    }

    public bool HasNvidiaAdapter => PreviewAdapters.Any(gpu => gpu.IsNvidia);

    private uint _activeInterpolationMode;
    public bool HasRifeLite => _framesReady;
    public bool HasRife => _framesReady;
    public bool HasDlss => PreviewAdapters.Any(a => a.Key != 0 && a.Supports(11)) && _framesReady;
    public bool HasFsr => PreviewAdapters.Any(a => a.Key != 0 && a.Supports(12)) && _framesReady;
    private string EngineLabel(string key, bool installed, bool supported = true, bool nvidia = false)
    {
        var label = LocalizationService.Get(key);
        if (!installed) return LocalizationService.Format("InterpolationMissingFormat", label);
        if (!_adaptersReady || supported) return label;
        return LocalizationService.Format(nvidia && !HasNvidiaAdapter
            ? "InterpolationNeedsNvidiaFormat" : "InterpolationUnsupportedFormat", label);
    }
    public string RifeLiteLabel => EngineLabel("InterpolationRifeLite", HasRifeLite);
    public string RifeLabel => EngineLabel("InterpolationRife", HasRife);
    public string DlssLabel => EngineLabel("InterpolationDlss", _framesReady, HasDlss, true);
    public string FsrLabel => EngineLabel("InterpolationFsr", _framesReady, HasFsr);

    internal string InterpolationStatus => !InterpolationEnabled ? string.Empty : _activeInterpolationMode switch
    {
        5 => LocalizationService.Format("InterpolationActiveFormat", LocalizationService.Get("InterpolationRifeLite")),
        6 => LocalizationService.Format("InterpolationActiveFormat", LocalizationService.Get("InterpolationRife")),
        11 => LocalizationService.Format("InterpolationActiveFormat", LocalizationService.Get("InterpolationDlss")),
        13 => LocalizationService.Get("DlssBypassed"),
        12 => LocalizationService.Format("InterpolationActiveFormat", LocalizationService.Get("InterpolationFsr")),
        9 => LocalizationService.Get("InterpolationSdrRequired"),
        10 => LocalizationService.Get("InterpolationOverloaded"),
        _ when InterpolationMode == 3 && (!_framesReady || (_adaptersReady && !HasDlss)) => DlssLabel,
        _ when InterpolationMode == 4 && (!_framesReady || (_adaptersReady && !HasFsr)) => FsrLabel,
        _ when InterpolationMode == 2 && !HasRife => RifeLabel,
        _ when InterpolationMode == 1 && !HasRifeLite => RifeLiteLabel,
        _ when InterpolationMode == 0 && !HasRifeLite => LocalizationService.Get("InterpolationMissingRuntime"),
        8 when InterpolationMode == 3 => LocalizationService.Get("InterpolationDlssError"),
        8 when InterpolationMode == 4 => LocalizationService.Get("InterpolationFsrError"),
        8 => LocalizationService.Get("InterpolationUnavailable"),
        0 when CurrentDeviceSession?.HasSession == true => LocalizationService.Get("InterpolationWaiting"),
        _ => string.Empty
    };

    private bool InterpolationFailed => InterpolationEnabled && _activeInterpolationMode is 8 or 9 or 10;
    public string InterpolationWarning => InterpolationFailed ? InterpolationStatus : string.Empty;
    public Visibility InterpolationWarningVisibility => InterpolationFailed ? Visibility.Visible : Visibility.Collapsed;
    public string PreviewRateHint => string.IsNullOrEmpty(InterpolationStatus)
        ? LocalizationService.Get("PreviewRateHelp")
        : $"{LocalizationService.Get("PreviewRateHelp")}\n{InterpolationStatus}";

    private void NotifyPreviewRate()
    {
        OnPropertyChanged(nameof(PreviewRateHint));
        OnPropertyChanged(nameof(InterpolationWarning));
        OnPropertyChanged(nameof(InterpolationWarningVisibility));
        OnPropertyChanged(nameof(TargetFpsDisplay));
    }

    private void UpdatePreviewRate(double fps, uint mode, uint target)
    {
        PreviewFpsDisplay = double.IsFinite(fps) && fps >= 0 ? $"{fps:F1}" : NoStatistic;
        UpdateInterpolationStatus(InterpolationEnabled ? mode : 0);
        UpdateInterpolationTarget(InterpolationEnabled && InterpolationRateLocked ? (int)target : 0);
    }

    private void UpdateInterpolationStatus(uint mode)
    {
        if (_activeInterpolationMode == mode) return;
        _activeInterpolationMode = mode;
        NotifyPreviewRate();
    }

    public int InterpolationMode
    {
        // The UI indices stay contiguous. IDs 1–4 and 7 belonged to retired providers.
        get => CurrentDeviceSession?.InterpolationMode switch { 5 => 1, 6 => 2, 11 => 3, 12 => 4, _ => 0 };
        set
        {
            if (value is < 0 or > 4 || CurrentDeviceSession is not { } state || value == InterpolationMode) return;
            var engine = value switch { 1 => 5, 2 => 6, 3 => 11, 4 => 12, _ => 0 };
            if ((engine == 11 && !HasDlss) || (engine == 12 && !HasFsr))
            {
                OnPropertyChanged(nameof(InterpolationMode));
                return;
            }
            // Persist Auto as zero. The renderer chooses the fastest compatible adapter.
            var compatible = SelectedInterpolationAdapter?.Supports(engine) == true;
            ChangeInterpolation(state, mode: engine, adapter: compatible ? null : 0U);
        }
    }

    public bool InterpolationEnabled
    {
        get => CurrentDeviceSession?.InterpolationEnabled == true;
        set
        {
            if (CurrentDeviceSession is { } state && state.InterpolationEnabled != value)
                ChangeInterpolation(state, enabled: value);
        }
    }

    private int _liveInterpolationTarget;
    public bool CanChooseInterpolationRate => InterpolationMode is not (3 or 4);
    public int DlssRateIndex
    {
        get => Math.Max(0, (CurrentDeviceSession?.DlssMultiplier ?? 2) - 1);
        set
        {
            if (InterpolationMode == 3 && value is >= 0 and <= 5 &&
                CurrentDeviceSession is { } state && value != DlssRateIndex)
                ChangeInterpolation(state, dlssMultiplier: value == 0 ? 0 : value + 1);
        }
    }
    public int InterpolationRateIndex
    {
        get => !CanChooseInterpolationRate ? 1 : Math.Max(0, (CurrentDeviceSession?.InterpolationMultiplier ?? 0) - 1);
        set
        {
            if (CanChooseInterpolationRate && value is >= 0 and <= 3 && CurrentDeviceSession is { } state && value != InterpolationRateIndex)
                ChangeInterpolation(state, multiplier: value == 0 ? 0 : value + 1);
        }
    }

    public bool InterpolationRateLocked => InterpolationRateIndex > 0;

    private void UpdateInterpolationTarget(int target)
    {
        if (_liveInterpolationTarget == target) return;
        _liveInterpolationTarget = target;
        OnPropertyChanged(nameof(TargetFpsDisplay));
    }

    public string InterpolationTarget
    {
        get => (CurrentDeviceSession?.InterpolationFps ?? 120).ToString(CultureInfo.InvariantCulture);
        set
        {
            if (CurrentDeviceSession is not { } state) return;
            if (InterpolationRateLocked) return;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var fps) ||
                fps is < 1 or > 1000)
            {
                SetSettingsStatus("InterpolationInvalidRate");
                OnPropertyChanged();
                return;
            }
            ChangeInterpolation(state, fps: fps);
        }
    }

    private void ChangeInterpolation(DeviceCaptureState state, bool? enabled = null, int? fps = null,
        int? mode = null, uint? adapter = null, int? multiplier = null, int? dlssMultiplier = null)
    {
        if (!CanChangeDecoderPipeline || state.IsStarting || state.IsStopping)
        {
            NotifyInterpolationSettings();
            return;
        }
        var previous = (state.InterpolationEnabled, state.InterpolationFps,
            state.InterpolationMode, state.InterpolationAdapter, state.InterpolationMultiplier, state.DlssMultiplier);
        var oldOptions = _framesReady ? state.PreviewInterpolation : default;
        state.InterpolationEnabled = enabled ?? state.InterpolationEnabled;
        state.InterpolationFps = fps ?? state.InterpolationFps;
        state.InterpolationMode = mode ?? state.InterpolationMode;
        state.InterpolationMultiplier = multiplier ?? state.InterpolationMultiplier;
        state.DlssMultiplier = dlssMultiplier ?? state.DlssMultiplier;
        state.InterpolationAdapter = adapter ?? state.InterpolationAdapter;
        var options = _framesReady ? state.PreviewInterpolation : default;
        var handle = state.HasSession && options != oldOptions ? state.Handle : null;
        var applied = handle is null ? (Success: true, Message: string.Empty)
            : _core.SetDeviceInterpolation(handle, options);
        if (!applied.Success || !PersistDeviceVideoPreferences(state))
        {
            (state.InterpolationEnabled, state.InterpolationFps,
                state.InterpolationMode, state.InterpolationAdapter, state.InterpolationMultiplier, state.DlssMultiplier) = previous;
            if (!applied.Success) SetRawSettingsStatus(applied.Message);
            else if (handle is not null) _core.SetDeviceInterpolation(handle, oldOptions);
        }
        else SetRawSettingsStatus(string.Empty);
        NotifyInterpolationSettings();
    }

    private void NotifyInterpolationSettings()
    {
        UpdateAdapterCompatibility();
        _activeInterpolationMode = 0;
        NotifyPreviewRate();
        UpdateInterpolationTarget(0);
        OnPropertyChanged(nameof(CanChooseInterpolationRate));
        OnPropertyChanged(nameof(InterpolationRateIndex));
        OnPropertyChanged(nameof(DlssRateIndex));
        OnPropertyChanged(nameof(InterpolationRateLocked));
        OnPropertyChanged(nameof(InterpolationMode));
        OnPropertyChanged(nameof(SelectedInterpolationAdapter));
        OnPropertyChanged(nameof(InterpolationEnabled));
        OnPropertyChanged(nameof(InterpolationTarget));
        OnPropertyChanged(nameof(TargetFpsDisplay));
    }

    public int SelectedFrameRate
    {
        get => _selectedFrameRate;
        set
        {
            if (IsSettingsInteractionBlocked) return;
            var state = SelectedDevice is { IsMediaCast: false } selected ? GetOrCreateDeviceState(selected) : null;
            if (!Set(ref _selectedFrameRate, value)) return;
            if (state is { } session)
            {
                var previous = session.FrameRate;
                session.FrameRate = value;
                SaveAndApplyInlineVideoSettings(session, () => session.FrameRate = previous);
            }
            OnPropertyChanged(nameof(TargetFpsDisplay));
        }
    }

    public double PlaybackVolume
    {
        get => IsMediaCastSelected ? _mediaCastPlaybackVolume : _playbackVolume;
        set
        {
            if (!double.IsFinite(value)) return;
            var clamped = Math.Clamp(value, 0, 100);
            if (IsMediaCastSelected)
            {
                if (Math.Abs(_mediaCastPlaybackVolume - clamped) < 0.001) return;
                _mediaCastPlaybackVolume = clamped;
                OnPropertyChanged();
                _mediaCastAudioEnabled = _mediaCastPlayAudio && clamped > 0;
                AddDiagnosticLog(AppLog.Event("audio_volume_changed",
                    ("source", "media_cast"), ("volume_percent", clamped),
                    ("enabled", _mediaCastAudioEnabled)));
                ApplyMediaCastStatistics();
                MediaCastAudioSettingsChanged?.Invoke(
                    _mediaCastPlayAudio, clamped / 100.0);
                return;
            }
            if (Math.Abs(_playbackVolume - clamped) < 0.001) return;
            var session = CurrentDeviceSession;
            (bool Success, string Message) result;
            if (session is { IsStarting: true } or { IsStopping: true })
            {
                result = (false, LocalizationService.Get("StatusWaitingDevice"));
            }
            else if (session is { HasSession: true })
            {
                var handle = session.Handle;
                result = InvokeDeviceSetting(() => _core.SetDeviceAudioVolume(handle!,
                    clamped / 100.0));
            }
            else if (session is not null)
            {
                // Preserve settings selected before the device session starts.
                result = (true, string.Empty);
            }
            else
            {
                result = _core.SetAudioVolume(clamped / 100.0);
            }
            if (!result.Success)
            {
                SetRawSettingsStatus(result.Message);
                OnPropertyChanged();
                return;
            }
            _playbackVolume = clamped;
            if (session is not null)
            {
                session.Volume = clamped;
                RememberPreviewAudio(session);
            }
            OnPropertyChanged();
            AddDiagnosticLog(AppLog.Event("audio_volume_changed",
                ("source", AppLog.Device(SelectedDevice?.Udid)),
                ("volume_percent", clamped), ("enabled", _playAudio)));
        }
    }

    public bool PlayAudio
    {
        get => IsMediaCastSelected ? _mediaCastPlayAudio : _playAudio;
        set
        {
            if (IsMediaCastSelected)
            {
                if (_mediaCastPlayAudio == value) return;
                _mediaCastPlayAudio = value;
                OnPropertyChanged();
                _mediaCastAudioEnabled = value && _mediaCastPlaybackVolume > 0;
                AddDiagnosticLog(AppLog.Event("audio_enabled_changed",
                    ("source", "media_cast"), ("enabled", value),
                    ("volume_percent", _mediaCastPlaybackVolume)));
                ApplyMediaCastStatistics();
                MediaCastAudioSettingsChanged?.Invoke(
                    value, _mediaCastPlaybackVolume / 100.0);
                return;
            }
            if (_playAudio == value) return;
            var session = CurrentDeviceSession;
            (bool Success, string Message) result;
            if (session is { IsStarting: true } or { IsStopping: true })
            {
                result = (false, LocalizationService.Get("StatusWaitingDevice"));
            }
            else if (session is { HasSession: true })
            {
                var handle = session.Handle;
                result = InvokeDeviceSetting(() => _core.SetDeviceAudioEnabled(handle!,
                    value));
            }
            else if (session is not null)
            {
                // Preserve settings selected before the device session starts.
                result = (true, string.Empty);
            }
            else
            {
                result = _core.SetAudioEnabled(value);
            }
            if (!result.Success)
            {
                SetRawSettingsStatus(result.Message);
                OnPropertyChanged();
                return;
            }
            _playAudio = value;
            if (session is not null)
            {
                session.PlayAudio = value;
                RememberPreviewAudio(session, value);
            }
            OnPropertyChanged();
            AddDiagnosticLog(AppLog.Event("audio_enabled_changed",
                ("source", AppLog.Device(SelectedDevice?.Udid)),
                ("enabled", value), ("volume_percent", _playbackVolume)));
            SetSettingsStatus(value ? "AudioPlaybackEnabled" : "AudioPlaybackMuted");
        }
    }

    private UsbProjectionMode CurrentUsbProjectionMode =>
        CurrentDeviceSession?.UsbProjectionMode ?? UsbProjectionMode.AirPlay;

    public UsbProjectionModeOption? SelectedUsbProjectionMode
    {
        get => UsbProjectionModes.FirstOrDefault(option => option.Mode == CurrentUsbProjectionMode);
        set
        {
            if (value is null || SelectedDevice is not { } device || !CanChangeUsbProjectionMode) return;
            TrySetUsbProjectionMode(device, GetOrCreateDeviceState(device), value, reportSaveFailure: true);
        }
    }

    private bool TrySetUsbProjectionMode(DeviceViewModel device, DeviceCaptureState state,
        UsbProjectionModeOption option, bool reportSaveFailure = false)
    {
        if (_disposed || IsBusy || device.IsWireless || state.ExternalCapture is not null ||
            state.IsStarting || state.IsStopping || IsSessionLifecycleOperationInProgress(state.Udid)) return false;
        if (state.UsbProjectionMode == option.Mode) return true;

        var selected = DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid);
        var previousMode = state.UsbProjectionMode;
        state.UsbProjectionMode = option.Mode;
        if (!PersistDeviceVideoPreferences(state))
        {
            state.UsbProjectionMode = previousMode;
            if (selected) OnPropertyChanged(nameof(SelectedUsbProjectionMode));
            if (reportSaveFailure && Application.Current is { } app)
            {
                _ = app.Dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed)
                        CaptureStatusNoticeWindow.ShowError(
                            LocalizationService.Format("UsbProjectionModeSwitchFailedFormat", device.DisplayName),
                            LocalizationService.Get("SetupSaveFailed"));
                });
            }
            return false;
        }
        if (selected)
        {
            OnPropertyChanged(nameof(SelectedUsbProjectionMode));
            OnPropertyChanged(nameof(AdvancedSettingsVisibility));
            SetSettingsStatus("UsbProjectionModeSelectedFormat", option.Label);
        }
        AddUiLog(AppLog.Event("usb projection mode selected",
            ("mode", option.Mode), ("device", AppLog.Device(state.Udid))));
        AddDiagnosticLog(AppLog.Event("usb_projection_mode_selected",
            ("mode", option.Mode), ("device", AppLog.Device(state.Udid)),
            ("has_session", state.HasSession)));
        if (state.HasSession)
        {
            if (selected) SetSettingsStatus("UsbProjectionModeRestarting");
            _ = RestartUsbSessionAsync(device, state, "usb_projection");
        }
        return true;
    }

    public bool CanChangeUsbProjectionMode =>
        UsbProjectionSettingsVisibility == Visibility.Visible && !IsSettingsInteractionBlocked &&
        CurrentDeviceSession is null or { ExternalCapture: null, IsStarting: false, IsStopping: false } &&
        !IsSessionLifecycleOperationInProgress(SelectedDevice?.Udid);

    private DecoderPreference CurrentDecoderPreference =>
        CurrentDeviceSession?.DecoderPreference ?? DecoderPreference.Auto;

    public DecoderPreferenceOption? SelectedDecoderPreference
    {
        get => DecoderPreferences.FirstOrDefault(option =>
            option.Preference == CurrentDecoderPreference);
        set
        {
            var device = SelectedDevice;
            if (value is null || device is null || device.IsMediaCast ||
                IsSettingsInteractionBlocked) return;
            var state = GetOrCreateDeviceState(device);
            if (state.DecoderPreference == value.Preference) return;
            var previous = state.DecoderPreference;
            state.DecoderPreference = value.Preference;
            OnPropertyChanged();
            SaveAndApplyInlineVideoSettings(state, () => state.DecoderPreference = previous);
            AddDiagnosticLog(AppLog.Event("decoder_preference_selected",
                ("preference", value.Preference),
                ("device", AppLog.Device(state.Udid)),
                ("has_session", state.Handle is not null && !state.Handle.IsInvalid),
                ("automatic_apply", true)));
        }
    }

    private Task _automaticVideoSettingsTask = Task.CompletedTask;

    private void SaveAndApplyInlineVideoSettings(DeviceCaptureState state, Action rollback)
    {
        if (!PersistDeviceVideoPreferences(state))
        {
            rollback();
            RestoreSelectedVideoControls(state);
            OnPropertyChanged(nameof(SelectedDecoderPreference));
            return;
        }
        // Start immediately so ApplyVideoSettingsCoreAsync captures this device,
        // handle and preferences before its first asynchronous wait. Source
        // switching must never apply an earlier edit to the newly selected phone.
        _automaticVideoSettingsTask = ApplyVideoSettingsAsync();
    }

    public bool CanChangeVideoPipeline => SelectedDevice is not null &&
        !IsWirelessSelected && !IsMediaCastSelected && !IsSettingsInteractionBlocked;

    public bool CanChangeDecoderPipeline => SelectedDevice is not null &&
        !IsMediaCastSelected && !IsSettingsInteractionBlocked;

    public bool CanOpenImageSettings => SelectedDevice is not null &&
        !IsMediaCastSelected && !IsSettingsInteractionBlocked;

    private static (bool Success, string Message) InvokeDeviceSetting(Action action)
    {
        try { action(); return (true, string.Empty); }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("settings", "device_setting_failed", error);
            return (false, error.Message);
        }
    }
    public string SettingsStatus
    {
        get => LocalizationService.RefreshText(_settingsStatus);
        private set
        {
            Set(ref _settingsStatus, value);
            OnPropertyChanged(nameof(VideoSettingsDescription));
            OnPropertyChanged(nameof(VideoSettingsFeedbackVisibility));
        }
    }
    // Only passive confirmations are optional. Keep pending operations, failures and warnings visible.
    private bool IsVideoSettingsDescription => _settingsStatusKey is "StatusDefaultSettings" or "AppliedRenderFormat"
        or "VideoPipelineAppliedFormat" or "DecoderPreferenceAppliedFormat" or "ImageAdjustmentsApplied"
        or "UsbProjectionModeSelectedFormat" or "UsbProjectionModeAppliedFormat" or "AudioPlaybackEnabled" or "AudioPlaybackMuted";
    public string VideoSettingsDescription => IsVideoSettingsDescription ? SettingsStatus : string.Empty;
    public Visibility VideoSettingsFeedbackVisibility => IsVideoSettingsDescription || string.IsNullOrWhiteSpace(SettingsStatus)
        ? Visibility.Collapsed : Visibility.Visible;
    public string DecoderStatus
    {
        get => LocalizationService.RefreshText(_decoderStatus);
        private set => Set(ref _decoderStatus, value);
    }
    public string DecoderStatusTone
    {
        get => _decoderStatusTone;
        private set
        {
            if (!Set(ref _decoderStatusTone, value)) return;
            OnPropertyChanged(nameof(DecoderStatusVisibility));
        }
    }
    public Visibility DecoderStatusVisibility =>
        DecoderStatusTone == "Hidden" ? Visibility.Collapsed : Visibility.Visible;
    public string MediaOutputStatus
    {
        get => LocalizationService.RefreshText(_mediaOutputStatus);
        private set => Set(ref _mediaOutputStatus, value);
    }
    public string MediaOutputTone
    {
        get => _mediaOutputTone;
        private set
        {
            if (!Set(ref _mediaOutputTone, value)) return;
            OnPropertyChanged(nameof(MediaOutputStatusVisibility));
        }
    }
    public Visibility MediaOutputStatusVisibility =>
        MediaOutputTone == "Hidden" ? Visibility.Collapsed : Visibility.Visible;
    public string MediaOutputCapabilitiesText
    {
        get => LocalizationService.RefreshText(_mediaOutputCapabilitiesText);
        private set => Set(ref _mediaOutputCapabilitiesText, value);
    }
    public string VirtualCameraStatusText
    {
        get => LocalizationService.RefreshText(_virtualCameraStatusText);
        private set => Set(ref _virtualCameraStatusText, value);
    }
    public string VirtualCameraInstallActionText => LocalizationService.Get(
        _virtualCameraCapabilities.UpdateRequired
            ? "UpdateVirtualCamera" : "InstallVirtualCamera");
    public string VirtualCameraSourceText => _virtualCamera.IsRunning && _virtualCameraSourceName is { } name
        ? LocalizationService.Format("VirtualCameraSourceFormat", name) : string.Empty;
    public bool CanEditVirtualCameraFormat => !_virtualCamera.IsRunning && !IsMediaOutputTransitioning;
    private MediaOutputCoordinator? OutputFor(string? udid) =>
        udid is null ? null : _deviceOutputs.GetValueOrDefault(udid);

    private bool HasOutputFor(string? udid) => OutputFor(udid)?.IsRunning == true ||
        (_virtualCamera.IsRunning && DeviceViewModel.UdidEquals(_virtualCameraUdid, udid));

    private bool AnyMediaOutputRunning => _virtualCamera.IsRunning || _deviceOutputs.Values.Any(output => output.IsRunning);
    public bool IsMediaOutputRunning => HasOutputFor(SelectedDevice?.Udid);
    private bool _mediaCastAudioStarting;
    internal bool NeedsMediaCastAudioDecode => _mediaCastAudioStarting || OutputFor(DeviceViewModel.MediaCastUdid)?.IsRunning == true;
    public bool IsMediaOutputTransitioning => _isMediaOutputTransitioning;
    public bool IsRecordingMediaOutput => OutputFor(SelectedDevice?.Udid)?.IsRecording == true;
    public bool IsStreamingMediaOutput => OutputFor(SelectedDevice?.Udid)?.IsStreaming == true;
    internal ActiveStreamingMode? CurrentStreamingMode => OutputFor(SelectedDevice?.Udid)?.StreamingMode;

    // Window drafts belong to the selected source, not to the active encoder.
    // Session drafts take precedence over the saved recording offset.
    private readonly Dictionary<string, (string Recording, string Streaming)> _audioOffsetDrafts =
        new(StringComparer.OrdinalIgnoreCase);
    internal (string Recording, string Streaming) ReadAudioOffsets(string? source)
    {
        var draft = source is not null && _audioOffsetDrafts.TryGetValue(source, out var value)
            ? value : (Recording: (SavedRecordingFor(source)?.AudioOffsetMs ?? 0).ToString(), Streaming: "0");
        var output = OutputFor(source);
        return (output?.IsRecording == true ? output.RecordingAudioOffsetMs.ToString() : draft.Recording,
            output?.IsStreaming == true ? output.StreamingAudioOffsetMs.ToString() : draft.Streaming);
    }

    internal void StoreAudioOffsets(string source, string recording, string streaming) =>
        _audioOffsetDrafts[source] = (recording, streaming);

    private readonly Dictionary<string, (string FrameRate, bool Interpolate)> _streamRateDrafts =
        new(StringComparer.OrdinalIgnoreCase);

    internal (string FrameRate, bool Interpolate) ReadStreamRateDraft(string? source) =>
        source is not null && _streamRateDrafts.TryGetValue(source, out var draft) ? draft : ("30", false);

    internal void StoreStreamRateDraft(string source, string frameRate, bool interpolate) =>
        _streamRateDrafts[source] = (frameRate, interpolate);

    internal string? RecordingMicrophone => OutputFor(SelectedDevice?.Udid)?.RecordingMicrophone;
    internal string? StreamingMicrophone => OutputFor(SelectedDevice?.Udid)?.StreamingMicrophone;
    public bool IsVirtualCameraOutputRunning => _virtualCamera.IsRunning;
    public bool CanStopVirtualCamera => IsVirtualCameraOutputRunning && !IsMediaOutputTransitioning;
    public bool CanStopRecording => IsRecordingMediaOutput && !IsMediaOutputTransitioning;
    public bool CanStopStreaming => IsStreamingMediaOutput && !IsMediaOutputTransitioning;
    public bool CanStartRecording => CanStartMediaOutput && !IsRecordingMediaOutput && PendingRecordingPath is null;
    public bool CanStartStreaming => CanStartMediaOutput && !IsStreamingMediaOutput;
    public bool CanStopMediaOutput => IsMediaOutputRunning && !IsMediaOutputTransitioning;
    public bool CanDiscardRecording => !IsRecordingMediaOutput && PendingRecordingPath is not null && !IsMediaOutputTransitioning;
    public bool CanStartMediaOutput => !IsAudioOnlyAirPlay && (CurrentSessionHandle != 0 ||
        (IsMediaCasting && IsMediaCastSelected && _mediaCastNv12FrameProvider is not null)) &&
        !IsBusy && !_virtualCamera.IsRunning && !(IsRecordingMediaOutput && IsStreamingMediaOutput) &&
        !IsMediaOutputTransitioning;
    internal string? PendingRecordingFor(string? source) => source is null ? null :
        PendingRecordingStore.ResolvePath(_pendingRecordings.GetValueOrDefault(source));
    internal string? PendingRecordingPath => PendingRecordingFor(SelectedDevice?.Udid);
    internal string? RecoveredRecordingPath => _recoveredRecordings.FirstOrDefault(File.Exists) ??
        _pendingRecordings.Where(pair => !Devices.Any(d => DeviceViewModel.UdidEquals(d.Udid, pair.Key))
            && !IsRecordingSource(pair.Key)).Select(pair => PendingRecordingStore.ResolvePath(pair.Value)).FirstOrDefault(path => path is not null);
    public string ActiveOutputsText => string.Join(" · ", Devices.Where(d => OutputFor(d.Udid)?.IsRunning == true)
        .Select(d => $"{d.DisplayName} ({OutputStateText(OutputFor(d.Udid))})"));
    public bool CanRecordMediaOutput =>
        _mediaOutputCapabilities.Supports(MediaOutputKind.Recording);
    public bool CanStreamRtmp =>
        _mediaOutputCapabilities.Supports(MediaOutputKind.Rtmp);
    public bool CanStreamSrt =>
        _mediaOutputCapabilities.Supports(MediaOutputKind.Srt);
    public bool CanStreamWhip =>
        _mediaOutputCapabilities.Supports(MediaOutputKind.Whip);
    public bool CanUseVirtualCamera => CanStartMediaOutput && !AnyMediaOutputRunning &&
        (!IsMediaCastSelected || _mediaCastVideoFrameProvider is not null) &&
        _virtualCameraCapabilities.BackendAvailable &&
        _virtualCameraCapabilities.Supported &&
        _virtualCameraCapabilities.Registered &&
        !_virtualCameraCapabilities.UpdateRequired;
    public bool CanInstallVirtualCamera => !AnyMediaOutputRunning &&
        !IsMediaOutputTransitioning &&
        _virtualCameraCapabilities.BackendAvailable &&
        _virtualCameraCapabilities.Supported &&
        (!_virtualCameraCapabilities.Registered ||
         _virtualCameraCapabilities.UpdateRequired);
    public bool CanUninstallVirtualCamera => !AnyMediaOutputRunning &&
        !IsMediaOutputTransitioning &&
        _virtualCameraCapabilities.BackendAvailable &&
        _virtualCameraCapabilities.Registered;
    public Visibility VirtualCameraInstallVisibility =>
        _virtualCameraCapabilities.BackendAvailable &&
        _virtualCameraCapabilities.Supported &&
        (!_virtualCameraCapabilities.Registered ||
         _virtualCameraCapabilities.UpdateRequired)
            ? Visibility.Visible : Visibility.Collapsed;
    public Visibility VirtualCameraStartVisibility =>
        IsVirtualCameraOutputRunning || _virtualCameraCapabilities.Registered &&
        !_virtualCameraCapabilities.UpdateRequired
            ? Visibility.Visible : Visibility.Collapsed;
    public Visibility VirtualCameraUninstallVisibility =>
        _virtualCameraCapabilities.Registered
            ? Visibility.Visible : Visibility.Collapsed;
    public string TargetResolutionDisplay => IsAudioOnlyAirPlay
        ? LocalizationService.Get("WirelessMusicNoVideo")
        : IsMediaCastSelected
        ? LocalizationService.Get("MediaCastOriginalResolution")
        : LocalizationService.Format("RenderLimitFormat", SelectedResolutionPreset is { Width: 0, Height: 0 }
            ? LocalizationService.Get("ResolutionNativeShort") : SelectedResolutionPreset.Label);
    private int EffectivePreviewRate => CurrentDeviceSession is { InterpolationEnabled: true } state
        && _framesReady && !InterpolationFailed
        ? InterpolationRateLocked ? _liveInterpolationTarget : state.InterpolationFps
        : SelectedFrameRate;
    public string TargetFpsDisplay => IsAudioOnlyAirPlay
        ? LocalizationService.Get("WirelessMusicNoVideo")
        : IsMediaCastSelected
        ? LocalizationService.Format("MediaCastFpsCapabilityFormat",
            MediaCastReceiverController.AdvertisedFrameRate)
        : _framesReady && InterpolationEnabled && !InterpolationFailed
            ? LocalizationService.Format("PreviewTargetFormat", EffectivePreviewRate > 0
                ? EffectivePreviewRate.ToString(CultureInfo.InvariantCulture)
                : InterpolationMode != 3 ? $"{InterpolationRateIndex + 1}×"
                : DlssRateIndex == 0 ? LocalizationService.Get("DlssDisplayMatch") : $"{DlssRateIndex + 1}×")
            : LocalizationService.Format("TargetFpsFormat", SelectedFrameRate);
    public string LogText { get => _logText; private set => Set(ref _logText, value); }
    public string LogPathDisplay => _logReader.Path;

    public MainViewModel() : this(DeviceBindingManager.Shared) { }

    internal MainViewModel(DeviceBindingManager deviceBindings)
    {
        _reverseBindings = deviceBindings;
        var controlSettings = (Application.Current as App)?.UpdateSettings ?? new UpdateSettings();
        _defaultControlPreferences = DeviceControlPreferences.FromLegacy(controlSettings).Normalize();
        foreach (var (udid, preferences) in controlSettings.DeviceControlPreferences)
            if (preferences is not null)
                _appliedDeviceControlPreferences[udid] = preferences.Normalize();
        ControlStatus.StatusChanged += (_, snapshot) =>
        {
            // Automatic wired recovery must not activate a Cancel dialog over
            // an ongoing input gesture. Bound status still shows Recovering;
            // failures and prompts continue to open the existing status UI.
            if (snapshot.Mode == ControlStatusMode.Usb &&
                snapshot.Stage == ControlStage.Recovering && snapshot.Prompt is null)
                return;
            if (snapshot.Prompt is null && snapshot.Stage is not (ControlStage.Recovering or ControlStage.Failed))
                return;
            void ShowStatus()
            {
                if (_bluetoothConfigurationOwner is { } configurationOwner)
                {
                    if (configurationOwner.IsVisible && ControlStatus.Current is
                        { Prompt: { IsBlocking: true } } or { Stage: ControlStage.Failed })
                        ReverseControlStatusWindow.Show(configurationOwner, ControlStatus,
                            () => _bluetoothConfigurationCancellation?.Cancel());
                    return;
                }
                if (SetupActive || !ReferenceEquals(ControlStatus.Current, snapshot)) return;
                if (Application.Current?.MainWindow is { } owner)
                {
                    var btTarget = _connectingBluetoothDevice ?? _bluetoothControlDeviceUdid;
                    ReverseControlStatusWindow.Show(owner, ControlStatus,
                        () => _ = CancelReverseControlAsync(snapshot.Mode, btTarget));
                }
            }
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            if (dispatcher.CheckAccess()) ShowStatus(); else dispatcher.BeginInvoke(ShowStatus);
        };
        _identityResolver = new DeviceIdentityResolver(_reverseBindings);
        _environmentStatus = LocalizationService.Get("StatusCheckingEnvironment");
        _captureStatus = LocalizationService.Get("StatusWaitingDevice");
        _driverState = LocalizationService.Get("StatusDetecting");
        _protectedAudioDisplay = LocalizationService.Get("StatusWaiting");
        _settingsStatus = LocalizationService.Get("StatusDefaultSettings");
        _mediaOutputStatus = LocalizationService.Get("MediaOutputIdle");
        _mediaOutputCapabilitiesText = LocalizationService.Get("MediaOutputCapabilitiesUnknown");
        _virtualCameraStatusText = LocalizationService.Get("VirtualCameraChecking");
        _bluetoothControlStatus = LocalizationService.Get("BluetoothControlOff");
        _logText = LocalizationService.Get("StatusWaitingLog");
        _selectedLanguage = LocalizationService.SelectedLanguage;
        if (Application.Current is App currentApp)
        {
            _selectedWirelessReceiverBackend =
                WirelessReceiverConfiguration.NormalizeBackend(
                    currentApp.UpdateSettings.WirelessReceiverBackend);
            _bluetoothMouseSensitivity = Math.Clamp(
                currentApp.UpdateSettings.BluetoothMouseSensitivity, 10, 1000);
            _bluetoothWheelSensitivity = Math.Clamp(
                currentApp.UpdateSettings.BluetoothWheelSensitivity, 10, 1000);
            _bluetoothPortraitMouseDirection = (BluetoothMouseDirection)Math.Clamp(
                currentApp.UpdateSettings.BluetoothPortraitMouseDirection, 0, 3);
            _bluetoothLandscapeMouseDirection = (BluetoothMouseDirection)Math.Clamp(
                currentApp.UpdateSettings.BluetoothLandscapeMouseDirection, 0, 3);
            _bluetoothMouseReverseHorizontal = currentApp.UpdateSettings.BluetoothMouseReverseHorizontal;
            _bluetoothMouseReverseVertical = currentApp.UpdateSettings.BluetoothMouseReverseVertical;
            _appliedBluetoothMouseSensitivity = _bluetoothMouseSensitivity;
            _appliedBluetoothWheelSensitivity = _bluetoothWheelSensitivity;
            _appliedBluetoothPortraitMouseDirection = _bluetoothPortraitMouseDirection;
            _appliedBluetoothLandscapeMouseDirection = _bluetoothLandscapeMouseDirection;
            _appliedBluetoothMouseReverseHorizontal = _bluetoothMouseReverseHorizontal;
            _appliedBluetoothMouseReverseVertical = _bluetoothMouseReverseVertical;
        }
        _core = new NativeCore();
        _captureStatusReader = _core.GetDeviceSessionStatus;
        var wirelessReceiver = new WirelessReceiverService();
        _wireless = new WirelessReceiverController(_core, wirelessReceiver);
        AirPlayMusic = new(_core.GetAirPlayMusic, (device, generation, command) =>
            !_disposed && IsAudioOnlyAirPlay && CurrentSessionHandle != 0 &&
            DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device) &&
            _core.SendAirPlayMusicCommand(device, generation, command));
        _wireless.Backend = _selectedWirelessReceiverBackend;
        if (_wireless.Backend == WirelessReceiverBackend.UxPlay &&
            !_wireless.IsBackendAvailable(WirelessReceiverBackend.UxPlay))
            _wireless.Backend = WirelessReceiverBackend.Original;
        if (Application.Current is App restoredApp)
        {
            _wireless.ReceiverName = _wirelessReceiverName = WirelessReceiverConfiguration.SanitizeReceiverName(
                restoredApp.UpdateSettings.WirelessReceiverName);
            _wireless.ConfiguredProfile = WirelessProfileDraft = WirelessReceiverConfiguration.ProfileForSavedId(
                restoredApp.UpdateSettings.WirelessDisplayProfileId).WithFrameRate(restoredApp.UpdateSettings.WirelessFrameRate);
            _wireless.RaopPort = WirelessReceiverConfiguration.NormalizeRaopPort(restoredApp.UpdateSettings.WirelessRaopPort);
            _wirelessRaopPortText = _wireless.RaopPort.ToString(CultureInfo.InvariantCulture);
        }
        _mediaCast = new MediaCastReceiverController(_core, wirelessReceiver,
            () => _wireless.Backend);
        _sessions = new DeviceSessionManager(_core);
        _virtualCamera = new VirtualCameraService(GetVirtualCameraFrame, GetVirtualCameraTimestamp);
        _virtualCamera.StatusChanged += OnMediaOutputStatusChanged;
        _sessions.SessionHandleChanged += (udid, handle) =>
        {
            StopUsbVolumeMonitor(udid);
            CaptureEvents.SetStreaming(udid, false);
            ClearUsbOrientationNotice(udid);
            if (!_disposed) RefreshSourceCardMirroring(udid);
            // Receiver restarts retain the selected device card. Its setter
            // intentionally ignores the same object, so handle replacement
            // must select the current session before publishing UI changes.
            // Resolve from the manager rather than trusting a delayed event's
            // handle; an unselected device must never take over the preview.
            if (!_disposed && DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
            {
                var currentSession = CurrentDeviceSession;
                NativeCore.SelectPreviewSession(IsSessionPresentable(currentSession)
                    ? currentSession!.Handle : null);
                Set(ref _usbOrientationWarning, false, nameof(UsbOrientationWarningVisibility));
                NotifyCaptureSessionChanged();
            }
            // A new USB capture configuration cannot inherit mux sequence
            // numbers from an earlier native session, even for the same phone.
            if (FindControl(udid) is { } control) control.WiredMuxResume = new();
            // Settings windows are bound to the native session that existed
            // when they opened. Never let one follow a replacement handle.
            InvalidateImageSettingsWindow(udid);
            if (_virtualCamera.IsRunning && DeviceViewModel.UdidEquals(_virtualCameraUdid, udid))
                _virtualCamera.SetSessionHandle(handle);
            if (OutputFor(udid) is not null)
                _ = StopMediaOutputForSessionAsync(udid, handle, preserveVirtualCamera: true);
            PublishDeviceProtectionStateChanged(udid, default);
            DeviceSessionHandleChanged?.Invoke(udid, handle);
        };
        AddDiagnosticLog(AppLog.Event("app_start",
            ("pid", Environment.ProcessId),
            ("runtime", Environment.Version),
            ("os", Environment.OSVersion.Version),
            ("arch", RuntimeInformation.ProcessArchitecture),
            ("log_override", !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("IPHONE_MIRROR_LOG_FILE")))));
        _selectedResolutionPreset = ResolutionPresets[0];
        StartCommand = new RelayCommand(() => _ = StartAsync(),
            () => SelectedDevice is not null && !HasCaptureSession &&
                !IsCapturing && !IsMediaCasting &&
                CanQueueSessionLifecycleOperation(SelectedDevice));
        StopCommand = new RelayCommand(() => _ = StopAsync(),
            CanStopCurrentCapture);
        MediaCastStopCommand = new RelayCommand(() => RequestMediaCastStop(),
            () => IsMediaCasting);
        // A manual refresh is guaranteed to run after a short in-flight poll;
        // timer refreshes remain best-effort and never build up a queue.
        RefreshUsbHealthCommand = new RelayCommand(() => RefreshUsbHealth(force: true), () => CanRefreshUsbHealth);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(forceDeviceEnumeration: true));
        ApplyVideoSettingsCommand = new RelayCommand(() => _ = ApplyVideoSettingsAsync(),
            () => !IsSettingsInteractionBlocked);
        MoreImageSettingsCommand = new RelayCommand(ShowImageSettings,
            () => CanOpenImageSettings);
        MediaOutputSettingsCommand = new RelayCommand(
            () => MediaOutputSettingsRequested?.Invoke(),
            () => SelectedDevice is not null || RecoveredRecordingPath is not null || IsVirtualCameraOutputRunning);
        ClearLogCommand = new RelayCommand(ClearVisibleLog);
        AdvancedSettingsCommand = new RelayCommand(ShowAdvancedSettings, () => IsAdvancedMode);
        OpenDriverManagerCommand = new RelayCommand(() => OpenDriverManager());
        StartBluetoothControlCommand = new RelayCommand(() => _ = EnableBluetoothControlAsync(),
            () => CanStartBluetoothControl);
        StopBluetoothControlCommand = new RelayCommand(() => _ = CancelReverseControlAsync(ControlStatusMode.Bluetooth),
            () => CanStopBluetoothControl);
        ToggleBluetoothControlCommand = new RelayCommand(
            () => _ = ToggleBluetoothControlAsync(), () => CanToggleBluetoothControl);
        ToggleUsbControlCommand = new RelayCommand(
            () => _ = ToggleUsbControlAsync(), () => CanToggleUsbControl);
        _bluetoothControl.StatusChanged += (_, _) =>
        {
            void Update()
            {
                if (_duoShortcutsOwner is not null) return;
                var connected = _bluetoothControl.IsConnected;
                var connectionChanged = connected != _bluetoothControlConnected;
                _bluetoothControlConnected = connected;
                if (!connected) _bluetoothControlCalibrated = false;
                _bluetoothControlStatus = _bluetoothControl.Error is null
                    ? _bluetoothControl.Status
                    : LocalizationService.Join(" ", [_bluetoothControl.Status, _bluetoothControl.Error]);
                AddDiagnosticLog(AppLog.Event("bluetooth_control_state",
                    ("advertising", _bluetoothControl.IsAdvertising),
                    ("connected", connected),
                    ("enabled", _bluetoothControlEnabled),
                    ("status", _bluetoothControl.Status),
                    ("error", _bluetoothControl.Error)));
                OnPropertyChanged(nameof(BluetoothControlStatus));
                OnPropertyChanged(nameof(SelectedControlCapabilities));
                if (connectionChanged)
                {
                    OnPropertyChanged(nameof(BluetoothControlIsConnected));
                    OnPropertyChanged(nameof(BluetoothControlIsInputEnabled));
                }
                OnPropertyChanged(nameof(CanStartBluetoothControl));
                OnPropertyChanged(nameof(CanStopBluetoothControl));
                OnPropertyChanged(nameof(CanToggleBluetoothControl));
                StartBluetoothControlCommand.NotifyCanExecuteChanged();
                StopBluetoothControlCommand.NotifyCanExecuteChanged();
                ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
                if (_bluetoothControlEnabled && !_bluetoothControlStarting &&
                    !_bluetoothControlStopping && _bluetoothControl.Error is not null &&
                    (!_bluetoothControl.IsAdvertising ||
                     _bluetoothControl.HasTransportFailure))
                {
                    _ = HandleBluetoothFailureAsync(_bluetoothControl.Error);
                }
                else if (connectionChanged && !connected && _bluetoothControlEnabled &&
                    _bluetoothControlDeviceUdid is { } lostTarget &&
                    _sessions.Get(lostTarget)?.ControlRecovery?.Active == ReverseControlMode.Bluetooth)
                {
                    _ = WaitForBluetoothReconnectAsync(lostTarget, ++_bluetoothDisconnectVersion);
                }
                if (_bluetoothControlEnabled)
                {
                    _ = EnsureBluetoothControlBindingAsync();
                    // A pending client enumeration can overlap the final HID
                    // subscription event. Complete an already-bound route
                    // directly so that event cannot be lost behind its guard.
                    var bound = _bluetoothControlDeviceUdid is { } target
                        ? GetBluetoothControlBinding(target) : null;
                    if (connected && bound is not null && string.Equals(bound,
                            _bluetoothControl.TargetClientId, StringComparison.OrdinalIgnoreCase))
                        _ = CompleteBluetoothConnectionAsync();
                }
            }
            if (Application.Current?.Dispatcher.CheckAccess() == true) Update();
            else Application.Current?.Dispatcher.BeginInvoke(Update);
        };
        ApplyWirelessSettingsCommand = new RelayCommand(() => _ = RestartWirelessReceiverAsync(),
            // Keep Apply clickable even when an optional backend is missing.
            // The operation can then show the concrete runtime/package error;
            // disabling the only action leaves users stuck on a grey button.
            () => !IsBusy);
        ApplyBluetoothMouseSettingsCommand = new RelayCommand(ApplyBluetoothMouseSettings,
            () => HasPendingBluetoothMouseSettings);
        ApplyMouseDirectionSettingsCommand = new RelayCommand(
            () => ApplyMouseSettings(direction: true, sensitivity: false), () => HasPendingMouseDirectionSettings);
        ApplyBluetoothSensitivitySettingsCommand = new RelayCommand(
            () => ApplyMouseSettings(direction: false, sensitivity: true), () => HasPendingBluetoothSensitivitySettings);
        RefreshWirelessStatus();
        RefreshMediaCastStatus();
        LocalizationService.LanguageChanged += OnLanguageChanged;
        Devices.CollectionChanged += (_, _) =>
        {
            if (!_disposed && !_deferDeviceCardRefresh) RefreshDeviceCards();
        };
        _reverseBindings.ProfilesChanged += QueueDeviceCardRefresh;
        if (Directory.Exists(_frameCacheRoot) && Application.Current is { } application)
            _ = application.Dispatcher.InvokeAsync(() => LoadFrameComponentsAsync(download: false));
    }

    internal bool BluetoothControlIsConnected => _bluetoothControlConnected;
    internal bool BluetoothControlIsInputPaused => _bluetoothControlInputPaused;
    internal bool IsBluetoothControlTarget(string? udid) =>
        _bluetoothControlEnabled && DeviceViewModel.UdidEquals(
            _bluetoothControlDeviceUdid, udid);
    internal int BluetoothWheelResolutionMultiplier =>
        _bluetoothControl.WheelResolutionMultiplier;

    internal Func<bool> CaptureBluetoothInputSendGuard()
    {
        var generation = Volatile.Read(ref _bluetoothControlInputGeneration);
        return () => generation == Volatile.Read(ref _bluetoothControlInputGeneration) &&
            !Volatile.Read(ref _disposed);
    }

    internal Task SendBluetoothMouseAsync(int dx, int dy, byte buttons = 0, int wheel = 0,
        string? expectedTargetDeviceUdid = null, Func<bool>? canSend = null,
        bool preserveButtonTransitions = false)
    {
        var target = expectedTargetDeviceUdid ?? _bluetoothControlDeviceUdid;
        var sessionCurrent = CaptureBluetoothInputSendGuard();
        var humanGuard = target is null ? (Func<bool>)(() => false) : AutomationHumanGuard(target);
        var release = dx == 0 && dy == 0 && buttons == 0 && wheel == 0;
        bool Current() => sessionCurrent() && humanGuard() && canSend?.Invoke() != false &&
            (release || (Volatile.Read(ref _bluetoothControlInputEnabled) &&
                !Volatile.Read(ref _bluetoothControlInputPaused)));
        if (!Current()) return Task.CompletedTask;
        if (BluetoothUsesAbsoluteMouse)
            return release ? _bluetoothControl.ReleaseAbsoluteMouseAsync(target, Current) : Task.CompletedTask;
        return _bluetoothControl.SendMouseAsync(dx, dy, buttons, wheel, target, Current,
            preserveButtonTransitions);
    }

    internal Task SendBluetoothAbsoluteMouseAsync(double x, double y, byte buttons, int wheel,
        string udid, Func<bool> canSend, bool reset)
    {
        var sessionCurrent = CaptureBluetoothInputSendGuard();
        var humanGuard = AutomationHumanGuard(udid);
        bool Current() => sessionCurrent() && humanGuard() && canSend() &&
            (reset || (Volatile.Read(ref _bluetoothControlInputEnabled) &&
                !Volatile.Read(ref _bluetoothControlInputPaused)));
        return _bluetoothControl.SendAbsoluteMouseAsync(x, y, buttons, wheel, udid, Current, reset);
    }
    internal Task SendBluetoothKeyboardAsync(byte modifiers, IReadOnlyCollection<byte> usages,
        string? expectedTargetDeviceUdid = null, Func<bool>? canSend = null) =>
        !AutomationHumanAllowed(expectedTargetDeviceUdid ?? _bluetoothControlDeviceUdid) ? Task.CompletedTask :
        _bluetoothControl.SendKeyboardAsync(modifiers, usages,
            expectedTargetDeviceUdid, canSend);

    internal async Task SendUsbKeyboardAsync(IReadOnlyCollection<byte> usages,
        string? targetUdid, Func<bool>? canSend = null)
    {
        if (targetUdid is null || !AutomationHumanAllowed(targetUdid)) return;
        var humanGuard = AutomationHumanGuard(targetUdid);
        var previousGuard = canSend;
        canSend = () => humanGuard() && previousGuard?.Invoke() != false;
        var bridge = GetReadyUsbControlBridge(targetUdid);
        AddDiagnosticLog(AppLog.Event("usb_keyboard_send_begin",
            ("usages", string.Join(',', usages)),
            ("device", AppLog.Device(targetUdid)),
            ("usb_bridge_ready", _usbTouchBridge?.IsReady ?? false),
            ("wireless_bridge_ready", _wirelessTouchBridge?.IsReady ?? false),
            ("usb_target", AppLog.Device(_usbControlDeviceUdid)),
            ("wireless_target", AppLog.Device(_wirelessControlDeviceUdid))));
        if (bridge is null)
        {
            AddDiagnosticLog(AppLog.Event("usb_keyboard_send_skipped",
                ("reason", "target_bridge_not_ready"),
                ("device", AppLog.Device(targetUdid))));
            return;
        }
        try
        {
            await bridge.SendKeyboardAsync(usages, canSend: canSend);
            AddDiagnosticLog(AppLog.Event("usb_keyboard_send_complete",
                ("usages", string.Join(',', usages)),
                ("bridge_udid", AppLog.Device(bridge.Udid))));
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("usb_keyboard_send_failed",
                ("usages", string.Join(',', usages)),
                ("error", AppLog.Error(error))));
            throw;
        }
    }

    internal async Task SendUsbButtonAsync(ushort usagePage, ushort usageCode,
        string state, string? targetUdid, Func<bool>? canSend = null)
    {
        // Both transports can overlap briefly while the user switches modes.
        // Hardware buttons must follow the same target selection as pointer
        // input instead of being delivered to the first bridge that happens
        // to remain ready.
        if (targetUdid is null || !AutomationHumanAllowed(targetUdid)) return;
        var humanGuard = AutomationHumanGuard(targetUdid);
        var previousGuard = canSend;
        canSend = () => humanGuard() && previousGuard?.Invoke() != false;
        var bridge = GetReadyUsbControlBridge(targetUdid);
        AddDiagnosticLog(AppLog.Event("usb_button_send_begin",
            ("usage_page", usagePage), ("usage_code", usageCode),
            ("state", state), ("device", AppLog.Device(targetUdid)),
            ("usb_bridge_ready", _usbTouchBridge?.IsReady ?? false),
            ("wireless_bridge_ready", _wirelessTouchBridge?.IsReady ?? false)));
        if (bridge is null)
        {
            AddDiagnosticLog(AppLog.Event("usb_button_send_skipped",
                ("reason", "target_bridge_not_ready"),
                ("device", AppLog.Device(targetUdid))));
            throw new InvalidOperationException(LocalizationService.Get("ReverseControlBridgeNotReady"));
        }
        await bridge.SendButtonAsync(usagePage, usageCode, state, canSend: canSend);
        AddDiagnosticLog(AppLog.Event("usb_button_send_complete",
            ("usage_page", usagePage), ("usage_code", usageCode),
            ("state", state), ("device", AppLog.Device(targetUdid))));
    }

    internal async Task SendUsbPasteTextAsync(string text, string? targetUdid,
        Func<bool>? canSend = null)
    {
        if (targetUdid is null || !AutomationHumanAllowed(targetUdid)) return;
        var humanGuard = AutomationHumanGuard(targetUdid);
        var previousGuard = canSend;
        canSend = () => humanGuard() && previousGuard?.Invoke() != false;
        var bridge = GetReadyUsbControlBridge(targetUdid);
        if (bridge is null) return;
        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await bridge.SendPasteTextAsync(text, canSend: canSend);
                AddDiagnosticLog(AppLog.Event("usb_paste_text_queued",
                    ("device", AppLog.Device(targetUdid)),
                    ("length", text.Length), ("attempt", attempt + 1)));
                return;
            }
            catch (Exception error) when (attempt == 0 &&
                error is TimeoutException or IOException)
            {
                lastError = error;
                await Task.Delay(150).ConfigureAwait(true);
            }
            catch (Exception error)
            {
                lastError = error;
                break;
            }
        }
        if (lastError is null) return;
        AddDiagnosticLog(AppLog.Event("usb_paste_text_failed",
            ("device", AppLog.Device(targetUdid)),
            ("error", AppLog.Error(lastError))));
        if (FindControl(targetUdid) is { } control)
        {
            control.Status = LocalizationService.Get(lastError is ArgumentException { ParamName: "text" }
                ? "ClipboardTextTooLarge" : "ClipboardPasteFailed");
            AddUiLog(control.Status);
            NotifyUsbControlStateChanged();
        }
    }

    private ClipboardSyncState ClipboardSync => _clipboardSyncState ??= new(
        text => System.Windows.Clipboard.SetDataObject(text, copy: true),
        GetClipboardSequenceNumber,
        (device, source) => !_disposed && FindControl(device) is { } control &&
            (ReferenceEquals(control.WiredBridge, source) ||
             ReferenceEquals(control.WirelessBridge, source)),
        (device, text, error) =>
        {
            if (error is null) AddToClipboardHistory(text);
            AddDiagnosticLog(AppLog.Event(error is null
                    ? "clipboard_synced_to_win" : "clipboard_sync_to_win_failed",
                ("device", AppLog.Device(device)), ("length", text.Length),
                ("error", error is null ? null : AppLog.Error(error))));
        }, automaticSyncEnabled: AutoSyncDeviceClipboard);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    // Called by the bridge event handlers after dispatching to the UI thread.
    internal void HandleClipboardTextFromDevice(string device, UsbTouchBridgeHost bridge, string? text,
        ClipboardSyncState.SequenceSnapshot snapshot, bool selectedOnly = false)
    {
        if (_disposed) return;
        ClipboardSync.Observe(device, bridge, text, snapshot, selectedOnly);
        _ = FlushDeviceClipboardAsync();
    }

    private async Task FlushDeviceClipboardAsync()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (_disposed || dispatcher is null || dispatcher.HasShutdownStarted) return;
        // Enter through the dispatcher even when a selection callback arrived
        // on its thread without a DispatcherSynchronizationContext. Otherwise
        // Task.Yield/Delay could resume clipboard writes on a worker thread.
        try { await dispatcher.InvokeAsync(() => ClipboardSync.FlushAsync()).Task.Unwrap(); }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("clipboard_sync_to_win_failed",
                ("error", AppLog.Error(error))));
        }
    }

    private void AddToClipboardHistory(string text)
    {
        lock (_clipboardHistory)
        {
            if (_clipboardHistory.Count > 0 &&
                _clipboardHistory[0].Text == text) return;
            _clipboardHistory.Insert(0, new ClipboardHistoryEntry(
                text, DateTime.UtcNow));
            if (_clipboardHistory.Count > MaxClipboardHistory)
                _clipboardHistory.RemoveAt(_clipboardHistory.Count - 1);
        }
    }

    internal IReadOnlyList<ClipboardHistoryEntry> GetClipboardHistory()
    {
        lock (_clipboardHistory)
            return _clipboardHistory.ToList();
    }

    internal Task SendBluetoothSystemShortcutAsync(byte keyboardUsage,
        string? expectedTargetDeviceUdid = null, Func<bool>? canSend = null) =>
        !AutomationHumanAllowed(expectedTargetDeviceUdid ?? _bluetoothControlDeviceUdid) ? Task.CompletedTask :
        _bluetoothControl.SendIphoneSystemShortcutAsync(keyboardUsage,
            expectedTargetDeviceUdid, canSend);

    internal Task SendBluetoothAppSwitcherAsync(
        string? expectedTargetDeviceUdid = null, Func<bool>? canSend = null) =>
        !AutomationHumanAllowed(expectedTargetDeviceUdid ?? _bluetoothControlDeviceUdid) ? Task.CompletedTask :
        _bluetoothControl.SendIphoneAppSwitcherAsync(expectedTargetDeviceUdid, canSend);

    internal Task SendBluetoothConsumerShortcutAsync(ushort usage, int holdMs,
        string? expectedTargetDeviceUdid = null, Func<bool>? canSend = null) =>
        !AutomationHumanAllowed(expectedTargetDeviceUdid ?? _bluetoothControlDeviceUdid) ? Task.CompletedTask :
        _bluetoothControl.SendIphoneConsumerShortcutAsync(usage, holdMs,
            expectedTargetDeviceUdid, canSend);

    internal Task ReleaseBluetoothControlInputAsync() =>
        !AutomationHumanAllowed(_bluetoothControlDeviceUdid) ? Task.CompletedTask : _bluetoothControl.ReleaseAllAsync();

    internal async Task<bool> CalibrateBluetoothControlAsync()
    {
        var target = _bluetoothControlDeviceUdid;
        if (string.IsNullOrWhiteSpace(target)) return false;
        // Relative HID reports have no absolute position. Keep calibration in
        // the HID service so it shares the target route and generation checks.
        return await _bluetoothControl.CalibrateAsync(target,
            _shutdownCancellation.Token);
    }

    internal async Task EnableBluetoothControlAsync(string? targetDeviceUdid = null,
        bool preserveExistingBinding = false, bool fromReverseControl = false,
        bool configurationOnly = false, CancellationToken cancellationToken = default)
    {
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _shutdownCancellation.Token);
        var startupToken = startupCancellation.Token;
        startupToken.ThrowIfCancellationRequested();
        var controlDeviceUdid = targetDeviceUdid ?? SelectedDevice?.Udid;
        if (_connectingBluetoothDevice != null && !DeviceViewModel.UdidEquals(_connectingBluetoothDevice, controlDeviceUdid))
            return;
        ControlStatus.QuietConnection = QuietControlConnection && !fromReverseControl;
        ControlStatus.QuietAutomaticStartup = controlDeviceUdid is not null &&
            _mirroringControlStartup.Contains(controlDeviceUdid);
        var statusDeviceName = Devices.FirstOrDefault(device =>
            DeviceViewModel.UdidEquals(device.Udid, controlDeviceUdid))?.Name ?? "iPhone";
        _bluetoothControlStartSucceeded = false;
        // Each start is a new attempt, including starts after configuration.
        // Reusing a waiting snapshot would mark its unfinished connection step
        // completed when this attempt returns to the binding check.
        ControlStatus.Begin(ControlStatusMode.Bluetooth, statusDeviceName);
        if (string.IsNullOrWhiteSpace(controlDeviceUdid) ||
            (!CanEnableBluetoothControlFor(controlDeviceUdid) &&
             !(fromReverseControl && CanStartReverseBluetoothPeripheral)))
        {
            ControlStatus.Failed(ControlStatusMode.Bluetooth, statusDeviceName,
                LocalizationService.Get("ControlBluetoothStartFailed"), LocalizationService.Get("ControlDeviceNotReady"));
            return;
        }
        var savedBinding = GetBluetoothControlBinding(controlDeviceUdid);
        if (!configurationOnly && string.IsNullOrWhiteSpace(savedBinding))
        {
            var bindingAdvice = LocalizationService.Get("ControlBluetoothBindingAdvice");
            ControlStatus.Failed(ControlStatusMode.Bluetooth, statusDeviceName,
                LocalizationService.Get("ControlBluetoothBindingRequired") + "\n\n" + bindingAdvice,
                bindingAdvice);
            return;
        }
        var useAbsoluteMouse = BluetoothWindowMouseEnabled;
        var reportMapVersion = useAbsoluteMouse ? BluetoothHidProtocol.AbsoluteMouseReportMapVersion
            : BluetoothHidProtocol.ReportMapVersion;
        if (!await ConfirmBluetoothHidReportMapChangeAsync(reportMapVersion, startupToken) ||
            useAbsoluteMouse != BluetoothWindowMouseEnabled)
        {
            ControlStatus.Cancelled(ControlStatusMode.Bluetooth, statusDeviceName,
                LocalizationService.Get("ControlBluetoothCancelled"), LocalizationService.Get("ControlPrerequisiteCancelled"));
            return;
        }
        startupToken.ThrowIfCancellationRequested();
        if (_connectingBluetoothDevice != null &&
            (!DeviceViewModel.UdidEquals(_connectingBluetoothDevice, controlDeviceUdid) ||
             !string.Equals(savedBinding, GetBluetoothControlBinding(controlDeviceUdid), StringComparison.OrdinalIgnoreCase) ||
             !CanEnableBluetoothControlFor(controlDeviceUdid)))
        {
            ControlStatus.Cancelled(ControlStatusMode.Bluetooth, statusDeviceName);
            return;
        }
        if (!_controlRequests.ContainsKey(controlDeviceUdid) && _sessions.Get(controlDeviceUdid) is { } mirror)
            mirror.ControlRecovery = null;
        _bluetoothControlDeviceUdid = controlDeviceUdid;
        _reverseControlSetupActive = fromReverseControl && configurationOnly;
        _bluetoothControlNoticePending = ShowControlConfirmation && !fromReverseControl && _bluetoothNoticePolicy.ShouldShowForDevice(
            controlDeviceUdid);
        // The status window owns a five-second hand-off. Never allow a new
        // Bluetooth route to consume input before that hand-off completes.
        _bluetoothControlInputEnabled = false;
        _bluetoothControlInputPaused = false;
        Interlocked.Increment(ref _bluetoothControlInputSession);
        Interlocked.Increment(ref _bluetoothControlInputGeneration);
        _bluetoothControlStarting = true;
        NotifyBluetoothModeAvailability();
        OnPropertyChanged(nameof(CanStartBluetoothControl));
        OnPropertyChanged(nameof(CanStopBluetoothControl));
        OnPropertyChanged(nameof(CanToggleBluetoothControl));
        OnPropertyChanged(nameof(CanStartUsbControl));
        OnPropertyChanged(nameof(CanStartWirelessControl));
        OnPropertyChanged(nameof(CanToggleWiredControl));
        OnPropertyChanged(nameof(CanToggleWirelessControl));
        StartBluetoothControlCommand.NotifyCanExecuteChanged();
        StopBluetoothControlCommand.NotifyCanExecuteChanged();
        ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanToggleUsbControl));
        ToggleUsbControlCommand?.NotifyCanExecuteChanged();
        NotifyUsbControlStateChanged();

        try
        {
            AddDiagnosticLog(AppLog.Event("bluetooth_control_start_begin",
                ("device", AppLog.Device(controlDeviceUdid)),
                ("show_notice", _bluetoothControlNoticePending)));
            DiagnosticLogger.ReverseControl("bluetooth", "start_begin",
                ("device", AppLog.Device(controlDeviceUdid)),
                ("configuration_only", configurationOnly),
                ("absolute_mouse", useAbsoluteMouse),
                ("report_map_version", reportMapVersion),
                ("has_binding", savedBinding is not null));
            var targetDeviceName = Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid, controlDeviceUdid))?.Name;
            await StopDuoWiredShortcutsAsync();
            var started = await _bluetoothControl.StartAsync(controlDeviceUdid,
                targetDeviceName, preserveExistingBinding, savedBinding,
                startupToken,
                startupStage => ControlStatus.Report(ControlStatusMode.Bluetooth,
                    startupStage == BluetoothHidStartupStage.CheckingBluetooth
                        ? ControlStage.CheckingBluetooth
                        : ControlStage.SwitchingBluetoothPeripheral,
                    statusDeviceName,
                    startupStage == BluetoothHidStartupStage.CheckingBluetooth
                        ? LocalizationService.Get("ControlCheckingBluetoothSupport")
                        : LocalizationService.Get("ControlSwitchingBluetoothMode")),
                useAbsoluteMouse: useAbsoluteMouse);
            startupToken.ThrowIfCancellationRequested();
            if (!started || _bluetoothControl.HasTransportFailure)
            {
                var failureDetails = _bluetoothControl.Error ?? _bluetoothControl.Status;
                await CleanUpFailedBluetoothStartAsync();
                AddDiagnosticLog(AppLog.Event("bluetooth_control_start_complete",
                    ("success", false), ("advertising", false),
                    ("connected", false), ("error", failureDetails)));
                DiagnosticLogger.ReverseControlError("bluetooth", "start_failed",
                    ("error", failureDetails));
                ShowReverseControlError(LocalizationService.Get("ReverseControlTransportBluetooth"),
                    LocalizationService.Get("ReverseControlBluetoothFailureAdvice"),
                    technicalDetails: failureDetails);
                return;
            }

            // Advertising is a valid enabled state. Bluetooth drivers can
            // take much longer than eight seconds before iOS subscribes to
            // the HID reports, so remain available until explicitly stopped.
            _bluetoothControlEnabled = true;
            _bluetoothControlConnected = _bluetoothControl.IsConnected;
            ControlStatus.Report(ControlStatusMode.Bluetooth,
                ControlStage.WaitingForPhoneConnection, statusDeviceName,
                LocalizationService.Get("ControlBluetoothReadyToPair"));
            var bluetoothIdentity = _identityResolver.Resolve(Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid, controlDeviceUdid)));
            if (!configurationOnly && !string.IsNullOrWhiteSpace(bluetoothIdentity.AppleUdid))
                _reverseInputRouter.Begin(bluetoothIdentity.AppleUdid,
                    ReverseControlMode.Bluetooth);
            NotifyBluetoothControlStateChanged();
            AddUiLog(LocalizationService.Get(_bluetoothControlConnected
                ? "BluetoothControlConnected" : "BluetoothControlWaiting"));
            AddDiagnosticLog(AppLog.Event("bluetooth_control_start_complete",
                ("success", true), ("advertising", _bluetoothControl.IsAdvertising),
                ("connected", _bluetoothControlConnected)));
            DiagnosticLogger.ReverseControl("bluetooth", "start_complete",
                ("advertising", _bluetoothControl.IsAdvertising),
                ("connected", _bluetoothControlConnected));
            _bluetoothControlStartSucceeded = true;
            // Binding discovery and its modeless picker must not extend the
            // Bluetooth start command's UI-critical path.
            _ = EnsureBluetoothControlBindingAsync();
        }
        catch (OperationCanceledException)
        {
            await CleanUpFailedBluetoothStartAsync();
            ControlStatus.Cancelled(ControlStatusMode.Bluetooth, statusDeviceName,
                LocalizationService.Get("ControlBluetoothCancelled"));
        }
        catch (Exception error)
        {
            ControlStatus.Failed(ControlStatusMode.Bluetooth, statusDeviceName,
                LocalizationService.Get("ControlBluetoothStartFailed"), error.Message);
            await CleanUpFailedBluetoothStartAsync();
            AddDiagnosticLog(AppLog.Event("bluetooth_control_start_failed",
                ("error", AppLog.Error(error))));
            DiagnosticLogger.ReverseControlError("bluetooth", "start_failed",
                ("error", AppLog.Error(error)));
            ShowReverseControlError(LocalizationService.Get("ReverseControlTransportBluetooth"),
                LocalizationService.Get("ReverseControlBluetoothFailureAdvice"),
                technicalDetails: AppLog.Error(error));
        }
        finally
        {
            _bluetoothControlStarting = false;
            NotifyBluetoothModeAvailability();
            OnPropertyChanged(nameof(CanStartBluetoothControl));
            OnPropertyChanged(nameof(CanStopBluetoothControl));
            OnPropertyChanged(nameof(CanToggleBluetoothControl));
            OnPropertyChanged(nameof(CanToggleUsbControl));
            OnPropertyChanged(nameof(CanStartUsbControl));
            OnPropertyChanged(nameof(CanStartWirelessControl));
            OnPropertyChanged(nameof(CanToggleWiredControl));
            OnPropertyChanged(nameof(CanToggleWirelessControl));
            StartBluetoothControlCommand.NotifyCanExecuteChanged();
            StopBluetoothControlCommand.NotifyCanExecuteChanged();
            ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
            ToggleUsbControlCommand?.NotifyCanExecuteChanged();
        }
    }

    private async Task CleanUpFailedBluetoothStartAsync()
    {
        _bluetoothControlEnabled = false;
        _reverseControlSetupActive = false;
        _bluetoothControlConnected = false;
        _bluetoothControlCalibrated = false;
        ResetBluetoothControlInputState();
        if (_reverseInputRouter.Mode == ReverseControlMode.Bluetooth)
            _reverseInputRouter.Stop();
        ControlStatus.ResolvePrompt(new(ControlPromptAction.Cancel));
        try
        {
            await _bluetoothControl.StopAsync();
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("bluetooth_control_start_cleanup_failed",
                ("error", AppLog.Error(error))));
        }
        NotifyBluetoothControlStateChanged();
    }

    private bool CanStartReverseBluetoothPeripheral =>
        !_bluetoothControlEnabled && !_bluetoothControlStarting &&
        !_bluetoothControlStopping && !IsBusy && !_usbControlEnabled &&
        !_wirelessControlEnabled &&
        !_usbControlStarting && !_usbControlStopping;

    internal bool IsBluetoothReverseControlEnabled => _bluetoothControlEnabled;
    internal bool IsBluetoothPeripheralAdvertising => _bluetoothControl.IsAdvertising;
    internal string BluetoothPeripheralStatus => _bluetoothControl.Error ?? _bluetoothControl.Status;
    private Window? _bluetoothConfigurationOwner;
    private CancellationTokenSource? _bluetoothConfigurationCancellation;

    internal async Task<bool> StartBluetoothPeripheralForConfigurationAsync(string udid,
        Window owner, CancellationToken cancellationToken)
    {
        if (_bluetoothConfigurationOwner is not null || !CanStartReverseBluetoothPeripheral) return false;
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _bluetoothConfigurationOwner = owner;
        _bluetoothConfigurationCancellation = operationCancellation;
        try
        {
            await EnableBluetoothControlAsync(udid, fromReverseControl: true,
                configurationOnly: true, cancellationToken: operationCancellation.Token);
            operationCancellation.Token.ThrowIfCancellationRequested();
            if (ControlStatus.Current?.Stage == ControlStage.Cancelled)
                throw new OperationCanceledException();
            // The WinRT AdvertisementStatus property can lag the Started
            // event that made EnableBluetoothControlAsync succeed.
            return _bluetoothControlStartSucceeded && !_bluetoothControl.HasTransportFailure;
        }
        catch (OperationCanceledException)
        {
            ControlStatus.Cancelled(ControlStatusMode.Bluetooth,
                ControlStatus.Current?.DeviceName ?? "iPhone",
                LocalizationService.Get("ControlBluetoothCancelled"));
            throw;
        }
        finally
        {
            if (ControlStatus.Current?.Stage != ControlStage.Failed || operationCancellation.IsCancellationRequested)
                ReverseControlStatusWindow.CloseForOwner(owner, ControlStatus);
            _bluetoothConfigurationOwner = null;
            _bluetoothConfigurationCancellation = null;
        }
    }
    internal Task StopBluetoothPeripheralConfigurationAsync() =>
        _reverseControlSetupActive ? DisableBluetoothControlAsync() : Task.CompletedTask;
    internal async Task<IReadOnlyList<BluetoothClientInfo>> GetReverseBluetoothClientsAsync(
        CancellationToken cancellationToken = default)
    {
        var clients = await _bluetoothControl.DiscoverClientsAsync(cancellationToken);
        return clients.Select(MarkBluetoothClientBinding)
            .OrderByDescending(client => client.IsSubscribed)
            .ThenByDescending(client => client.IsBound)
            .ThenBy(client => client.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(client => client.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal Task<bool> IsBluetoothClientSubscribedAsync(string udid, string clientId,
        CancellationToken cancellationToken) =>
        _bluetoothControl.IsClientSubscribedAsync(udid, clientId, cancellationToken);

    internal async Task<bool> BindReverseBluetoothClientAsync(string udid, string clientId)
    {
        // The reverse-control window is configuration-only. Persist the
        // stable client ID now; the active HID service binds and enables input
        // later when the user explicitly starts Bluetooth control.
        if (!await IsBluetoothClientSubscribedAsync(udid, clientId, _shutdownCancellation.Token))
            return false;
        var saved = SaveBluetoothControlBinding(udid, clientId);
        if (saved && _reverseControlSetupActive && IsBluetoothControlTarget(udid) &&
            string.Equals(clientId, _bluetoothControl.TargetClientId, StringComparison.OrdinalIgnoreCase) &&
            _bluetoothControl.IsConnected)
            RememberBluetoothHidReportMap();
        return saved;
    }
    internal bool UnbindReverseBluetoothDevice(string udid)
    {
        var profile = _identityResolver.ResolveProfile(Devices.FirstOrDefault(device =>
            DeviceViewModel.UdidEquals(device.Udid, udid))).Profile;
        if (profile is null || !_reverseBindings.Unbind(profile.Id, DeviceIdentityType.Bluetooth))
            return false;
        if (DeviceViewModel.UdidEquals(_bluetoothControlDeviceUdid, udid) &&
            _bluetoothControlEnabled)
            _ = DisableBluetoothControlAsync();
        if (_duoShortcutsOwner is { } shortcuts && DeviceViewModel.UdidEquals(shortcuts.DeviceUdid, udid))
            _ = StopDuoWiredShortcutsAsync(shortcuts);
        return true;
    }

    private async Task<bool> ConfirmBluetoothHidReportMapChangeAsync(int reportMapVersion,
        CancellationToken cancellationToken)
    {
        if (Application.Current is not App app ||
            app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion == reportMapVersion)
            return true;
        var result = await ControlStatus.RequestPromptAsync(new(
            ControlPromptType.UserActionRequired,
            LocalizationService.Get("BluetoothControlReportMapChangedTitle"),
            LocalizationService.Get("BluetoothControlReportMapChangedBody"),
            LocalizationService.Get("BluetoothControlReportMapChangedConfirm"),
            LocalizationService.Get("Cancel"),
            TechnicalDetails: LocalizationService.Get("BluetoothControlReportMapChangedDetail")),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Action == ControlPromptAction.Primary) return true;
        AddDiagnosticLog(AppLog.Event("bluetooth_hid_report_map_repair_required",
            ("version", reportMapVersion)));
        return false;
    }

    private void RememberBluetoothHidReportMap()
    {
        if (Application.Current is not App app) return;
        var version = BluetoothUsesAbsoluteMouse ? BluetoothHidProtocol.AbsoluteMouseReportMapVersion
            : BluetoothHidProtocol.ReportMapVersion;
        var previous = app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion;
        if (previous == version) return;
        app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion = version;
        if (app.SaveUpdateSettings()) return;
        app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion = previous;
        AddDiagnosticLog(AppLog.Event("bluetooth_hid_report_map_ack_save_failed", ("version", version)));
    }

    private string? GetBluetoothControlBinding(string udid)
    {
        var device = Devices.FirstOrDefault(candidate => DeviceViewModel.UdidEquals(candidate.Udid, udid));
        return _identityResolver.ResolveControlBinding(device, ReverseControlMode.Bluetooth)?.TargetStableId;
    }

    private bool SaveBluetoothControlBinding(string udid, string clientId)
    {
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, udid));
        var profile = _identityResolver.ResolveProfile(device).Profile;
        if (profile is null) return false;
        // Choosing a Bluetooth client is explicit user confirmation. Bluetooth
        // itself has no model fingerprint to compare against the profile.
        return _reverseBindings.Bind(profile.Id, DeviceIdentityType.Bluetooth, clientId,
            clientId, null, userConfirmed: true).Success;
    }

    private async Task EnsureBluetoothControlBindingAsync()
    {
        if (_reverseControlSetupActive) return;
        if (!_bluetoothControlEnabled ||
            Interlocked.Exchange(ref _bluetoothBindingPromptInFlight, 1) != 0)
            return;
        try
        {
            var targetUdid = _bluetoothControlDeviceUdid;
            if (string.IsNullOrWhiteSpace(targetUdid)) return;
            var savedBinding = GetBluetoothControlBinding(targetUdid);
            if (savedBinding is not null && string.Equals(savedBinding,
                    _bluetoothControl.TargetClientId,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (_bluetoothControl.IsTargetClientConnected)
                    await CompleteBluetoothConnectionAsync();
                return;
            }

            // Wait only for local HID subscriptions. A saved identity needs no
            // Windows device scan or name lookups for unrelated subscribers.
            IReadOnlyList<BluetoothClientInfo> clients = [];
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (_bluetoothControlEnabled &&
                DeviceViewModel.UdidEquals(_bluetoothControlDeviceUdid, targetUdid))
            {
                if (savedBinding is not null)
                {
                    if (await IsBluetoothClientSubscribedAsync(targetUdid, savedBinding, _shutdownCancellation.Token))
                        break;
                }
                else
                {
                    clients = await RefreshBluetoothBindingClientsAsync(_shutdownCancellation.Token);
                    if (clients.Any(client => client.CanBind)) break;
                }
                if (DateTime.UtcNow >= deadline) return;
                await Task.Delay(500, _shutdownCancellation.Token);
            }
            if (!_bluetoothControlEnabled || !DeviceViewModel.UdidEquals(
                    _bluetoothControlDeviceUdid, targetUdid) ||
                !string.Equals(savedBinding, GetBluetoothControlBinding(targetUdid),
                    StringComparison.OrdinalIgnoreCase)) return;
            if (savedBinding is not null)
            {
                // The GATT subscription event can arrive before the route
                // refresh publishes TargetClientId. Restore only the saved ID.
                if (!string.Equals(savedBinding, _bluetoothControl.TargetClientId, StringComparison.OrdinalIgnoreCase) &&
                    !await _bluetoothControl.BindTargetClientAsync(targetUdid, savedBinding)) return;
                if (!_bluetoothControlEnabled || !DeviceViewModel.UdidEquals(
                        _bluetoothControlDeviceUdid, targetUdid)) return;
                _bluetoothControlConnected = _bluetoothControl.IsTargetClientConnected;
                NotifyBluetoothControlStateChanged();
                if (_bluetoothControlConnected)
                    await CompleteBluetoothConnectionAsync();
                return;
            }
            var targetName = Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid, targetUdid))?.DisplayName ?? targetUdid;
            if (!_bluetoothBindingPromptedTargets.Add(targetUdid)) return;
            static IReadOnlyList<ControlPromptOption> Options(IReadOnlyList<BluetoothClientInfo> items) =>
                items.Select(client => new ControlPromptOption(
                    client.Id,
                    client.DisplayName,
                    LocalizationService.Join(" · ", new[]
                    {
                        client.ConnectionTimeText,
                        client.IdentifierText,
                        client.IsBound ? client.BindingText : null,
                    }.Where(value => !string.IsNullOrWhiteSpace(value))),
                    IsEnabled: client.CanBind)).ToArray();
            var prompt = new ControlPrompt(
                ControlPromptType.Selection,
                LocalizationService.Get("BluetoothClientBindingTitle"),
                LocalizationService.Format("BluetoothClientBindingTargetFormat", targetName) + "\n" +
                    LocalizationService.Get("BluetoothClientBindingHint"),
                LocalizationService.Get("BluetoothClientBindingConfirm"),
                LocalizationService.Get("Cancel"),
                Options: Options(clients))
            {
                RefreshOptions = async token => Options(await RefreshBluetoothBindingClientsAsync(token))
            };
            var selectedResult = await ControlStatus.RequestPromptAsync(prompt,
                _shutdownCancellation.Token);
            var selected = selectedResult.Action == ControlPromptAction.Primary
                ? selectedResult.Value : null;
            if (!_bluetoothControlEnabled || !DeviceViewModel.UdidEquals(
                    _bluetoothControlDeviceUdid, targetUdid) ||
                string.IsNullOrWhiteSpace(selected) ||
                _reverseBindings.FindByIdentity(DeviceIdentityType.Bluetooth, selected) != null ||
                !await _bluetoothControl.BindTargetClientAsync(targetUdid,
                    selected)) return;
            if (!_bluetoothControlEnabled || !DeviceViewModel.UdidEquals(
                    _bluetoothControlDeviceUdid, targetUdid)) return;
            if (!SaveBluetoothControlBinding(targetUdid, selected))
            {
                AddDiagnosticLog(AppLog.Event("bluetooth_control_binding_save_failed",
                    ("device", AppLog.Device(targetUdid))));
                return;
            }
            _bluetoothControlConnected = _bluetoothControl.IsTargetClientConnected;
            NotifyBluetoothControlStateChanged();
            if (_bluetoothControlConnected)
                await CompleteBluetoothConnectionAsync();
        }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested)
        {
            // Normal application shutdown ends the modeless binding poll.
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("bluetooth_control_binding_refresh_failed",
                ("error", AppLog.Error(error))));
            DiagnosticLogger.ReverseControlError("bluetooth",
                "binding_refresh_failed", ("error", AppLog.Error(error)));
        }
        finally
        {
            Volatile.Write(ref _bluetoothBindingPromptInFlight, 0);
        }
    }

    private BluetoothClientInfo MarkBluetoothClientBinding(BluetoothClientInfo client)
    {
        var profile = _reverseBindings.FindByIdentity(DeviceIdentityType.Bluetooth, client.Id);
        return profile is null ? client : client with { BoundDeviceName = profile.DisplayName };
    }

    private async Task<IReadOnlyList<BluetoothClientInfo>>
        RefreshBluetoothBindingClientsAsync(CancellationToken cancellationToken)
    {
        // Starting control must never offer a Windows-only BLE connection as a route.
        var clients = await _bluetoothControl.GetSubscribedClientInfosAsync(cancellationToken);
        return clients.Select(MarkBluetoothClientBinding).ToArray();
    }

    internal bool UnbindBluetoothControlBinding(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return false;
        var profile = _reverseBindings.FindByIdentity(DeviceIdentityType.Bluetooth, clientId);
        if (profile is null || !_reverseBindings.UnbindBluetoothByStableId(clientId)) return false;
        _bluetoothBindingPromptedTargets.Clear();
        var activeProfile = _identityResolver.ResolveProfile(Devices.FirstOrDefault(device =>
            DeviceViewModel.UdidEquals(device.Udid, _bluetoothControlDeviceUdid))).Profile;
        if (_bluetoothControlEnabled && activeProfile?.Id == profile.Id)
            _ = DisableBluetoothControlAsync();
        AddDiagnosticLog(AppLog.Event("bluetooth_control_binding_removed",
            ("profile", profile.Id)));
        return true;
    }

    internal async Task<bool> ClearBluetoothControlBindingsAsync()
    {
        if (_reverseBindings.ClearBluetoothBindings() == 0)
        {
            if (_bluetoothControlEnabled) await DisableBluetoothControlAsync();
            return true;
        }
        _bluetoothBindingPromptedTargets.Clear();
        if (_bluetoothControlEnabled) await DisableBluetoothControlAsync();
        return true;
    }

    internal async Task SwitchBluetoothControlTargetAsync(string? targetDeviceUdid)
    {
        if (!_bluetoothControlEnabled || _bluetoothControlStopping ||
            _bluetoothControlStarting || DeviceViewModel.UdidEquals(
                _bluetoothControlDeviceUdid, targetDeviceUdid))
            return;

        AddDiagnosticLog(AppLog.Event("bluetooth_control_target_switch_begin",
            ("from", AppLog.Device(_bluetoothControlDeviceUdid)),
            ("to", AppLog.Device(targetDeviceUdid))));
        await DisableBluetoothControlAsync();
        if (!string.IsNullOrWhiteSpace(targetDeviceUdid))
            await EnableBluetoothControlAsync(targetDeviceUdid,
                preserveExistingBinding: true);
        AddDiagnosticLog(AppLog.Event("bluetooth_control_target_switch_complete",
            ("target", AppLog.Device(_bluetoothControlDeviceUdid)),
            ("enabled", _bluetoothControlEnabled)));
    }

    internal async Task DisableBluetoothControlAsync()
    {
        if (_bluetoothControlStopping ||
            (!_bluetoothControlEnabled && !_bluetoothControlStarting &&
             !_bluetoothControl.IsAdvertising)) return;
        _bluetoothControlStopping = true;
        NotifyBluetoothModeAvailability();
        var controlDeviceUdid = _bluetoothControlDeviceUdid;
        AddDiagnosticLog(AppLog.Event("bluetooth_control_stop_begin",
            ("device", AppLog.Device(controlDeviceUdid)),
            ("connected", _bluetoothControlConnected)));
        DiagnosticLogger.ReverseControl("bluetooth", "stop_begin",
            ("device", AppLog.Device(controlDeviceUdid)),
            ("connected", _bluetoothControlConnected));
        try
        {
            _bluetoothControlEnabled = false;
            _reverseControlSetupActive = false;
            _bluetoothControlConnected = false;
            _bluetoothControlCalibrated = false;
            ResetBluetoothControlInputState();
            if (_reverseInputRouter.Mode == ReverseControlMode.Bluetooth)
                _reverseInputRouter.Stop();
            NotifyBluetoothControlStateChanged();
            ControlStatus.ResolvePrompt(new(ControlPromptAction.Cancel));
            if (!string.IsNullOrWhiteSpace(controlDeviceUdid))
                _bluetoothBindingPromptedTargets.Remove(controlDeviceUdid);
            try { await _bluetoothControl.ReleaseAllAsync(keepPumpStopped: true); }
            catch (Exception error)
            {
                AddDiagnosticLog(AppLog.Event("bluetooth_control_release_failed",
                    ("error", AppLog.Error(error))));
            }
            await _bluetoothControl.StopAsync();
            AddDiagnosticLog(AppLog.Event("bluetooth_control_stop_complete"));
            DiagnosticLogger.ReverseControl("bluetooth", "stop_complete");
        }
        catch (Exception error)
        {
            // Automatic disconnect handling invokes this method without an
            // awaiting caller. Contain shutdown failures here so a broken
            // Bluetooth stack cannot become an unobserved process-level task.
            AddDiagnosticLog(AppLog.Event("bluetooth_control_stop_failed",
                ("error", AppLog.Error(error))));
            DiagnosticLogger.ReverseControlError("bluetooth", "stop_failed",
                ("error", AppLog.Error(error)));
        }
        finally
        {
            _bluetoothControlStopping = false;
            NotifyBluetoothModeAvailability();
            OnPropertyChanged(nameof(CanStartBluetoothControl));
            OnPropertyChanged(nameof(CanStopBluetoothControl));
            OnPropertyChanged(nameof(CanToggleBluetoothControl));
            OnPropertyChanged(nameof(CanToggleUsbControl));
            OnPropertyChanged(nameof(CanStartUsbControl));
            OnPropertyChanged(nameof(CanStartWirelessControl));
            OnPropertyChanged(nameof(CanToggleWiredControl));
            OnPropertyChanged(nameof(CanToggleWirelessControl));
            StartBluetoothControlCommand.NotifyCanExecuteChanged();
            StopBluetoothControlCommand.NotifyCanExecuteChanged();
            ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
            ToggleUsbControlCommand?.NotifyCanExecuteChanged();
        }
    }

    private async Task CompleteBluetoothConnectionAsync()
    {
        if (!_bluetoothControlEnabled || !_bluetoothControlConnected ||
            _bluetoothControlCalibrated || _bluetoothCalibrationInProgress) return;
        _bluetoothCalibrationInProgress = true;
        try
        {
            var statusDeviceName = Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid,
                    _bluetoothControlDeviceUdid))?.Name ?? "iPhone";
            ControlStatus.Report(ControlStatusMode.Bluetooth,
                ControlStage.VerifyingTouch, statusDeviceName,
                LocalizationService.Get("ControlCheckingHidChannel"));
            var calibrated = await CalibrateBluetoothControlAsync();
            if (!_bluetoothControlEnabled) return;
            if (!_bluetoothControl.IsConnected)
            {
                ControlStatus.Report(ControlStatusMode.Bluetooth,
                    ControlStage.WaitingForPhoneConnection, statusDeviceName,
                    LocalizationService.Get("ControlBluetoothDisconnected"));
                return;
            }
            if (!calibrated)
            {
                ControlStatus.Failed(ControlStatusMode.Bluetooth, statusDeviceName,
                    LocalizationService.Get("ControlBluetoothTouchFailed"),
                    LocalizationService.Get("ControlHidRouteFailed"));
                return;
            }
            _bluetoothControlCalibrated = true;
            _pendingAutoBluetooth = null;
            RememberBluetoothHidReportMap();
            NotifyBluetoothControlStateChanged();
            AddUiLog(LocalizationService.Get("BluetoothControlConnected"));
            AddDiagnosticLog(AppLog.Event("bluetooth_control_connected",
                ("device", AppLog.Device(_bluetoothControlDeviceUdid))));
            DiagnosticLogger.ReverseControl("bluetooth", "connected",
                ("device", AppLog.Device(_bluetoothControlDeviceUdid)),
                ("input_enabled", _bluetoothControlInputEnabled));
            // The connection status window owns a fixed five-second hand-off.
            // Keep Raw Input and all HID sends disabled until that independent
            // deadline elapses, so no movement recorded before/during the
            // status window can leak into the live control route.
            ControlStatus.Ready(ControlStatusMode.Bluetooth, statusDeviceName);
            StartBluetoothInputCountdownFallback();
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("bluetooth_control_calibration_failed",
                ("error", AppLog.Error(error))));
        }
        finally
        {
            _bluetoothCalibrationInProgress = false;
        }
    }

    internal bool IsUsbControlTarget(string? udid) => FindControl(udid)?.InputEnabled == true;

    internal bool IsWirelessControlTarget(string? udid) => FindControl(udid)?.WirelessEnabled == true;

    internal string? GetAutomaticUsbControlDeviceId() => Devices
        .FirstOrDefault(device => !device.IsWireless && !device.IsMediaCast && !device.IsPairedNetwork)?.Udid;

    internal string? ResolveAppleUdid(string mirrorDeviceId) =>
        _identityResolver.Resolve(Devices.FirstOrDefault(d =>
            DeviceViewModel.UdidEquals(d.Udid, mirrorDeviceId))).AppleUdid;

    internal async Task SendUsbTouchAsync(string action, double normalizedX,
        double normalizedY, string? targetUdid,
        CancellationToken cancellationToken = default, Func<bool>? canSend = null)
    {
        if (targetUdid is null || !AutomationHumanAllowed(targetUdid)) return;
        var humanGuard = AutomationHumanGuard(targetUdid);
        var previousGuard = canSend;
        canSend = () => humanGuard() && previousGuard?.Invoke() != false;
        var bridge = GetReadyUsbControlBridge(targetUdid);
        if (bridge is null ||
            !CoreDeviceTouchProtocol.IsNormalizedCoordinate(normalizedX) ||
            !CoreDeviceTouchProtocol.IsNormalizedCoordinate(normalizedY)) return;
        try
        {
            await SendRoutedTouchAsync(bridge, action, normalizedX, normalizedY, 1,
                cancellationToken, canSend);
        }
        catch (InvalidOperationException) when (!bridge.IsReady)
        {
            // Recovery may close the gate after target selection while this
            // packet waits for the writer. Dropping it is the intended pause.
        }
    }


    private UsbTouchBridgeHost? GetReadyUsbControlBridge(string? targetUdid)
    {
        var control = FindControl(targetUdid);
        return control is { WiredEnabled: true, WiredConnected: true, WiredBridge.IsReady: true }
            ? control.WiredBridge
            : control is { WirelessEnabled: true, WirelessConnected: true, WirelessBridge.IsReady: true }
                ? control.WirelessBridge : null;
    }

    internal async Task ToggleUsbControlAsync()
    {
        if (!CanToggleUsbControl || ProjectionManagesWirelessControl(SelectedDevice?.Udid)) return;
        if (_usbControlEnabled) await StopWiredControlByUserAsync(SelectedDevice?.Udid);
        else if (_wirelessControlEnabled)
            await CancelReverseControlAsync(ControlStatusMode.Wireless, SelectedDevice?.Udid);
        else if (CanEnableWirelessControlFor(SelectedDevice)) await EnableWirelessControlAsync();
        else await EnableUsbControlAsync();
    }

    // Transport-specific shortcuts and setup tools use these same start paths.
    internal Task StartBluetoothControlAsync(string? targetDeviceUdid = null) =>
        EnableBluetoothControlAsync(targetDeviceUdid);

    internal Task CancelReverseControlAsync(ControlStatusMode mode, string? targetDeviceUdid = null)
    {
        var target = targetDeviceUdid ?? (mode == ControlStatusMode.Bluetooth ? _bluetoothControlDeviceUdid : SelectedDevice?.Udid);
        UserStoppedControl(target);
        if (mode == ControlStatusMode.Bluetooth)
        {
            if (_bluetoothControlDeviceUdid != null && target != null &&
                !DeviceViewModel.UdidEquals(_bluetoothControlDeviceUdid, target)) return Task.CompletedTask;
            ControlStatus.ResolvePrompt(new(ControlPromptAction.Cancel));
            return DisableBluetoothControlAsync();
        }
        return DisableDeviceControlAsync(target, mode == ControlStatusMode.Wireless);
    }

    private Task StopWiredControlByUserAsync(string? target) =>
        CancelReverseControlAsync(ControlStatusMode.Usb, target);

    internal async Task ToggleWiredControlAsync(string? targetDeviceUdid = null)
    {
        var target = targetDeviceUdid ?? SelectedDevice?.Udid;
        if (FindControl(target)?.WiredEnabled == true) await StopWiredControlByUserAsync(target);
        else if (CanToggleMirroringControl(target, wireless: false)) await StartUsbControlAsync(target);
    }

    internal async Task ToggleWirelessControlAsync(string? targetDeviceUdid = null)
    {
        var target = targetDeviceUdid ?? SelectedDevice?.Udid;
        if (ProjectionManagesWirelessControl(target)) return;
        if (FindControl(target)?.WirelessEnabled == true) await CancelReverseControlAsync(ControlStatusMode.Wireless, target);
        else if (CanToggleMirroringControl(target, wireless: true)) await StartWirelessControlAsync(target);
    }

    internal Task StartUsbControlAsync(string? targetDeviceUdid = null) =>
        StartDeviceControlAsync(targetDeviceUdid, wireless: false);

    internal Task StartWirelessControlAsync(string? targetDeviceUdid = null) =>
        StartDeviceControlAsync(targetDeviceUdid, wireless: true);

    private Task EnableUsbControlAsync() => StartUsbControlAsync();
    private Task EnableWirelessControlAsync() => StartWirelessControlAsync();

    private static string WirelessControlReadyText(UsbTouchBridgeHost bridge) => LocalizationService.Get(
        bridge.AuthMode switch
        {
            "indigo" => "ReverseControlWirelessEnabledIndigo",
            "direct" => "ReverseControlWirelessEnabledDirect",
            _ => "ReverseControlWirelessEnabled",
        });

    private async Task EnableWirelessControlCoreAsync(DeviceControlSession control, CancellationToken cancellationToken,
        bool allowScreenStream)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || control.Stopping) return;
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, control.DeviceUdid));
        if (!ValidateControlBinding(control, device, ControlStatusMode.Wireless)) return;
        var boundUdid = control.AppleUdid!;
        if (!await ConfirmReverseControlPrerequisitesAsync(control, wireless: true, cancellationToken))
        { control.ControlStatus.Cancelled(ControlStatusMode.Wireless, device.Name, LocalizationService.Get("ControlWirelessCancelled"), LocalizationService.Get("ControlPrerequisiteCancelled")); return; }
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidateControlBinding(control, device, ControlStatusMode.Wireless)) return;
        control.Starting = true;
        control.WirelessStartupTerminated = false;
        control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.CheckingPermissions, device.Name, LocalizationService.Get("ControlCheckingDevicePermissions"));
        control.Status = LocalizationService.Get("ReverseControlConnectingWireless");
        DiagnosticLogger.ReverseControl("wireless", "start_begin",
            ("device", AppLog.Device(device.Udid)), ("apple_device", AppLog.Device(boundUdid)));
        NotifyUsbControlStateChanged();
        var bridge = new UsbTouchBridgeHost { NativeKeyboardVisible = ShowNativeKeyboard };
        control.WirelessBridge = bridge;
        AttachWirelessBridgeEvents(control, bridge, device);
        var lockdownGateHeld = false;
        try
        {
            if (_bluetoothControlEnabled && IsBluetoothControlTarget(device.Udid)) await DisableBluetoothControlAsync();
            control.Status = LocalizationService.Get("ReverseControlConnectingWireless");
            control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.Connecting, device.Name, LocalizationService.Get("ControlConnectingChannel"));
            NotifyUsbControlStateChanged();
            var bridgePath = Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
            // The bridge owns Network usbmux/mDNS discovery. Do not gate this
            // path on the optional system Bonjour service or launch repair UI.
            await _lockdownHandshakeGate.WaitAsync(cancellationToken);
            lockdownGateHeld = true;
            EnsureControlBindingCurrent(control, device, ControlStatusMode.Wireless, cancellationToken);
            await bridge.StartAsync(UsbTouchTransport.Wireless, boundUdid, bridgePath,
                cancellationToken, CoreDeviceControlPreviewSize(device),
                allowScreenStream, control.InputMode);
            EnsureControlBindingCurrent(control, device, ControlStatusMode.Wireless, cancellationToken);
            if (!bridge.IsReady || control.WirelessStartupTerminated ||
                !DeviceViewModel.UdidEquals(_identityResolver.Resolve(device).AppleUdid, boundUdid))
                throw new InvalidOperationException(LocalizationService.Get("ControlWirelessStartupDisconnected"));
            PrepareReadyControlBridge(device, bridge);
            control.WirelessEnabled = control.WirelessConnected = true;
            control.WirelessTarget = device.Udid;
            control.Router.Begin(boundUdid, ReverseControlMode.Wireless);
            control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.InitializingServices, device.Name, LocalizationService.Get("ControlInitializingInput"));
            control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.StartingInputRouter, device.Name, LocalizationService.Get("ControlPreparingInput"));
            control.ControlStatus.Ready(ControlStatusMode.Wireless, device.Name);
            control.Status = WirelessControlReadyText(bridge);
            DiagnosticLogger.ReverseControl("wireless", "start_complete",
                ("device", AppLog.Device(device.Udid)), ("gate_open", bridge.GateOpen),
                ("auth_mode", bridge.AuthMode));
        }
        catch (Exception error)
        {
            CheckControlFailure(control.DeviceUdid, error, bridge.LastErrorCode);
            if (!cancellationToken.IsCancellationRequested)
                control.ControlStatus.Failed(ControlStatusMode.Wireless, device?.Name ?? "iPhone", LocalizationService.Get("ControlWirelessStartupFailed"), error.Message);
            if (ReferenceEquals(control.WirelessBridge, bridge)) control.WirelessBridge = null;
            try { await bridge.DisposeAsync(); }
            catch (Exception cleanupError)
            {
                BlockFallback(control.DeviceUdid);
                DiagnosticLogger.ReverseControlError("wireless", "startup_cleanup_failed",
                    ("error", AppLog.Error(cleanupError)));
            }
            if (cancellationToken.IsCancellationRequested) return;
            control.Status = LocalizationService.Format("ReverseControlWirelessFailedFormat", GetUsbControlFailureMessage(error, bridge, wireless: true));
            ShowDeviceControlError(control, LocalizationService.Get("ReverseControlTransportWireless"),
                GetUsbControlFailureMessage(error, bridge, wireless: true),
                technicalDetails: $"{bridge.LastErrorCode}: {AppLog.Error(error)}");
            DiagnosticLogger.ReverseControlError("wireless", "start_failed",
                ("device", AppLog.Device(device?.Udid)), ("error", AppLog.Error(error)),
                ("bridge_code", bridge.LastErrorCode), ("bridge_diagnostic", bridge.LastDiagnostic));
        }
        finally
        {
            if (lockdownGateHeld) _lockdownHandshakeGate.Release();
            control.Starting = false;
            NotifyUsbControlStateChanged();
            if (control.WirelessStartupTerminated && control.WirelessEnabled &&
                !control.Stopping && Application.Current?.Dispatcher is { } dispatcher)
                _ = dispatcher.BeginInvoke(new Action(() => _ = RecoverWirelessControlAsync(control)));
        }
    }

    private void AttachWirelessBridgeEvents(DeviceControlSession control, UsbTouchBridgeHost bridge, DeviceViewModel device)
    {
        bridge.InputAdmission = () => AutomationOwnership.EnterInput(AutomationPhysicalId(control.DeviceUdid));
        var clipboardSync = ClipboardSync;
        bridge.StatusChanged += (_, bridgeEvent) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            if (bridgeEvent.EventName is "ready" or "error" ||
                (bridgeEvent.EventName == "status" && bridgeEvent.Code is "terminated" or "recovery_triggered"))
                clipboardSync.ForgetReads(bridge);
            var clipboardSequence = clipboardSync.CaptureReadEvent(bridge,
                bridgeEvent.EventName, bridgeEvent.ClipboardReadId);
            if (bridgeEvent.EventName is "clipboard_read_started" or "clipboard_read_finished" ||
                (bridgeEvent.EventName == "clipboard_text" && clipboardSequence is null)) return;
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(control.WirelessBridge, bridge) || _disposed) return;
                if (bridgeEvent.EventName == "clipboard_text")
                {
                    HandleClipboardTextFromDevice(control.DeviceUdid, bridge, bridgeEvent.Text, clipboardSequence!);
                    return;
                }
                if (bridgeEvent.EventName == "warning" && bridgeEvent.Code == "paste_failed")
                    ShowClipboardPasteFailure(control);
                LogBridgeEvent("wireless", bridgeEvent);
                UpdateReverseControlStartupStatus(control,
                    LocalizationService.Get("ReverseControlTransportWireless"),
                    ControlStatusMode.Wireless, bridgeEvent);
                if (bridgeEvent.EventName == "status" && bridgeEvent.Code == "recovery_triggered")
                {
                    control.WirelessConnected = false;
                    control.Router.Stop();
                    control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.Recovering,
                        device.Name, LocalizationService.Get("ControlReconnectingChannel"));
                    control.Status = LocalizationService.Get("ReverseControlWirelessDisconnected");
                    NotifyUsbControlStateChanged();
                    return;
                }
                if (bridgeEvent.EventName == "ready" && control.WirelessEnabled &&
                    !control.WirelessConnected && !control.Stopping && bridge.IsReady)
                {
                    if (!IsControlBindingCurrent(control, device, ControlStatusMode.Wireless) ||
                        !DeviceViewModel.UdidEquals(control.AppleUdid, bridge.Udid))
                    {
                        _ = DisableWirelessControlAsync(control);
                        return;
                    }
                    PrepareReadyControlBridge(device, bridge);
                    control.WirelessConnected = true;
                    control.Failed = false;
                    control.Router.Begin(bridge.Udid!, ReverseControlMode.Wireless);
                    control.ControlStatus.Ready(ControlStatusMode.Wireless, device.Name);
                    control.Status = WirelessControlReadyText(bridge);
                    DiagnosticLogger.ReverseControl("wireless", "sender_restored",
                        ("device", AppLog.Device(device.Udid)), ("owner", "existing_bridge"));
                    NotifyUsbControlStateChanged();
                    return;
                }
                if (bridgeEvent.EventName is not ("error" or "status") ||
                    (bridgeEvent.EventName == "status" && bridgeEvent.Code != "terminated"))
                    return;
                if (control.Starting)
                {
                    control.WirelessStartupTerminated = true;
                    return;
                }
                if (control.Stopping || !control.WirelessEnabled) return;
                control.WirelessConnected = false;
                control.Router.Stop();
                control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.Recovering,
                    device.Name, LocalizationService.Get("ControlReconnectingChannel"));
                control.Status = LocalizationService.Get("ReverseControlWirelessDisconnected");
                NotifyUsbControlStateChanged();
                _ = RecoverWirelessControlAsync(control);
            }));
        };
    }

    private Task RecoverWirelessControlAsync(DeviceControlSession control, UsbTouchBridgeHost? failedBridge = null) =>
        control.WirelessOperation.RunAsync(token => failedBridge is null || ReferenceEquals(control.WirelessBridge, failedBridge)
            ? RecoverWirelessControlCoreAsync(control, token) : Task.CompletedTask, _shutdownCancellation.Token);

    private async Task RecoverWirelessControlCoreAsync(DeviceControlSession control, CancellationToken cancellationToken)
    {
        if (_disposed || !control.WirelessEnabled || control.Stopping) return;
        var deviceUdid = control.WirelessTarget;
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, deviceUdid));
        var appleUdid = control.AppleUdid;
        var oldBridge = control.WirelessBridge;
        control.WirelessBridge = null;
        control.WirelessConnected = false;
        control.Router.Stop();
        if (oldBridge is not null)
        {
            try { await oldBridge.DisposeAsync(); }
            catch (Exception error)
            {
                BlockFallback(control.DeviceUdid);
                DiagnosticLogger.ReverseControlError("wireless", "old_bridge_cleanup_failed",
                    ("error", AppLog.Error(error)));
            }
        }
        if (!ValidateControlBinding(control, device, ControlStatusMode.Wireless) || string.IsNullOrWhiteSpace(appleUdid))
        {
            control.WirelessEnabled = false;
            control.WirelessTarget = null;
            control.Status = LocalizationService.Get("ReverseControlWirelessOff");
            NotifyUsbControlStateChanged();
            return;
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!control.WirelessEnabled || control.Stopping ||
                !DeviceViewModel.UdidEquals(control.WirelessTarget, deviceUdid)) return;
            control.ControlStatus.Report(ControlStatusMode.Wireless, ControlStage.Recovering,
                device.Name, LocalizationService.Format("ControlWirelessRetryFormat", attempt),
                retryAttempt: attempt, retryLimit: 3);
            await Task.Delay(attempt * 1000, cancellationToken);
            if (!ValidateControlBinding(control, device, ControlStatusMode.Wireless))
            {
                control.WirelessEnabled = false;
                control.WirelessTarget = null;
                control.Status = LocalizationService.Get("ReverseControlWirelessOff");
                NotifyUsbControlStateChanged();
                return;
            }
            var bridge = new UsbTouchBridgeHost { NativeKeyboardVisible = ShowNativeKeyboard };
            control.WirelessBridge = bridge;
            AttachWirelessBridgeEvents(control, bridge, device);
            var lockdownGateHeld = false;
            try
            {
                await _lockdownHandshakeGate.WaitAsync(cancellationToken);
                lockdownGateHeld = true;
                EnsureControlBindingCurrent(control, device, ControlStatusMode.Wireless, cancellationToken);
                var bridgePath = Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
                await bridge.StartAsync(UsbTouchTransport.Wireless, appleUdid,
                    bridgePath, cancellationToken, CoreDeviceControlPreviewSize(device),
                    allowScreenStream: oldBridge?.AllowsScreenStream == true && UsesCoreDeviceProjection(device.Udid),
                    inputMode: control.InputMode);
                EnsureControlBindingCurrent(control, device, ControlStatusMode.Wireless, cancellationToken);
                if (!bridge.IsReady || !ReferenceEquals(control.WirelessBridge, bridge) ||
                    control.Stopping || !control.WirelessEnabled)
                    throw new InvalidOperationException(LocalizationService.Get("ControlWirelessRecoveryDisconnected"));
                PrepareReadyControlBridge(device, bridge);
                control.WirelessConnected = true;
                control.Router.Begin(appleUdid, ReverseControlMode.Wireless);
                control.Status = WirelessControlReadyText(bridge);
                control.ControlStatus.Ready(ControlStatusMode.Wireless, device.Name);
                NotifyUsbControlStateChanged();
                return;
            }
            catch (Exception error)
            {
                if (ReferenceEquals(control.WirelessBridge, bridge)) control.WirelessBridge = null;
                try { await bridge.DisposeAsync(); }
                catch { BlockFallback(control.DeviceUdid); }
                if (cancellationToken.IsCancellationRequested) return;
                CheckControlFailure(control.DeviceUdid, error, bridge.LastErrorCode);
                DiagnosticLogger.ReverseControlError("wireless", "recovery_failed",
                    ("device", AppLog.Device(deviceUdid)), ("attempt", attempt),
                    ("error", AppLog.Error(error)));
                var prerequisiteFailure = bridge.LastErrorCode is
                    "developer_image_required" or "developer_mode_required" or
                    "apple_device_not_trusted" or "wireless_remote_pairing_required" or
                    "device_identity_mismatch" or "developer_image_bundle_invalid" or
                    "developer_image_download_incompatible";
                if (attempt == 3 || prerequisiteFailure || !IsControlBindingCurrent(control, device, ControlStatusMode.Wireless))
                {
                    control.WirelessEnabled = false;
                    control.WirelessTarget = null;
                    control.Status = LocalizationService.Format(
                        "ReverseControlWirelessFailedFormat",
                        GetUsbControlFailureMessage(error, bridge, wireless: true));
                    if (lockdownGateHeld)
                    {
                        _lockdownHandshakeGate.Release();
                        lockdownGateHeld = false;
                    }
                    if (!prerequisiteFailure && TryContinueControl(control.DeviceUdid, ReverseControlMode.Wireless)) return;
                    control.ControlStatus.Failed(ControlStatusMode.Wireless, device.Name,
                        LocalizationService.Get("ControlWirelessRecoveryFailed"), error.Message);
                    ShowDeviceControlError(control,
                        LocalizationService.Get("ReverseControlTransportWireless"),
                        GetUsbControlFailureMessage(error, bridge, wireless: true),
                        "ReverseControlRecoveryErrorTitle",
                        $"{bridge.LastErrorCode}: {AppLog.Error(error)}");
                    return;
                }
            }
            finally
            {
                if (lockdownGateHeld) _lockdownHandshakeGate.Release();
                NotifyUsbControlStateChanged();
            }
        }
    }

    private Task DisableWirelessControlAsync(DeviceControlSession control) =>
        control.StopOperation.RunAsync(_ => DisableWirelessControlCoreAsync(control));

    private async Task DisableWirelessControlCoreAsync(DeviceControlSession control)
    {
        if (control.Stopping) return;
        if (!control.WirelessEnabled && (!control.Starting || !control.RequestedWireless) &&
            control.WirelessBridge is null) return;
        control.Stopping = true;
        control.ControlStatus.ResolvePrompt(new(ControlPromptAction.Cancel));
        NotifyUsbControlStateChanged();
        control.WirelessEnabled = control.WirelessConnected = false;
        control.WirelessTarget = null;
        control.Router.Stop();
        try
        {
            await control.WirelessOperation.CancelAsync();
            var bridge = control.WirelessBridge;
            control.WirelessBridge = null;
            if (bridge is not null) await bridge.DisposeAsync();
            control.Status = LocalizationService.Get("ReverseControlWirelessOff");
            DiagnosticLogger.ReverseControl("wireless", "stop_complete");
        }
        catch (Exception error)
        {
            control.Failed = true;
            control.Status = LocalizationService.Format("ReverseControlWirelessStopFailedFormat", error.Message);
            AddDiagnosticLog(AppLog.Event("wireless_control_stop_failed",
                ("error", AppLog.Error(error))));
            DiagnosticLogger.ReverseControlError("wireless", "stop_failed",
                ("error", AppLog.Error(error)));
            ShowDeviceControlError(control, LocalizationService.Get("ReverseControlTransportWireless"),
                LocalizationService.Get("ReverseControlStopFailureAdvice"),
                "ReverseControlStopErrorTitle", AppLog.Error(error),
                retryOperation: () => DisableWirelessControlAsync(control));
        }
        finally
        {
            control.Stopping = false;
            NotifyUsbControlStateChanged();
        }
    }

    private async Task EnableUsbControlCoreAsync(DeviceControlSession control, CancellationToken cancellationToken,
        bool allowScreenStream)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || control.Stopping) return;
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, control.DeviceUdid));
        if (!ValidateControlBinding(control, device, ControlStatusMode.Usb)) return;
        if (!await ConfirmReverseControlPrerequisitesAsync(control, wireless: false, cancellationToken))
        { control.ControlStatus.Cancelled(ControlStatusMode.Usb, device?.Name ?? "iPhone", LocalizationService.Get("ControlWiredCancelled"), LocalizationService.Get("ControlPrerequisiteCancelled")); return; }
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidateControlBinding(control, device, ControlStatusMode.Usb)) return;
        var boundUsbUdid = control.AppleUdid!;
        control.Starting = true;
        control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.CheckingPermissions, device.Name, LocalizationService.Get("ControlCheckingDevicePermissions"));
        control.Failed = false;
        control.WiredTarget = device.Udid;
        control.Status = LocalizationService.Get("ReverseControlUsbConnecting");
        DiagnosticLogger.ReverseControl("usb", "start_begin",
            ("device", AppLog.Device(device.Udid)), ("apple_device", AppLog.Device(boundUsbUdid)));
        NotifyUsbControlStateChanged();
        var bridge = new UsbTouchBridgeHost(
            _sessions.TryGet(device.Udid, out var muxCapture) && muxCapture.HasSession && !device.IsWireless
                ? control.WiredMuxResume : null) { NativeKeyboardVisible = ShowNativeKeyboard };
        control.WiredBridge = bridge;
        AttachUsbBridgeEvents(control, bridge, device, cancellationToken);
        var lockdownGateHeld = false;
        try
        {
            control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.PreparingDeviceSupport, device.Name, LocalizationService.Get("ControlPreparingSupportFiles"));
            if (_bluetoothControlEnabled && IsBluetoothControlTarget(device.Udid)) await DisableBluetoothControlAsync();
            var bridgePath = GetUsbDirectControlBridgePath();
            // Bind the AirPlay mirror session to exactly one trusted USB
            // device. Never let the bridge choose the first connected phone.
            await _lockdownHandshakeGate.WaitAsync(cancellationToken);
            lockdownGateHeld = true;
            EnsureControlBindingCurrent(control, device, ControlStatusMode.Usb, cancellationToken);
            await bridge.StartAsync(UsbTouchTransport.Usb, boundUsbUdid, bridgePath,
                cancellationToken, CoreDeviceControlPreviewSize(device), allowScreenStream, control.InputMode);
            EnsureControlBindingCurrent(control, device, ControlStatusMode.Usb, cancellationToken);
            if (!bridge.IsReady || !ReferenceEquals(control.WiredBridge, bridge) ||
                !DeviceViewModel.UdidEquals(GetUsbControlBinding(device.Udid), boundUsbUdid))
                throw new InvalidOperationException(LocalizationService.Get("ReverseControlUsbBindingChanged"));
            PrepareReadyControlBridge(device, bridge);
            control.WiredEnabled = true;
            control.Failed = false;
            control.WiredConnected = true;
            control.WiredRecovery.Ready(System.Diagnostics.Stopwatch.GetTimestamp());
            control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.Connecting, device.Name, LocalizationService.Get("ControlConnectingChannel"));
            control.Router.Begin(boundUsbUdid, ReverseControlMode.Usb);
            control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.InitializingServices, device.Name, LocalizationService.Get("ControlInitializingInput"));
            control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.StartingInputRouter, device.Name, LocalizationService.Get("ControlPreparingInput"));
            control.ControlStatus.Ready(ControlStatusMode.Usb, device.Name);
            control.Status = bridge.AuthMode == "direct"
                ? LocalizationService.Get("ReverseControlUsbEnabledDirect")
                : bridge.GateOpen
                ? LocalizationService.Get("ReverseControlUsbEnabled")
                : LocalizationService.Get("ReverseControlUsbConnected");
            AddUiLog(control.Status);
            AddDiagnosticLog(AppLog.Event("usb_control_enabled",
                ("device", AppLog.Device(device.Udid)), ("gate_open", bridge.GateOpen)));
            DiagnosticLogger.ReverseControl("usb", "start_complete",
                ("device", AppLog.Device(device.Udid)), ("gate_open", bridge.GateOpen),
                ("auth_mode", bridge.AuthMode));
            RefreshWiredDisplayMetadata(device);
            _ = PrewarmDuoWiredShortcutsAsync(device, control);
        }
        catch (Exception error)
        {
            try
            {
                await bridge.DisposeAsync();
                if (ReferenceEquals(control.WiredBridge, bridge)) control.WiredBridge = null;
            }
            catch (Exception cleanupError)
            {
                DiagnosticLogger.ReverseControlError("usb", "startup_cleanup_failed",
                    ("error", AppLog.Error(cleanupError)));
            }
            if (cancellationToken.IsCancellationRequested) return;
            CheckControlFailure(control.DeviceUdid, error, bridge.LastErrorCode);
            if (error is BridgeUserActionRequiredException { Code: "developer_mode_revealed" })
            {
                SetDeveloperModeWaiting(control, device?.Name ?? "iPhone");
                return;
            }
            control.ControlStatus.Failed(ControlStatusMode.Usb, device?.Name ?? "iPhone", LocalizationService.Get("ControlStageFailed"), error.Message);
            var message = GetUsbControlFailureMessage(error, bridge);
            control.Failed = true;
            control.Status = LocalizationService.Format("ReverseControlUsbFailedFormat", message);
            ShowDeviceControlError(control, LocalizationService.Get("ReverseControlTransportWired"), message,
                technicalDetails: $"{bridge.LastErrorCode}: {AppLog.Error(error)}");
            control.WiredTarget = null;
            AddDiagnosticLog(AppLog.Event("usb_control_enable_failed",
                ("device", AppLog.Device(device?.Udid)), ("error", AppLog.Error(error)),
                ("bridge_code", bridge.LastErrorCode),
                ("bridge_diagnostic", bridge.LastDiagnostic)));
            DiagnosticLogger.ReverseControlError("usb", "start_failed",
                ("device", AppLog.Device(device?.Udid)), ("error", AppLog.Error(error)),
                ("bridge_code", bridge.LastErrorCode), ("bridge_diagnostic", bridge.LastDiagnostic));
        }
        finally
        {
            if (lockdownGateHeld) _lockdownHandshakeGate.Release();
            control.Starting = false;
            OnPropertyChanged(nameof(UsbControlActionText));
            NotifyUsbControlStateChanged();
        }
    }

    internal static void SetDeveloperModeWaiting(DeviceControlSession control, string deviceName)
    {
        control.Failed = false;
        control.WiredEnabled = control.WiredConnected = false;
        control.WiredTarget = null;
        control.Router.Stop();
        control.Status = LocalizationService.Get("UsbControlDeveloperModeRevealed");
        control.ControlStatus.WaitForDeveloperMode(deviceName, control.Status);
        DiagnosticLogger.ReverseControl("usb", "waiting_for_developer_mode",
            ("device", AppLog.Device(control.DeviceUdid)));
    }

    private async Task<bool> ConfirmReverseControlPrerequisitesAsync(DeviceControlSession control, bool wireless, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        _controlRequests.TryGetValue(control.DeviceUdid, out var request);
        if (!ShowControlConfirmation || request?.Confirmed == true ||
            control.WiredFinalRetryInProgress || control.ControlStatus.QuietAutomaticStartup ||
            AutomationControlStartup.Contains(control.DeviceUdid) ||
            _mirroringControlStartup.Contains(control.DeviceUdid)) return true;
        // Both transports share the bound physical device, even for an AirPlay mirror.
        var app = Application.Current as App;
        var key = string.IsNullOrWhiteSpace(control.AppleUdid) ? null : AppleDeviceIdentity.Key(control.AppleUdid);
        var shown = key is null ? 0 : app?.UpdateSettings.ControlPrerequisiteShows.GetValueOrDefault(key) ?? 0;
        if (shown >= ControlPrerequisiteShowLimit) return true;

        var prompt = control.ControlStatus.RequestPromptAsync(new(
            ControlPromptType.Confirmation,
            LocalizationService.Get(wireless
                ? "ReverseControlPrerequisiteWirelessTitle"
                : "ReverseControlPrerequisiteWiredTitle"),
            LocalizationService.Get(wireless
                ? "ReverseControlPrerequisiteWirelessBody"
                : "ReverseControlPrerequisiteWiredBody"),
            LocalizationService.Get("Continue"),
            LocalizationService.Get("Cancel"),
            IsBlocking: true), cancellationToken);
        // Count a displayed prompt, including Cancel, before waiting for the user.
        if (app is not null && key is not null && !prompt.IsFaulted && !cancellationToken.IsCancellationRequested)
        {
            app.UpdateSettings.ControlPrerequisiteShows[key] = Math.Max(0, shown) + 1;
            _ = app.SaveUpdateSettings();
        }
        var result = await prompt;
        if (result.Action != ControlPromptAction.Primary)
        {
            DiagnosticLogger.ReverseControl(wireless ? "wireless" : "usb",
                "prerequisites_cancelled");
            return false;
        }

        if (request != null) request.Confirmed = true;
        DiagnosticLogger.ReverseControl(wireless ? "wireless" : "usb",
            "prerequisites_acknowledged");
        return true;
    }

    private static string GetUsbDirectControlBridgePath()
    {
        return Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
    }

    private void AttachUsbBridgeEvents(DeviceControlSession control, UsbTouchBridgeHost bridge,
        DeviceViewModel device, CancellationToken cancellationToken)
    {
        bridge.InputAdmission = () => AutomationOwnership.EnterInput(AutomationPhysicalId(control.DeviceUdid));
        var clipboardSync = ClipboardSync;
        bridge.StatusChanged += (_, bridgeEvent) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            if (bridgeEvent.EventName is "ready" or "error" ||
                (bridgeEvent.EventName == "status" && bridgeEvent.Code is "terminated" or "recovery_triggered"))
                clipboardSync.ForgetReads(bridge);
            var clipboardSequence = clipboardSync.CaptureReadEvent(bridge,
                bridgeEvent.EventName, bridgeEvent.ClipboardReadId);
            if (bridgeEvent.EventName is "clipboard_read_started" or "clipboard_read_finished" ||
                (bridgeEvent.EventName == "clipboard_text" && clipboardSequence is null)) return;
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(control.WiredBridge, bridge) || _disposed ||
                    cancellationToken.IsCancellationRequested) return;
                if (bridgeEvent.EventName == "clipboard_text")
                {
                    HandleClipboardTextFromDevice(control.DeviceUdid, bridge, bridgeEvent.Text, clipboardSequence!);
                    return;
                }
                if (bridgeEvent.EventName == "warning" && bridgeEvent.Code == "paste_failed")
                    ShowClipboardPasteFailure(control);
                LogBridgeEvent("usb", bridgeEvent);
                UpdateReverseControlStartupStatus(control,
                    LocalizationService.Get("ReverseControlTransportWired"),
                    ControlStatusMode.Usb, bridgeEvent);
                // The bridge owns HID/RSD recovery while its capture-mux
                // transport survives. Suspend every UI input route until an
                // actual ready event validates the replacement sender.
                if (bridgeEvent.EventName == "status" && bridgeEvent.Code == "recovery_triggered")
                {
                    control.WiredRecovery.Disconnected(System.Diagnostics.Stopwatch.GetTimestamp());
                    control.WiredConnected = false;
                    control.Router.Stop();
                    control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.Recovering,
                        device.Name, LocalizationService.Get("ControlAutoReconnectingChannel"),
                        technical: bridgeEvent.Message);
                    control.Status = LocalizationService.Get("ReverseControlUsbConnecting");
                    NotifyUsbControlStateChanged();
                    return;
                }
                if (bridgeEvent.EventName == "ready" && control.WiredEnabled &&
                    !control.WiredConnected && !control.Stopping && bridge.IsReady)
                {
                    if (!IsControlBindingCurrent(control, device, ControlStatusMode.Usb) ||
                        !DeviceViewModel.UdidEquals(control.AppleUdid, bridge.Udid))
                    {
                        _ = DisableUsbControlAsync(control);
                        return;
                    }
                    PrepareReadyControlBridge(device, bridge);
                    control.WiredConnected = true;
                    control.WiredRecovery.Ready(System.Diagnostics.Stopwatch.GetTimestamp());
                    control.Failed = false;
                    control.Router.Begin(bridge.Udid!, ReverseControlMode.Usb);
                    control.ControlStatus.Ready(ControlStatusMode.Usb, device.Name);
                    control.Status = LocalizationService.Get(bridge.AuthMode == "direct"
                        ? "ReverseControlUsbEnabledDirect" : "ReverseControlUsbEnabled");
                    DiagnosticLogger.ReverseControl("usb", "sender_restored",
                        ("device", AppLog.Device(device.Udid)), ("owner", "existing_bridge"));
                    _ = PrewarmDuoWiredShortcutsAsync(device, control);
                    NotifyUsbControlStateChanged();
                    return;
                }
                // After the bridge's own attempts, try the same full startup as
                // manual Retry once. Retain this capture's mux checkpoint.
                if (bridgeEvent.EventName == "error" && bridgeEvent.Code == "direct_hid_recovery_exhausted")
                {
                    if (!control.Starting && !control.WiredRecoveryInProgress)
                        _ = RetryExhaustedUsbControlAsync(control, bridge, device);
                    return;
                }
                if (bridgeEvent.EventName is not ("error" or "status") ||
                    (bridgeEvent.EventName == "status" && bridgeEvent.Code != "terminated"))
                    return;
                if (control.Stopping || !control.WiredEnabled) return;
                control.WiredConnected = false;
                control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.Recovering,
                    device.Name, LocalizationService.Get("ControlAutoReconnectingChannel"));
                control.Status = LocalizationService.Get("ReverseControlUsbConnecting");
                NotifyUsbControlStateChanged();
                _ = RecoverUsbControlAsync(control);
            }));
        };
    }

    private static string GetUsbControlFailureMessage(Exception error,
        UsbTouchBridgeHost bridge, bool wireless = false)
    {
        // Binding failures raised after an await retain the same actionable
        // guidance as the initial check, rather than a generic bridge error.
        if (error is ControlBindingException) return error.Message;
        var raw = string.IsNullOrWhiteSpace(error.Message)
            ? string.Empty : AppLog.Sanitize(error.Message);
        if (bridge.LastErrorCode == "bridge_runtime_invalid")
            return LocalizationService.Get("UsbControlFailureRuntimeInvalid");
        if (bridge.LastErrorCode is "developer_mode_check_failed" or "developer_mode_check_timeout")
            return LocalizationService.Get("UsbControlFailureDeveloperModeCheck");
        if (bridge.LastErrorCode == "apple_connection_lost")
            return LocalizationService.Get("UsbControlFailureConnectionLost");
        if (bridge.LastErrorCode == "developer_image_service_unavailable")
            return LocalizationService.Get("UsbControlFailureImageServiceUnavailable");
        if (bridge.LastErrorCode == "developer_image_cache_failed")
            return LocalizationService.Get("UsbControlFailureImageCache");
        if (bridge.LastErrorCode == "developer_image_upload_failed")
            return LocalizationService.Get("UsbControlFailureImageUploadFailed");
        if (bridge.LastErrorCode == "developer_image_verification_failed")
            return LocalizationService.Get("UsbControlFailureImageVerification");
        if (bridge.LastErrorCode == "developer_image_tss_unavailable")
            return LocalizationService.Get("UsbControlFailureImageTssUnavailable");
        if (bridge.LastErrorCode == "developer_image_tss_rejected")
            return LocalizationService.Get("UsbControlFailureImageTssRejected");
        if (bridge.LastErrorCode == "device_identity_mismatch")
            return LocalizationService.Get("UsbControlFailureIdentityMismatch");
        if (bridge.LastErrorCode is "bridge_transport_mismatch" or "bridge_invalid_output" or
            "bad_frame" or "bridge_input_overflow" or "userspace_tunnel_unavailable")
            return LocalizationService.Get("UsbControlFailureBridgeProtocol");
        if (bridge.LastErrorCode == "control_service_start_timeout")
            return LocalizationService.Get("UsbControlFailureControlServiceTimeout");
        if (bridge.LastErrorCode == "wired_control_legacy_ios17")
            return LocalizationService.Get("UsbControlLegacyIos17");
        if (bridge.InputMode is ControlInputMode.Direct or ControlInputMode.Indigo &&
            bridge.LastErrorCode is "touch_surface_unavailable" or "wired_control_service_unavailable" or
                "remote_control_service_unavailable" or "direct_hid_unavailable")
            return LocalizationService.Get(bridge.InputMode == ControlInputMode.Direct
                ? "ControlInputDirectUnavailable" : "ControlInputIndigoUnavailable");
        if (bridge.LastErrorCode == "wired_control_service_unavailable")
            return LocalizationService.Get("UsbControlFailureTouchService");
        if (bridge.LastErrorCode == "apple_device_connection_timeout")
            return LocalizationService.Get("UsbControlFailureDeviceConnectionTimeout");
        if (bridge.LastErrorCode == "direct_hid_recovery_exhausted")
            return LocalizationService.Get("UsbControlFailureRecoveryExhausted");
        if (bridge.LastErrorCode is "bridge_exited" or "bridge_output_closed")
            return LocalizationService.Get("UsbControlFailureBridgeExited");
        if (bridge.LastErrorCode == "developer_image_tss_timeout")
            return LocalizationService.Get("UsbControlFailureImageTssTimeout");
        if (bridge.LastErrorCode == "developer_image_service_timeout")
            return LocalizationService.Get("UsbControlFailureImageServiceTimeout");
        if (bridge.LastErrorCode == "developer_image_upload_timeout")
            return LocalizationService.Get("UsbControlFailureImageUploadTimeout");
        if (bridge.LastErrorCode is "developer_image_prepare_timeout" or "developer_image_mount_timeout")
            return LocalizationService.Get("UsbControlFailureImagePrepareTimeout");
        if (bridge.LastErrorCode == "bridge_start_timeout")
            return LocalizationService.Get("UsbControlFailureStartTimeout");
        if (string.Equals(bridge.LastErrorCode, "apple_usbmux_unavailable",
                StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("ConnectionFailedToUsbmuxd", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureAppleUsbmux");
        if (string.Equals(bridge.LastErrorCode, "apple_device_not_trusted",
                StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("NotPaired", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureNotTrusted");
        if (string.Equals(bridge.LastErrorCode, "apple_device_locked",
                StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("PasswordProtected", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("passwordrequired", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureDeviceLocked");
        if (bridge.LastErrorCode == "developer_mode_required")
            return LocalizationService.Get("UsbControlFailureDeveloperMode");
        if (bridge.LastErrorCode is "developer_mode_reveal_failed" or "developer_mode_reveal_timeout")
            return LocalizationService.Get("UsbControlFailureDeveloperModeReveal");
        if (string.Equals(bridge.LastErrorCode, "developer_image_required",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get(wireless ? "WirelessControlFailureImageNeedsUsb" : "UsbControlFailureImageRequired");
        if (bridge.LastErrorCode is "developer_image_download_failed" or
            "developer_image_download_timeout")
            return LocalizationService.Get("UsbControlFailureImageDownload");
        if (string.Equals(bridge.LastErrorCode, "developer_image_download_integrity_failed",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureImageIntegrity");
        if (string.Equals(bridge.LastErrorCode, "developer_image_download_rate_limited",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureImageRateLimited");
        if (string.Equals(bridge.LastErrorCode, "developer_image_download_incompatible",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureImageIncompatible");
        if (bridge.LastErrorCode == "developer_image_tss_failed")
            return LocalizationService.Get("UsbControlFailureImageTss");
        if (string.Equals(bridge.LastErrorCode, "developer_image_remount_failed",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureImageRemount");
        if (bridge.LastErrorCode is "developer_image_bundle_invalid" or "developer_image_mount_failed")
            return LocalizationService.Get("UsbControlFailureImageMount");
        if (string.Equals(bridge.LastErrorCode, "remote_control_unsupported_ios",
                StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("9021", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureUnsupportedIos");
        if (string.Equals(bridge.LastErrorCode, "touch_surface_unavailable",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureTouchSurface");
        if (string.Equals(bridge.LastErrorCode, "wireless_remote_pairing_required",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureWirelessPairingRequired");
        if (string.Equals(bridge.LastErrorCode, "wireless_device_not_discoverable",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureWirelessNotDiscoverable");
        if (string.Equals(bridge.LastErrorCode, "wireless_discovery_unavailable",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureWirelessDiscoveryUnavailable");
        if (string.Equals(bridge.LastErrorCode, "wireless_address_resolution_failed",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureWirelessAddressResolution");
        if (string.Equals(bridge.LastErrorCode, "wireless_remote_pairing_failed",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureWirelessPairingFailed");
        if (bridge.LastErrorCode is "remote_control_gate_unavailable" or
            "remote_control_gate_closed")
            return LocalizationService.Get("UsbControlFailureGateUnavailable");
        if (bridge.LastErrorCode == "remote_control_service_unavailable" ||
            raw.Contains("com.apple.coredevice.hid.universalhidservice",
                StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("no such service", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("no_such_service", StringComparison.OrdinalIgnoreCase) ||
            (bridge.LastErrorCode?.Contains("nosuchservice",
                StringComparison.OrdinalIgnoreCase) ?? false))
            return LocalizationService.Get("UsbControlFailureTouchService");
        if (string.Equals(bridge.LastErrorCode, "apple_device_not_found",
                StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Device not found", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("devicenotfound", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get(wireless
                ? "UsbControlFailureDeviceNotFound"
                : "UsbControlFailureWiredDeviceNotFound");
        if (raw.Contains("socket connection broken", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("muxexception", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(bridge.LastErrorCode, "muxexception",
                StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Get("UsbControlFailureMux");
        if (error is TimeoutException)
            return LocalizationService.Get("UsbControlFailureStartTimeout");
        if (bridge.LastErrorCode is { Length: > 0 and <= 80 } code &&
            code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return LocalizationService.Format("UsbControlFailureUnknownCodeFormat", code);
        if (string.IsNullOrWhiteSpace(raw))
            return LocalizationService.Get("UsbControlFailureNoDetails");
        return LocalizationService.Get("UsbControlFailureUnknown");
    }

    private void UpdateReverseControlStartupStatus(DeviceControlSession control, string transport,
        ControlStatusMode mode, BridgeStatusEventArgs bridgeEvent)
    {
        if (!string.Equals(bridgeEvent.EventName, "status",
                StringComparison.OrdinalIgnoreCase)) return;
        var status = bridgeEvent.Code switch
        {
            "checking_developer_environment" => LocalizationService.Format("ReverseControlCheckingEnvironmentFormat", transport),
            "mounting_developer_image" => LocalizationService.Get("ReverseControlPreparingImage"),
            "testing_developer_image_sources" => LocalizationService.Get("ReverseControlCheckingImageSources"),
            "downloading_developer_image" => LocalizationService.Get("ReverseControlDownloadingImage"),
            "remounting_developer_image" => LocalizationService.Get("ReverseControlRemountingImage"),
            "checking_developer_image_ticket" => LocalizationService.Get("ReverseControlCheckingImageTicket"),
            "personalizing_developer_image" => LocalizationService.Get("ReverseControlPersonalizingImage"),
            "uploading_developer_image" => LocalizationService.Get("ReverseControlUploadingImage"),
            "activating_developer_image" => LocalizationService.Get("ReverseControlActivatingImage"),
            "verifying_developer_image" => LocalizationService.Get("ReverseControlVerifyingImage"),
            "switching_developer_image" => LocalizationService.Get("ReverseControlSwitchingImage"),
            "discovering_wireless_device" => LocalizationService.Get("ReverseControlDiscoveringWireless"),
            "capture_mux_ready" => LocalizationService.Get("ReverseControlCaptureMuxReady"),
            "waiting_for_hid_service" => LocalizationService.Get("ReverseControlWaitingTouchService"),
            "initializing_touch" => LocalizationService.Format("ReverseControlInitializingTouchFormat", transport),
            _ => null,
        };
        if (status is null) return;


        var stage = bridgeEvent.Code switch
        {
            "checking_developer_environment" => ControlStage.CheckingPermissions,
            "mounting_developer_image" or "testing_developer_image_sources" or
                "downloading_developer_image" or "remounting_developer_image" or
                "checking_developer_image_ticket" or "personalizing_developer_image" or
                "uploading_developer_image" or "activating_developer_image" or
                "verifying_developer_image" or "switching_developer_image" => ControlStage.PreparingDeviceSupport,
            "discovering_wireless_device" => ControlStage.Connecting,
            "capture_mux_ready" => ControlStage.Connecting,
            "waiting_for_hid_service" or "initializing_touch" => ControlStage.InitializingServices,
            _ => ControlStage.Connecting,
        };
        var deviceName = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, control.DeviceUdid))?.Name ?? "iPhone";
        control.ControlStatus.Report(mode, stage, deviceName, status, technical: bridgeEvent.Code);

        void Apply()
        {
            if (!control.Starting) return;
            control.Status = status;
            NotifyUsbControlStateChanged();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(Apply);
        else
            Apply();
    }

    private static string FormatReverseControlBridgeError(BridgeStatusEventArgs bridgeEvent) =>
        string.IsNullOrWhiteSpace(bridgeEvent.Message)
            ? (string.IsNullOrWhiteSpace(bridgeEvent.Code) ? LocalizationService.Get("ReverseControlUnknownError") :
                LocalizationService.Format("ReverseControlErrorCodeFormat", bridgeEvent.Code))
            : bridgeEvent.Message!;

    internal void ShowControlOperationError(string transport, string detail, string technicalDetails)
    {
        if (ControlStatus.Current is null)
            ControlStatus.Begin(transport switch
            {
                "蓝牙" or "藍牙" or "Bluetooth" => ControlStatusMode.Bluetooth,
                "无线" or "無線" or "wireless" => ControlStatusMode.Wireless,
                _ => ControlStatusMode.Usb,
            }, SelectedDevice?.Name ?? "iPhone");
        ShowReverseControlError(transport, detail, technicalDetails: technicalDetails);
    }

    private void ShowReverseControlError(string transport, string? detail,
        string titleKey = "ReverseControlStartErrorTitle", string? technicalDetails = null,
        Func<Task>? retryOperation = null, DeviceControlSession? control = null)
    {
        var status = control?.ControlStatus ?? ControlStatus;
        if (status.DeferFailure && titleKey == "ReverseControlStartErrorTitle")
        {
            status.FailCurrent(detail ?? LocalizationService.Get("ControlOperationFailed"), technicalDetails);
            return;
        }
        var target = control?.DeviceUdid ?? SelectedDevice?.Udid;
        if (Interlocked.Exchange(ref _reverseControlErrorPromptInFlight, 1) != 0)
            return;
        void Show()
        {
            try
            {
                // The status window is the single control error surface. The
                // ControlStatusService snapshot has already been marked failed
                // by the caller; keep the technical detail in its diagnostics.
                status.FailCurrent(detail ?? LocalizationService.Get("ControlOperationFailed"), technicalDetails);
                if (!string.IsNullOrWhiteSpace(technicalDetails))
                    status.AddDiagnostic(detail ?? LocalizationService.Get("ControlOperationFailed"), technicalDetails, "Error");
                var mode = status.Current?.Mode ?? ControlStatusMode.Usb;
                Action retry = () =>
                {
                    status.Begin(mode, Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, target))?.Name ?? "iPhone");
                    _ = retryOperation?.Invoke() ?? mode switch
                    {
                        ControlStatusMode.Bluetooth => EnableBluetoothControlAsync(),
                        ControlStatusMode.Wireless => StartWirelessControlAsync(target),
                        _ => StartUsbControlAsync(target),
                    };
                };
                if (ReferenceEquals(status, ControlStatus) && _bluetoothConfigurationOwner is { IsVisible: true } configurationOwner)
                {
                    ReverseControlStatusWindow.Show(configurationOwner, status,
                        cancel: () => _bluetoothConfigurationCancellation?.Cancel());
                    return;
                }
                if (SetupActive || Application.Current?.MainWindow is not { } owner) return;
                ReverseControlStatusWindow.Show(
                    owner,
                    status,
                    cancel: () => _ = CancelReverseControlAsync(mode, target),
                    retry: retry);
            }
            finally
            {
                Volatile.Write(ref _reverseControlErrorPromptInFlight, 0);
            }
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) { Volatile.Write(ref _reverseControlErrorPromptInFlight, 0); return; }
        if (dispatcher.CheckAccess()) Show();
        else dispatcher.BeginInvoke(Show);
    }

    private void ShowClipboardPasteFailure(DeviceControlSession control)
    {
        control.Status = LocalizationService.Get("ClipboardPasteFailed");
        AddUiLog(control.Status);
        NotifyUsbControlStateChanged();
    }

    private static void LogBridgeEvent(string mode, BridgeStatusEventArgs bridgeEvent)
    {
        var isFailure = string.Equals(bridgeEvent.EventName, "error",
            StringComparison.OrdinalIgnoreCase) ||
            string.Equals(bridgeEvent.Code, "terminated", StringComparison.OrdinalIgnoreCase);
        var fields = new (string Key, object? Value)[]
        {
            ("bridge_event", bridgeEvent.EventName),
            ("bridge_code", bridgeEvent.Code),
            ("bridge_message", bridgeEvent.Message),
        };
        if (isFailure)
            DiagnosticLogger.ReverseControlError(mode, "bridge_event", fields);
        else
            DiagnosticLogger.ReverseControl(mode, "bridge_event", fields);
    }

    private Task DisableUsbControlAsync(DeviceControlSession control) =>
        control.StopOperation.RunAsync(_ => DisableUsbControlCoreAsync(control));

    private async Task DisableUsbControlCoreAsync(DeviceControlSession control)
    {
        if (control.Stopping)
        {
            // Recovery can own bridge cleanup without a StopOperation. A capture
            // teardown must join that lifetime before releasing the USB session.
            // Duplicate stops already share StopOperation; never wait on it here.
            await control.WiredOperation.CancelAsync();
            return;
        }
        if (!control.WiredEnabled && (control.WirelessEnabled || control.RequestedWireless))
        {
            await DisableWirelessControlCoreAsync(control);
            return;
        }
        if (!control.WiredEnabled && !control.Starting && control.WiredBridge is null) return;
        control.Stopping = true;
        control.ControlStatus.ResolvePrompt(new(ControlPromptAction.Cancel));
        control.WiredEnabled = false;
        control.WiredConnected = false;
        control.Failed = false;
        control.Router.Stop();
        control.Status = LocalizationService.Get("ReverseControlUsbStopping");
        OnPropertyChanged(nameof(UsbControlActionText));
        NotifyUsbControlStateChanged();
        try
        {
            // Startup/recovery owns its bridge until cancellation and cleanup
            // complete. Never dispose a bridge while StartAsync is using it.
            await control.WiredOperation.CancelAsync();
            await StopDuoWiredShortcutsAsync(control);
            var bridge = control.WiredBridge;
            if (bridge is not null) await bridge.DisposeAsync();
            control.WiredBridge = null;
            control.Status = LocalizationService.Get("ReverseControlUsbOff");
            AddDiagnosticLog(AppLog.Event("usb_control_disabled"));
            DiagnosticLogger.ReverseControl("usb", "stop_complete");
        }
        catch (Exception error)
        {
            control.Failed = true;
            control.Status = LocalizationService.Format("ReverseControlUsbStopFailedFormat", error.Message);
            AddDiagnosticLog(AppLog.Event("usb_control_stop_failed",
                ("error", AppLog.Error(error))));
            DiagnosticLogger.ReverseControlError("usb", "stop_failed",
                ("error", AppLog.Error(error)));
            ShowDeviceControlError(control, LocalizationService.Get("ReverseControlTransportWired"),
                LocalizationService.Get("ReverseControlStopFailureAdvice"),
                "ReverseControlStopErrorTitle", AppLog.Error(error),
                retryOperation: () => DisableUsbControlAsync(control));
        }
        finally
        {
            if (control.WiredBridge is null) control.WiredTarget = null;
            control.Stopping = false;
            OnPropertyChanged(nameof(UsbControlActionText));
            NotifyUsbControlStateChanged();
        }
    }

    // Automatic recovery for transient USB bridge failures (send_failed
    // TimeoutError, momentary USB stall, iOS HID scheduling hiccup). The
    // capture session is owned by the native core and is never touched
    // here, so reconnection does not affect mirroring. Up to 3 attempts
    // with linear backoff, then one complete manual-Retry startup before
    // presenting a terminal error.
    private Task RecoverUsbControlAsync(DeviceControlSession control) => control.WiredOperation.RunAsync(
        async token =>
        {
            control.WiredRecoveryInProgress = true;
            try { await RecoverUsbControlCoreAsync(control, token); }
            finally { control.WiredRecoveryInProgress = false; }
        }, _shutdownCancellation.Token);

    private async Task RecoverUsbControlCoreAsync(DeviceControlSession control, CancellationToken cancellationToken)
    {
        if (_disposed || !control.WiredEnabled || control.Stopping || control.Starting) return;
        control.WiredRecovery.Disconnected(System.Diagnostics.Stopwatch.GetTimestamp());
        var deviceUdid = control.WiredTarget;
        if (string.IsNullOrWhiteSpace(deviceUdid))
            return;
        var device = Devices.FirstOrDefault(d =>
            DeviceViewModel.UdidEquals(d.Udid, deviceUdid));
        var boundUsbUdid = control.AppleUdid;
        if (!ValidateControlBinding(control, device, ControlStatusMode.Usb) || string.IsNullOrWhiteSpace(boundUsbUdid))
        {
            // The failure surface can already offer Retry. Keep both transport
            // entries busy until the old bridge has finished releasing resources.
            control.Stopping = true;
            var abandonedBridge = control.WiredBridge;
            control.WiredBridge = null;
            control.WiredEnabled = control.WiredConnected = false;
            control.WiredTarget = null;
            control.Router.Stop();
            NotifyUsbControlStateChanged();
            try
            {
                await StopDuoWiredShortcutsAsync(control);
                if (abandonedBridge is not null) await abandonedBridge.DisposeAsync();
            }
            catch (Exception error)
            {
                // A failed cleanup still owns resources; manual Retry must
                // retire it before opening a replacement after rebinding.
                control.WiredBridge = abandonedBridge;
                AddDiagnosticLog(AppLog.Event("usb_control_stop_failed",
                    ("error", AppLog.Error(error))));
            }
            finally
            {
                control.Stopping = false;
                NotifyUsbControlStateChanged();
            }
            return;
        }
        var bridgePath = GetUsbDirectControlBridgePath();
        var oldBridge = control.WiredBridge;
        control.WiredBridge = null;
        control.WiredConnected = false;
        control.Router.Stop();
        try { if (oldBridge is not null) await oldBridge.DisposeAsync(); }
        catch (Exception error)
        {
            // Keep ownership if disposal failed. Full Retry must finish this
            // cleanup before any replacement can claim the same interface.
            control.WiredBridge = oldBridge;
            DiagnosticLogger.ReverseControlError("usb", "recovery_cleanup_failed",
                ("device", AppLog.Device(device.Udid)), ("error", AppLog.Error(error)));
            await RetryUsbControlAsManualAsync(control, device, cancellationToken);
            return;
        }

        // One loop owns every retry and its resources. Disable cancels and
        // joins this operation before touching the surviving bridge.
        for (var attempts = 1; attempts <= 3; ++attempts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!control.WiredEnabled || control.Stopping ||
                !DeviceViewModel.UdidEquals(control.WiredTarget, deviceUdid)) return;
            control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.Recovering,
                device.Name, LocalizationService.Format("ControlWiredRetryFormat", attempts));
            control.Status = LocalizationService.Get("ReverseControlUsbConnecting");
            NotifyUsbControlStateChanged();
            AddDiagnosticLog(AppLog.Event("usb_control_recovery_begin",
                ("device", AppLog.Device(deviceUdid)), ("attempt", attempts)));
            DiagnosticLogger.ReverseControl("usb", "recovery_begin",
                ("device", AppLog.Device(deviceUdid)), ("attempt", attempts));
            await Task.Delay(attempts * 1000, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!control.WiredEnabled || control.Stopping ||
                !DeviceViewModel.UdidEquals(control.WiredTarget, deviceUdid)) return;
            if (!ValidateControlBinding(control, device, ControlStatusMode.Usb))
            {
                control.WiredEnabled = control.WiredConnected = false;
                control.WiredTarget = null;
                await StopDuoWiredShortcutsAsync(control);
                NotifyUsbControlStateChanged();
                return;
            }
            var newBridge = new UsbTouchBridgeHost(
                _sessions.TryGet(device.Udid, out var muxCapture) && muxCapture.HasSession && !device.IsWireless
                    ? control.WiredMuxResume : null) { NativeKeyboardVisible = ShowNativeKeyboard };
            control.WiredBridge = newBridge;
            var lockdownGateHeld = false;
            try
            {
                AttachUsbBridgeEvents(control, newBridge, device, cancellationToken);
                await _lockdownHandshakeGate.WaitAsync(cancellationToken);
                lockdownGateHeld = true;
                EnsureControlBindingCurrent(control, device, ControlStatusMode.Usb, cancellationToken);
                await newBridge.StartAsync(UsbTouchTransport.Usb, boundUsbUdid,
                    bridgePath, cancellationToken, CoreDeviceControlPreviewSize(device),
                    allowScreenStream: oldBridge?.AllowsScreenStream == true && UsesCoreDeviceProjection(device.Udid),
                    inputMode: control.InputMode);
                EnsureControlBindingCurrent(control, device, ControlStatusMode.Usb, cancellationToken);
                if (!newBridge.IsReady || !ReferenceEquals(control.WiredBridge, newBridge) ||
                    control.Stopping || !control.WiredEnabled)
                    throw new InvalidOperationException(LocalizationService.Get("ReverseControlUsbDisconnected"));
                PrepareReadyControlBridge(device, newBridge);
                control.WiredConnected = true;
                control.WiredRecovery.Ready(System.Diagnostics.Stopwatch.GetTimestamp());
                control.Router.Begin(boundUsbUdid, ReverseControlMode.Usb);
                control.ControlStatus.Ready(ControlStatusMode.Usb, device.Name);
                control.Status = newBridge.AuthMode == "direct"
                    ? LocalizationService.Get("ReverseControlUsbEnabledDirect")
                    : newBridge.GateOpen
                    ? LocalizationService.Get("ReverseControlUsbEnabled")
                    : LocalizationService.Get("ReverseControlUsbConnected");
                AddUiLog(control.Status);
                AddDiagnosticLog(AppLog.Event("usb_control_recovered",
                    ("device", AppLog.Device(device.Udid)),
                    ("gate_open", newBridge.GateOpen)));
                DiagnosticLogger.ReverseControl("usb", "recovery_complete",
                    ("device", AppLog.Device(device.Udid)),
                    ("gate_open", newBridge.GateOpen));
                RefreshWiredDisplayMetadata(device);
                _ = PrewarmDuoWiredShortcutsAsync(device, control);
                return;
            }
            catch (Exception error)
            {
                var cleanupFailed = false;
                try
                {
                    await newBridge.DisposeAsync();
                    if (ReferenceEquals(control.WiredBridge, newBridge)) control.WiredBridge = null;
                }
                catch (Exception cleanupError)
                {
                    cleanupFailed = true;
                    DiagnosticLogger.ReverseControlError("usb", "recovery_cleanup_failed",
                        ("device", AppLog.Device(device.Udid)), ("error", AppLog.Error(cleanupError)));
                }
                if (cancellationToken.IsCancellationRequested) return;
                CheckControlFailure(control.DeviceUdid, error, newBridge.LastErrorCode);
                control.ControlStatus.Report(ControlStatusMode.Usb, ControlStage.Recovering, device.Name,
                    LocalizationService.Get("ControlAutoReconnectingChannel"), technical: error.Message);
                control.Status = LocalizationService.Format(
                    "ReverseControlUsbFailedFormat", error.Message);
                AddDiagnosticLog(AppLog.Event("usb_control_recovery_failed",
                    ("device", AppLog.Device(device.Udid)),
                    ("error", AppLog.Error(error)),
                    ("attempt", attempts)));
                DiagnosticLogger.ReverseControlError("usb", "recovery_failed",
                    ("device", AppLog.Device(device.Udid)),
                    ("error", AppLog.Error(error)),
                    ("attempt", attempts));
                if (!IsControlBindingCurrent(control, device, ControlStatusMode.Usb))
                {
                    control.WiredEnabled = false;
                    control.Failed = true;
                    control.WiredTarget = null;
                    await StopDuoWiredShortcutsAsync(control);
                    ShowDeviceControlError(control,
                        LocalizationService.Get("ReverseControlTransportWired"),
                        GetUsbControlFailureMessage(error, newBridge),
                        "ReverseControlRecoveryErrorTitle",
                        $"{newBridge.LastErrorCode}: {AppLog.Error(error)}");
                    return;
                }
                if (cleanupFailed) break;
            }
            finally
            {
                if (lockdownGateHeld) _lockdownHandshakeGate.Release();
                NotifyUsbControlStateChanged();
            }
        }
        await RetryUsbControlAsManualAsync(control, device, cancellationToken);
    }

    private void NotifyUsbControlStateChanged()
    {
        NotifyControlInputModeChanged();
        OnPropertyChanged(nameof(SelectedControlCapabilities));
        CheckExplorerMappingConnection();
        NotifyNativeKeyboardStateChanged();
        OnPropertyChanged(nameof(IsUsbControlEnabled));
        OnPropertyChanged(nameof(UsbControlIsInputEnabled));
        OnPropertyChanged(nameof(UsbControlStatus));
        OnPropertyChanged(nameof(UsbControlActionText));
        OnPropertyChanged(nameof(CanToggleUsbControl));
        OnPropertyChanged(nameof(CanStartUsbControl));
        OnPropertyChanged(nameof(CanStartWirelessControl));
        OnPropertyChanged(nameof(CanToggleWiredControl));
        OnPropertyChanged(nameof(CanToggleWirelessControl));
        OnPropertyChanged(nameof(WiredControlActionText));
        OnPropertyChanged(nameof(WirelessControlButtonText));
        OnPropertyChanged(nameof(WirelessControlActionText));
        OnPropertyChanged(nameof(UsbControlTargetUdid));
        OnPropertyChanged(nameof(CanStartBluetoothControl));
        OnPropertyChanged(nameof(CanStopBluetoothControl));
        OnPropertyChanged(nameof(CanToggleBluetoothControl));
        ToggleUsbControlCommand.NotifyCanExecuteChanged();
        StartBluetoothControlCommand.NotifyCanExecuteChanged();
        StopBluetoothControlCommand.NotifyCanExecuteChanged();
        ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
    }

    private void NotifyBluetoothControlStateChanged()
    {
        OnPropertyChanged(nameof(SelectedControlCapabilities));
        OnPropertyChanged(nameof(BluetoothConnectionActionText));
        NotifyBluetoothModeAvailability();
        OnPropertyChanged(nameof(IsBluetoothControlEnabled));
        OnPropertyChanged(nameof(BluetoothControlIsConnected));
        OnPropertyChanged(nameof(BluetoothControlIsInputEnabled));
        OnPropertyChanged(nameof(BluetoothControlTargetUdid));
        OnPropertyChanged(nameof(CanStartBluetoothControl));
        OnPropertyChanged(nameof(CanStopBluetoothControl));
        OnPropertyChanged(nameof(CanToggleBluetoothControl));
        OnPropertyChanged(nameof(CanToggleUsbControl));
        OnPropertyChanged(nameof(CanStartUsbControl));
        OnPropertyChanged(nameof(CanStartWirelessControl));
        OnPropertyChanged(nameof(CanToggleWiredControl));
        OnPropertyChanged(nameof(CanToggleWirelessControl));
        OnPropertyChanged(nameof(BluetoothControlActionText));
        StartBluetoothControlCommand.NotifyCanExecuteChanged();
        StopBluetoothControlCommand.NotifyCanExecuteChanged();
        ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
        ToggleUsbControlCommand?.NotifyCanExecuteChanged();
    }

    private async Task ShowBluetoothWaitingPromptAsync()
    {
        if (!_bluetoothControlEnabled || _bluetoothControlConnected || !_bluetoothControlNoticePending)
            return;
        if (Interlocked.Exchange(ref _bluetoothWaitingPromptInFlight, 1) != 0) return;
        try
        {
            await ControlStatus.RequestPromptAsync(new(
                ControlPromptType.UserActionRequired,
                LocalizationService.Get("BluetoothControlWaitingTitle"),
                LocalizationService.Get("BluetoothControlWaitingBody"),
                LocalizationService.Get("Close"),
                IsBlocking: false,
                TechnicalDetails: LocalizationService.Format(
                    "BluetoothControlWaitingTargetFormat",
                    _bluetoothControl.SuggestedDeviceName ?? Environment.MachineName)),
                _shutdownCancellation.Token);
        }
        finally { Volatile.Write(ref _bluetoothWaitingPromptInFlight, 0); }
    }

    private async Task ShowBluetoothConnectedPromptAsync()
    {
        if (!_bluetoothControlEnabled || !_bluetoothControlConnected || !_bluetoothControlNoticePending)
            return;
        if (Interlocked.Exchange(ref _bluetoothConnectedPromptInFlight, 1) != 0) return;
        try
        {
            var result = await ControlStatus.RequestPromptAsync(new(
                ControlPromptType.Information,
                LocalizationService.Get("BluetoothControlPromptTitle"),
                LocalizationService.Format("BluetoothControlPromptBodyFormat",
                    KeyboardShortcut.FromSettings(
                        (Application.Current as App)?.UpdateSettings ?? new(),
                        BluetoothShortcutAction.BluetoothControl).DisplayText),
                LocalizationService.Get("Continue"),
                IsBlocking: false,
                TechnicalDetails: LocalizationService.Get("BluetoothControlPromptDetail")),
                _shutdownCancellation.Token);
            if (result.Action == ControlPromptAction.Primary || result.Action == ControlPromptAction.Cancel)
                AllowBluetoothControlInput();
            ControlStatus.Ready(ControlStatusMode.Bluetooth,
                Devices.FirstOrDefault(device => DeviceViewModel.UdidEquals(
                    device.Udid, _bluetoothControlDeviceUdid))?.Name ?? "iPhone");
        }
        finally { Volatile.Write(ref _bluetoothConnectedPromptInFlight, 0); }
    }

    internal void BeginBluetoothControlInputAfterStatusCountdown()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            // The fallback countdown runs on a pool thread. WPF windows and
            // their Dispatcher-owned state must be closed and updated on the
            // UI thread; otherwise the transition throws and leaves the
            // dialog visible with input still disabled.
            _ = dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Send,
                new Action(BeginBluetoothControlInputAfterStatusCountdown));
            return;
        }
        if (!_bluetoothControlEnabled || !_bluetoothControlConnected || _bluetoothControlInputPaused ||
            !_bluetoothControlCalibrated || _reverseControlSetupActive)
            return;
        // The model fallback can win the race with the status window's
        // DispatcherTimer. Close the window first so live input never starts
        // while the UI still shows the final countdown second.
        ReverseControlStatusWindow.CloseForService(ControlStatus);
        AllowBluetoothControlInput();
        NotifyBluetoothControlStateChanged();
    }

    private void StartBluetoothInputCountdownFallback()
    {
        _bluetoothInputCountdownCts?.Cancel();
        _bluetoothInputCountdownCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(
            _shutdownCancellation.Token);
        _bluetoothInputCountdownCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
                BeginBluetoothControlInputAfterStatusCountdown();
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(_bluetoothInputCountdownCts, cts))
                {
                    _bluetoothInputCountdownCts = null;
                    cts.Dispose();
                }
            }
        });
    }

    private void AllowBluetoothControlInput()
    {
        if (_bluetoothControlInputEnabled) return;
        _bluetoothControlInputEnabled = true;
        _bluetoothControlNoticePending = false;
        AddDiagnosticLog(AppLog.Event("bluetooth_control_input_enabled",
            ("device", AppLog.Device(_bluetoothControlDeviceUdid)),
            ("connected", _bluetoothControlConnected)));
        OnPropertyChanged(nameof(BluetoothControlIsInputEnabled));
        OnPropertyChanged(nameof(SelectedControlCapabilities));
    }

    private void ResetBluetoothControlInputState()
    {
        Interlocked.Increment(ref _bluetoothControlInputSession);
        Interlocked.Increment(ref _bluetoothControlInputGeneration);
        _bluetoothInputCountdownCts?.Cancel();
        _bluetoothInputCountdownCts?.Dispose();
        _bluetoothInputCountdownCts = null;
        _bluetoothControlInputEnabled = false;
        _bluetoothControlInputPaused = false;
        _bluetoothControlNoticePending = false;
        _pendingAutoBluetooth = null;
        _bluetoothControlDeviceUdid = null;
    }

    internal async Task ToggleBluetoothControlAsync(string? targetDeviceUdid = null,
        Func<bool>? canResume = null)
    {
        var target = targetDeviceUdid ?? SelectedDevice?.Udid ?? _bluetoothControlDeviceUdid;
        var session = Volatile.Read(ref _bluetoothControlInputSession);
        await _bluetoothControlInputGate.WaitAsync();
        try
        {
            // Serialize rapid F9 presses behind the captured session's release.
            // A delayed press must never resume a replacement connection.
            if (session != Volatile.Read(ref _bluetoothControlInputSession) || _disposed ||
                _bluetoothControlStarting || _bluetoothControlStopping) return;
            if (!_bluetoothControlEnabled)
            {
                await EnableBluetoothControlAsync(target);
                return;
            }
            if (!DeviceViewModel.UdidEquals(target, _bluetoothControlDeviceUdid))
            {
                await SwitchBluetoothControlTargetAsync(target);
                return;
            }
            if (_bluetoothControlInputPaused)
            {
                if (canResume?.Invoke() == false)
                {
                    AddDiagnosticLog(AppLog.Event("bluetooth_control_resume_focus_unavailable"));
                    return;
                }
                if (!_bluetoothControlConnected || !_bluetoothControlCalibrated ||
                    _bluetoothControl.HasTransportFailure || target is null ||
                    !_bluetoothControl.ResumeInput(target)) return;
                Interlocked.Increment(ref _bluetoothControlInputGeneration);
                _bluetoothControlInputPaused = false;
                AllowBluetoothControlInput();
                NotifyBluetoothControlStateChanged();
                AddDiagnosticLog(AppLog.Event("bluetooth_control_input_resumed"));
                return;
            }
            // The initial status countdown still owns the first hand-off.
            if (!_bluetoothControlInputEnabled) return;
            Interlocked.Increment(ref _bluetoothControlInputGeneration);
            _bluetoothControlInputPaused = true;
            _bluetoothControlInputEnabled = false;
            // Release local capture immediately, before waiting on WinRT. Keep
            // the GATT connection and binding so resume needs no setup dialog.
            NotifyBluetoothControlStateChanged();
            AddDiagnosticLog(AppLog.Event("bluetooth_control_input_paused"));
            if (!await _bluetoothControl.PauseInputAsync() &&
                session == Volatile.Read(ref _bluetoothControlInputSession))
            {
                AddDiagnosticLog(AppLog.Event("bluetooth_control_pause_release_failed"));
                await DisableBluetoothControlAsync();
            }
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("bluetooth_control_input_toggle_failed",
                ("error", AppLog.Error(error))));
            if (session == Volatile.Read(ref _bluetoothControlInputSession) && _bluetoothControlInputPaused)
                await DisableBluetoothControlAsync();
        }
        finally { _bluetoothControlInputGate.Release(); }
    }

    private Task StopBluetoothControlAsync() => DisableBluetoothControlAsync();

    public Task RefreshAsync(bool forceDeviceEnumeration = false) =>
        RefreshDevicesAsync(forceDeviceEnumeration, startReceivers: true);

    internal Task RefreshCompactDeviceAsync() =>
        RefreshDevicesAsync(forceDeviceEnumeration: true, startReceivers: false);

    private async Task RefreshDevicesAsync(bool forceDeviceEnumeration, bool startReceivers)
    {
        if (_disposed || SetupActive) return;
        RefreshUsbHealth();
        var usbChange = UsbChanges.DueRevision;
        if (!_sessions.AnySession)
            Interlocked.Exchange(ref _activeSessionStatusPolls, 0);
        // Device enumeration opens the USB/usbmux stack and takes roughly
        // 250-300ms on a live wired session. Running it on the two-second UI
        // timer produces the periodic preview hitch users perceive while
        // moving the mouse. A live session already owns a stable handle, so
        // poll only its status until a USB change or an explicit refresh.
        if (!forceDeviceEnumeration && _sessions.AnySession)
        {
            var wirelessDisconnected = await RefreshActiveSessionStatusAsync().ConfigureAwait(true);
            var poll = Interlocked.Increment(ref _activeSessionStatusPolls);
            if (usbChange == 0 && poll % 5 != 0 && !wirelessDisconnected)
            {
                if (!await PollBackgroundSessionErrorsAsync().ConfigureAwait(true)) return;
            }
            // Reconcile a confirmed wireless disconnect on this tick. The
            // periodic inventory pass still discovers new senders without
            // reopening USB on every status poll.
        }
        if (forceDeviceEnumeration && Interlocked.Exchange(ref _manualRefreshPending, 1) != 0)
            return;

        var refreshId = Interlocked.Increment(ref _refreshSequence);
        var refreshElapsed = Stopwatch.StartNew();
        var trigger = forceDeviceEnumeration ? "manual" : "timer";
        string[] wifiSyncTargets = [];
        if (forceDeviceEnumeration)
            AddDiagnosticLog(AppLog.Event("device_refresh_begin",
                ("id", refreshId), ("trigger", trigger),
                ("sessions", _sessions.Values.Count(state => state.HasSession))));
        var gateHeld = false;
        try
        {
            if (forceDeviceEnumeration)
            {
                // Do not silently discard a real button click just because the
                // two-second status timer currently owns the gate.
                await _coreGate.WaitAsync();
                gateHeld = true;
            }
            else
            {
                if (IsBusy || !await _coreGate.WaitAsync(0)) return;
                gateHeld = true;
            }
            if (_disposed) return;

            if (startReceivers)
            {
                var receiverStart = await _wireless.EnsureStartedAsync();
                if (receiverStart.IsNewError && receiverStart.Error is not null)
                    AddUiLog(receiverStart.Error);
                RefreshWirelessStatus();
                await _mediaCast.EnsureStartedAsync();
                RefreshMediaCastStatus();
            }
            NativeEnvironmentInfo? environment = null;
            var wiredStates = _sessions.Values.Where(state =>
                    !DeviceViewModel.IsWirelessUdid(state.Udid))
                .ToArray();
            var managedUsbTransition = wiredStates.Any(state =>
                state.IsStarting || state.IsStopping);
            CaptureState[] nativeWiredStates = [];
            if (!managedUsbTransition)
            {
                try
                {
                    nativeWiredStates = await Task.Run(() => wiredStates
                        .Where(state => state.HasSession)
                        .Select(state => state.Handle)
                        .OfType<NativeSessionHandle>()
                        .Where(h => !h.IsInvalid)
                        .Select(h => _core.GetDeviceSessionStatus(h).State)
                        .ToArray());
                }
                catch (Exception error)
                {
                    // A handle can be revoked by an independent preview while
                    // this poll starts. Treat that race as a transition and
                    // retain the last wired inventory for this pass.
                    managedUsbTransition = true;
                    DiagnosticLogger.ExceptionOnce(
                        "device-refresh-transition-status", "devices",
                        "device_refresh_transition_status_failed", error);
                }
            }

            var enumerateWired = UsbDeviceRefreshPolicy.ShouldEnumerateWiredDevices(
                managedUsbTransition, nativeWiredStates);
            // A live wired session already owns a stable native handle. The
            // periodic inventory pass still reconciles wireless devices, but
            // must not reopen usbmux and introduce a visible preview hitch.
            if (!forceDeviceEnumeration && usbChange == 0 && !_usbRestoreRecovery.HasBlockedDevices &&
                wiredStates.Any(state => state.HasSession))
                enumerateWired = false;
            var refreshWiredMetadata = UsbDeviceRefreshPolicy.ShouldRefreshMetadata(
                forceDeviceEnumeration || usbChange != 0 || _usbRestoreRecovery.HasBlockedDevices,
                wiredStates.Any(state => state.HasSession));
            var wirelessDevices = await Task.Run(_core.GetWirelessDevices);
            if (enumerateWired)
            {
                try
                {
                    if (_sessions.AnySession)
                    {
                        _lastUsbDevices = await Task.Run(() =>
                            _core.GetDevices(refreshWiredMetadata));
                    }
                    else
                    {
                        var result = await Task.Run(() =>
                            (_core.GetEnvironment(),
                                _core.GetDevices(refreshWiredMetadata)));
                        environment = result.Item1;
                        _lastUsbDevices = result.Item2;
                    }
                }
                catch (UsbDeviceRefreshDeferredException error)
                {
                    enumerateWired = false;
                    AddDiagnosticLog(AppLog.Event("device_refresh_deferred",
                        ("id", refreshId), ("trigger", trigger),
                        ("reason", "native_usb_transition"),
                        ("cached_wired", _lastUsbDevices.Count),
                        ("message", error.Message)));
                }
            }
            if (!enumerateWired && forceDeviceEnumeration)
            {
                AddDiagnosticLog(AppLog.Event("device_refresh_deferred",
                    ("id", refreshId), ("trigger", trigger),
                    ("reason", "capture_usb_transition"),
                    ("cached_wired", _lastUsbDevices.Count)));
            }

            if (environment is { } currentEnvironment)
            {
                _lastEnvironment = currentEnvironment;
                UpdateEnvironmentStatus(currentEnvironment);
            }

            if (enumerateWired)
            {
                var wiredSnapshot = _lastUsbDevices;
                UsbChanges.Complete(usbChange, wiredSnapshot);
                _usbAutoMirroring.UpdateConnectedDevices(wiredSnapshot
                    .Where(device => device.UsbConnected != 0 && !string.IsNullOrWhiteSpace(device.Udid))
                    .Select(device => device.Udid));
                _capturePreparationRequired = await Task.Run(() => wiredSnapshot
                    .Where(device => device.State == ConnectionState.Ready &&
                        !string.IsNullOrWhiteSpace(device.Udid) &&
                        !wiredStates.Any(state => state.HasSession &&
                            DeviceViewModel.UdidEquals(state.Udid, device.Udid)) &&
                        !_filterDriver.Inspect(device.Udid).CanStartCapture)
                    .Select(device => device.Udid)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
                wifiSyncTargets = _wifiSyncInsertionTracker.Observe(_lastUsbDevices
                    .Where(device => device.UsbConnected != 0 &&
                        device.State != ConnectionState.UsbPresentNoMux)
                    .Select(device => new WiredDeviceTrustState(
                        device.Udid ?? string.Empty,
                        device.DeviceId,
                        device.PairRecordPresent != 0,
                        device.LockdownAccessible != 0)))
                    .ToArray();
            }

            var devices = _lastUsbDevices.Concat(wirelessDevices)
                .Where(device => !string.IsNullOrWhiteSpace(device.Udid))
                .Select(device => DeviceViewModel.FromInventory(device,
                    _capturePreparationRequired.Contains(device.Udid)))
                .GroupBy(device => device.Udid, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            if (Application.Current is not App { IsUiPreviewMode: true })
            {
                var excluded = _lastUsbDevices.Select(device => device.Udid)
                    .Concat(_deviceControls.Values.Where(control => control.Enabled || control.Starting || control.Stopping)
                        .Select(control => control.AppleUdid ?? ""))
                    .Concat(_sessions.Values.Where(session => session.HasSession || session.IsStarting || session.IsStopping)
                        .Select(session => ResolveAppleUdid(session.Udid) ?? session.Udid)
                        .Where(udid => !DeviceViewModel.IsWirelessUdid(udid) && !DeviceViewModel.IsMediaCastUdid(udid)));
                foreach (var online in _pairedDeviceDiscovery.SnapshotAndRefresh(excluded, _shutdownCancellation.Token))
                    if (!devices.Any(device => PairedDeviceDiscovery.Key(device.Udid) == PairedDeviceDiscovery.Key(online.Udid)))
                        devices.Add(DeviceViewModel.FromPairedNetwork(online,
                            _reverseBindings.FindByIdentity(DeviceIdentityType.Wired, online.Udid)));
                // An active management/control connection is already a live
                // presence check. Keep its card while excluding that phone
                // from competing background pair-verification connections.
                foreach (var known in Devices.Where(device => device.IsPairedNetwork))
                    if (!devices.Any(device => DeviceViewModel.UdidEquals(device.Udid, known.Udid)) &&
                        FindControl(known.Udid) is { } control &&
                        (control.Starting || control.Stopping || control.WirelessEnabled && control.WirelessConnected))
                        devices.Add(known);
            }
            foreach (var known in Devices.Where(device => device.IsWireless).ToArray())
            {
                var present = devices.Any(device => DeviceViewModel.UdidEquals(
                    device.Udid, known.Udid));
                if (present)
                {
                    _wirelessMissingRefreshes.Remove(known.Udid);
                    continue;
                }
                if (_sessions.Get(known.Udid) is { ExternalCapture: CoreDeviceCaptureFeed })
                {
                    devices.Add(known);
                    continue;
                }
                // A confirmed native disconnect is terminal for this capture.
                // Discovery grace only covers an incomplete inventory snapshot.
                if (await IsWirelessSessionDisconnectedAsync(known.Udid))
                {
                    _wirelessMissingRefreshes.Remove(known.Udid);
                    continue;
                }
                var misses = _wirelessMissingRefreshes.TryGetValue(known.Udid,
                    out var count) ? count + 1 : 1;
                if (misses > WirelessDiscoveryGraceRefreshes)
                {
                    _wirelessMissingRefreshes.Remove(known.Udid);
                    continue;
                }
                _wirelessMissingRefreshes[known.Udid] = misses;
                devices.Add(known);
                AddDiagnosticLog(AppLog.Event("wireless_device_discovery_grace",
                    ("device", AppLog.Device(known.Udid)), ("misses", misses)));
            }
            ObserveUsbRestoreRecovery(enumerateWired, refreshWiredMetadata);
            var currentWirelessDeviceIds = devices
                .Where(device => device.IsWireless)
                .Select(device => device.Udid)
                .ToArray();
            var newlyConnectedWirelessUdid = StableDeviceSelection.FindNewlyConnected(
                _knownWirelessDeviceIds, currentWirelessDeviceIds);
            RefreshWirelessStatus();
            await SyncWirelessSessionsLockedAsync(devices.Where(device => device.IsWireless));
            _knownWirelessDeviceIds.Clear();
            _knownWirelessDeviceIds.UnionWith(currentWirelessDeviceIds);
            var captureActive = _sessions.AnySession;
            // Device discovery runs off the UI thread and can overlap a real
            // user click. A selection captured before that await is stale and
            // used to snap the highlight back to the old phone when the poll
            // completes. Read the current UDID only when applying the result.
            var currentSelectionUdid = SelectedDevice?.Udid;
            ReconcileDevices(devices, currentSelectionUdid, captureActive,
                newlyConnectedWirelessUdid);
            await RefreshActiveSessionStatusAsync();
            await PollBackgroundSessionErrorsAsync(coreGateHeld: true);

            var wiredCount = devices.Count(device => !device.IsWireless && !device.IsPairedNetwork);
            var wirelessCount = devices.Count - wiredCount;
            var inventorySignature = string.Join('|',
                devices.OrderBy(device => device.Udid, StringComparer.OrdinalIgnoreCase)
                    .Select(device => AppLog.Device(device.Udid)));
            var inventoryChanged = !string.Equals(_lastInventorySignature,
                inventorySignature, StringComparison.Ordinal);
            _lastInventorySignature = inventorySignature;
            _lastRefreshError = null;
            if (forceDeviceEnumeration || inventoryChanged)
                AddDiagnosticLog(AppLog.Event("device_refresh_complete",
                    ("id", refreshId), ("trigger", trigger),
                    ("elapsed_ms", refreshElapsed.ElapsedMilliseconds),
                    ("changed", inventoryChanged), ("discovered", devices.Count),
                    ("wired", wiredCount), ("wireless", wirelessCount),
                    ("visible", DeviceCards.Count),
                    ("selected", AppLog.Device(SelectedDevice?.Udid)),
                    ("active", AppLog.Device(_activeCaptureUdid)),
                    ("new_wireless", AppLog.Device(newlyConnectedWirelessUdid))));
            if (forceDeviceEnumeration)
                AddUiLog(AppLog.Event("device refresh",
                    ("discovered", devices.Count), ("visible", DeviceCards.Count),
                    ("selected", AppLog.Device(SelectedDevice?.Udid)),
                    ("active", AppLog.Device(_activeCaptureUdid))));
        }
        catch (Exception error)
        {
            // Preserve a previously verified USB environment when a later
            // wireless/session poll fails transiently. Only the initial probe
            // can legitimately classify the whole native core as unavailable.
            if (_lastEnvironment is null)
            {
                EnvironmentStatus = LocalizationService.Format("CoreLoadFailedFormat", error.Message);
                DriverState = LocalizationService.Get("Unavailable");
            }
            var failure = AppLog.Error(error);
            if (forceDeviceEnumeration || !string.Equals(_lastRefreshError,
                    failure, StringComparison.Ordinal))
                AddDiagnosticLog(AppLog.Event("device_refresh_failed",
                    ("id", refreshId), ("trigger", trigger),
                    ("elapsed_ms", refreshElapsed.ElapsedMilliseconds),
                    ("error", failure)));
            _lastRefreshError = failure;
            if (forceDeviceEnumeration)
                AddUiLog(LocalizationService.Format("DeviceRefreshFailedFormat", AppLog.Error(error.Message)));
        }
        finally
        {
            if (gateHeld) _coreGate.Release();
            if (forceDeviceEnumeration) Interlocked.Exchange(ref _manualRefreshPending, 0);
        }
        await EnableWifiSyncForDetectedDevicesAsync(wifiSyncTargets);
        await TryStartAutomaticUsbMirroringAsync();
        RefreshUsbHealth();
    }

    private async Task EnableWifiSyncForDetectedDevicesAsync(IEnumerable<string> udids)
    {
        var bridgePath = Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
        if (!File.Exists(bridgePath)) return;
        foreach (var udid in udids)
        {
            if (_disposed || string.IsNullOrWhiteSpace(udid)) return;
            // Enabling Wi-Fi sync uses the same Lockdown/device plumbing as a
            // wired QuickTime start. Serialize it with capture lifecycle work,
            // and never reconfigure a device that is already starting or live.
            var coreGateHeld = false;
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = bridgePath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("--enable-wifi-sync");
            process.StartInfo.ArgumentList.Add("--udid");
            process.StartInfo.ArgumentList.Add(udid);
            var lockdownGateHeld = false;
            try
            {
                await _coreGate.WaitAsync(_shutdownCancellation.Token);
                coreGateHeld = true;
                if (_disposed || _sessions.Values.Any(state =>
                        AppleDeviceIdentity.Matches(state.Udid, udid) &&
                        (state.IsStarting || state.HasSession)))
                    continue;
                await _lockdownHandshakeGate.WaitAsync(_shutdownCancellation.Token);
                lockdownGateHeld = true;
                if (!process.Start())
                {
                    AddDiagnosticLog(AppLog.Event("wifi_sync_auto_enable_failed",
                        ("device", AppLog.Device(udid)),
                        ("reason", "process_start_failed")));
                    continue;
                }
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                    _shutdownCancellation.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await process.WaitForExitAsync(timeout.Token);
                var output = await stdout;
                var error = await stderr;
                if (process.ExitCode == 0)
                {
                    AddDiagnosticLog(AppLog.Event("wifi_sync_auto_enabled",
                        ("device", AppLog.Device(udid))));
                }
                else
                {
                    AddDiagnosticLog(AppLog.Event("wifi_sync_auto_enable_failed",
                        ("device", AppLog.Device(udid)),
                        ("exit_code", process.ExitCode),
                        ("diagnostic", AppLog.Sanitize(string.IsNullOrWhiteSpace(error)
                            ? output : error))));
                }
            }
            catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                AddDiagnosticLog(AppLog.Event("wifi_sync_auto_enable_failed",
                    ("device", AppLog.Device(udid)), ("error", AppLog.Error(error))));
            }
            finally
            {
                CleanupWifiSyncHelper(process, lockdownGateHeld ? _lockdownHandshakeGate : null,
                    coreGateHeld ? _coreGate : null);
            }
        }
    }

    internal static void CleanupWifiSyncHelper(Process process,
        SemaphoreSlim? lockdownGate, SemaphoreSlim? coreGate)
    {
        try
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { /* The child may never have started. */ }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("wifi-sync-helper-cleanup", "wifi_sync",
                    "kill_bridge_failed", error);
            }
        }
        finally
        {
            try { lockdownGate?.Release(); }
            finally { coreGate?.Release(); }
        }
    }

    private async Task<bool> RefreshActiveSessionStatusAsync()
    {
        if (_disposed || IsMediaCastSelected) return false;
        // Snapshot on the dispatcher: the worker must not select a different
        // device, or apply an old result to a restarted session on this device.
        var device = SelectedDevice;
        var state = CurrentDeviceSession;
        var handle = IsSessionPresentable(state) ? state!.Handle : null;
        var panelAtPoll = state?.SourceGeometryRevision ?? 0;
        NativeCaptureStatus status;
        try
        {
            status = await Task.Run(() => handle is null
                ? new NativeCaptureStatus
                {
                    StructSize = (uint)Marshal.SizeOf<NativeCaptureStatus>(),
                    State = CaptureState.Idle,
                    Message = string.Empty,
                }
                : _captureStatusReader(handle)).ConfigureAwait(true);
        }
        catch (Exception error)
        {
            DiagnosticLogger.ExceptionOnce("active-session-status-refresh",
                "capture", "active_session_status_refresh_failed", error);
            return false;
        }
        if (_disposed || IsMediaCastSelected || !ReferenceEquals(SelectedDevice, device) ||
            !ReferenceEquals(CurrentDeviceSession, state) ||
            !ReferenceEquals(IsSessionPresentable(state) ? state!.Handle : null, handle)) return false;
        if (state is not null) KeepNewerPanel(state, panelAtPoll, ref status);
        ApplyCaptureStatus(status);
        return device?.IsWireless == true && status.State == CaptureState.Stopped;
    }

    private async Task<bool> IsWirelessSessionDisconnectedAsync(string udid)
    {
        if (!_sessions.TryGet(udid, out var session) ||
            session.Handle is not { IsInvalid: false, IsClosed: false } handle) return false;
        try { return (await Task.Run(() => _captureStatusReader(handle))).State == CaptureState.Stopped; }
        catch (InvalidOperationException)
        {
            // The independent window may already have released this session.
            return handle.IsClosed || session.Handle != handle;
        }
    }

    private async Task SyncWirelessSessionsLockedAsync(IEnumerable<DeviceViewModel> connected)
    {
        var wireless = connected.ToList();
        var connectedIds = wireless.Select(device => device.Udid)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _sessions.Entries.Where(pair =>
                     DeviceViewModel.IsWirelessUdid(pair.Key) &&
                     !connectedIds.Contains(pair.Key)).ToArray())
        {
            InvalidateImageSettingsWindow(pair.Key);
            AddDiagnosticLog(AppLog.Event("wireless_device_removed",
                ("device", AppLog.Device(pair.Key)),
                ("had_session", pair.Value.HasSession),
                ("handle", AppLog.Handle(pair.Value.Handle?.RawHandle ?? 0))));
            if (pair.Value.HasSession)
            {
                await StopMediaOutputForSessionAsync(pair.Key, preserveVirtualCamera: true);
                await _sessions.StopAndDestroyAsync(pair.Value);
            }
            _sessions.Remove(pair.Key);
            _sessions.SetWirelessPaused(pair.Key, false);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, pair.Key))
            {
                NativeCore.SelectPreviewSession(null);
                NotifyCaptureSessionChanged();
                _activeCaptureUdid = null;
                IsCapturing = false;
                ResetPreviewState();
            }
        }

        foreach (var device in wireless)
        {
            if (_sessions.IsWirelessPaused(device.Udid)) continue;
            if (_sessions.TryGet(device.Udid, out var existing) &&
                existing.HasSession) continue;
            var playAudio = !_sessions.Entries.Any(pair =>
                DeviceViewModel.IsWirelessUdid(pair.Key) && pair.Value.HasSession &&
                pair.Value.PlayAudio);
            var state = existing ?? CreateWirelessDeviceState(device, playAudio);
            _sessions.Set(state);
            AddDiagnosticLog(AppLog.Event("wireless_session_create_begin",
                ("device", AppLog.Device(device.Udid)),
                ("fps", state.FrameRate), ("audio", state.PlayAudio)));
            var startSettings = CaptureSessionStartSettings(state);
            var result = await Task.Run(() => CreateSession(device, startSettings));
            _sessions.SetHandle(state, result.Success ? result.Handle : null);
            if (result.Success) state.MarkVideoSettingsApplied(
                startSettings.RenderWidth, startSettings.RenderHeight,
                startSettings.FrameRate, startSettings.DecoderPreference,
                startSettings.Brightness, startSettings.Contrast,
                startSettings.Saturation, startSettings.Gamma);
            AddDiagnosticLog(AppLog.Event("wireless_session_create_end",
                ("device", AppLog.Device(device.Udid)),
                ("success", result.Success),
                ("handle", AppLog.Handle(result.Handle?.RawHandle ?? 0)),
                ("message", result.Message)));
            if (!result.Success) AddUiLog(LocalizationService.Format(
                "StartFailedFormat", result.Message));
        }
    }

    private async Task RestartWirelessReceiverAsync()
    {
        if (_disposed || IsBusy) return;
        var profile = WirelessProfileDraft;
        var backend = _selectedWirelessReceiverBackend;
        var backendOption = WirelessReceiverConfiguration.GetBackendOption(backend);
        var draftName = WirelessReceiverName;
        var sanitized = WirelessReceiverConfiguration.SanitizeReceiverName(draftName);
        var raopPort = _wireless.RaopPort;
        _wirelessRaopUnavailablePort = null;
        OnPropertyChanged(nameof(WirelessRaopPortValidation));
        OnPropertyChanged(nameof(WirelessRaopPortValidationVisibility));
        if (backend == WirelessReceiverBackend.Original && !TryGetWirelessRaopPort(out raopPort))
        {
            return;
        }
        if (backend == WirelessReceiverBackend.Original &&
            (!_wireless.Running || raopPort != _wireless.AppliedRaopPort || _wireless.AppliedBackend != backend) &&
            WirelessReceiverConfiguration.CheckRaopPortAvailability(raopPort) is { } portError)
        {
            _wirelessRaopUnavailablePort = raopPort;
            OnPropertyChanged(nameof(WirelessRaopPortValidation));
            OnPropertyChanged(nameof(WirelessRaopPortValidationVisibility));
            AddUiLog(portError);
            return;
        }
        var operation = Stopwatch.StartNew();
        if (backend == WirelessReceiverBackend.UxPlay && !_wireless.IsBackendAvailable(backend))
        {
            IsBusy = true;
            try
            {
                var window = new ComponentDownloadWindow { Owner = Application.Current?.MainWindow };
                if (window.ShowDialog() != true || _disposed) return;
            }
            finally { IsBusy = false; }
        }
        if (!_wireless.IsBackendAvailable(backend))
        {
            var unavailable = LocalizationService.Format(
                "WirelessBackendUnavailableFormat", backendOption.Label);
            WirelessStatus = unavailable;
            WirelessStatusTone = IPhoneMirror.UI.Controls.StatusTone.Error;
            AddDiagnosticLog(AppLog.Event("wireless_settings_backend_unavailable",
                ("backend", backend.ToString()), ("error", unavailable)));
            AddUiLog(unavailable);
            AppPromptWindow.Inform(LocalizationService.Get("WirelessSettingsTitle"),
                unavailable);
            return;
        }
        var connectedCount = Devices.Count(device => device.IsWireless);
        AddDiagnosticLog(AppLog.Event("wireless_settings_begin",
            ("receiver_name_length", sanitized.Length),
            ("backend", backend.ToString()), ("profile", profile.Label),
            ("connected", connectedCount)));
        var changes = new List<string>();
        if (backend != _wireless.Backend)
            changes.Add(LocalizationService.Format("WirelessBackendChangeFormat",
                WirelessReceiverConfiguration.GetBackendOption(_wireless.Backend).Label,
                backendOption.Label));
        if (!string.Equals(sanitized, _wireless.ReceiverName, StringComparison.Ordinal))
            changes.Add(LocalizationService.Format("WirelessNameChangeFormat",
                _wireless.ReceiverName, sanitized));
        if (!profile.Matches(_wireless.ConfiguredProfile))
            changes.Add(LocalizationService.Format("WirelessResolutionChangeFormat",
                _wireless.ConfiguredProfile.Label, profile.Label));
        if (backend == WirelessReceiverBackend.Original && raopPort != _wireless.RaopPort)
            changes.Add(LocalizationService.Format("WirelessRaopPortChangeFormat", _wireless.RaopPort, raopPort));
        if (changes.Count == 0 && (!_wireless.Running || !_wireless.Ready))
            changes.Add(LocalizationService.Get("WirelessReceiverRetry"));
        if (changes.Count == 0)
        {
            // The running receiver may already match after an earlier failed
            // disk write. Applying again must retry persistence as well.
            if (!PersistWirelessReceiverSettings(backend, profile, sanitized)) return;
            WirelessReceiverName = sanitized;
            RefreshWirelessStatus();
            AddDiagnosticLog(AppLog.Event("wireless_settings_unchanged"));
            AppPromptWindow.Inform(LocalizationService.Get("WirelessSettingsTitle"),
                LocalizationService.Get("WirelessSettingsUnchanged"));
            return;
        }
        var impact = connectedCount > 0
            ? LocalizationService.Format("WirelessSettingsConnectedImpactFormat", connectedCount)
            : LocalizationService.Get("WirelessSettingsReadyImpact");
        var body = LocalizationService.Format("WirelessSettingsConfirmFormat",
            LocalizationService.Join(Environment.NewLine, changes), impact, sanitized);
        if (!AppPromptWindow.Confirm(LocalizationService.Get("WirelessSettingsTitle"), body))
        {
            AddDiagnosticLog(AppLog.Event("wireless_settings_cancelled"));
            return;
        }
        IsBusy = true;
        var gateHeld = false;
        try
        {
            await _coreGate.WaitAsync();
            gateHeld = true;
            if (_disposed) return;
            WirelessStatus = LocalizationService.Get("WirelessStarting");
            WirelessStatusTone = IPhoneMirror.UI.Controls.StatusTone.Info;
            IsWirelessReceiverStarting = true;
            var started = await _wireless.ApplyAndWaitAsync(sanitized, profile, backend,
                raopPort, _shutdownCancellation.Token, () => PrepareWirelessRestartAsync(backend),
                () => PersistWirelessReceiverSettings(backend, profile, sanitized));
            RefreshWirelessStatus();
            if (started.Started)
            {
                if (WirelessReceiverName == draftName) WirelessReceiverName = sanitized;
                RefreshMediaCastStatus();
                AddUiLog(WirelessStatus);
                AddDiagnosticLog(AppLog.Event("wireless_settings_complete",
                    ("success", true), ("saved", true), ("backend", backend.ToString()),
                    ("profile", profile.Label),
                    ("elapsed_ms", operation.ElapsedMilliseconds)));
            }
            else
            {
                var message = started.Error ?? LocalizationService.Get("SetupAirPlayFailed");
                AddDiagnosticLog(AppLog.Event("wireless_settings_failed",
                    ("success", false), ("elapsed_ms", operation.ElapsedMilliseconds),
                    ("error", message)));
                AddUiLog(message);
                AppPromptWindow.Inform(LocalizationService.Get("WirelessSettingsTitle"), message);
            }
        }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            IsWirelessReceiverStarting = false;
            WirelessStatus = LocalizationService.Format("StartFailedFormat", error.Message);
            WirelessStatusTone = IPhoneMirror.UI.Controls.StatusTone.Error;
            AddDiagnosticLog(AppLog.Event("wireless_settings_failed",
                ("success", false), ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error", AppLog.Error(error))));
            AddUiLog(WirelessStatus);
        }
        finally
        {
            if (gateHeld) _coreGate.Release();
            IsBusy = false;
        }
        await RefreshAsync(forceDeviceEnumeration: true);
    }

    private async Task PrepareWirelessRestartAsync(WirelessReceiverBackend backend)
    {
        await SyncWirelessSessionsLockedAsync([]);
        if (!WirelessReceiverConfiguration.SupportsMediaCast(backend))
            await _mediaCast.StopAsync();
    }

    private bool _wirelessSettingsSaveFailed;
    private bool PersistWirelessReceiverSettings(WirelessReceiverBackend backend,
        WirelessDisplayProfile profile, string receiverName)
    {
        if (Application.Current is not App app) return false;
        var previousBackend = app.UpdateSettings.WirelessReceiverBackend;
        var previousProfile = app.UpdateSettings.WirelessDisplayProfileId;
        var previousRate = app.UpdateSettings.WirelessFrameRate;
        var previousName = app.UpdateSettings.WirelessReceiverName;
        var previousPort = app.UpdateSettings.WirelessRaopPort;
        app.UpdateSettings.WirelessReceiverBackend = backend;
        app.UpdateSettings.WirelessDisplayProfileId = profile.Id;
        app.UpdateSettings.WirelessFrameRate = (int)profile.FrameRate;
        app.UpdateSettings.WirelessReceiverName = receiverName;
        app.UpdateSettings.WirelessRaopPort = _wireless.RaopPort;
        if (app.SaveUpdateSettings())
        {
            _wirelessSettingsSaveFailed = false;
            return true;
        }
        app.UpdateSettings.WirelessReceiverBackend = previousBackend;
        app.UpdateSettings.WirelessDisplayProfileId = previousProfile;
        app.UpdateSettings.WirelessFrameRate = previousRate;
        app.UpdateSettings.WirelessReceiverName = previousName;
        app.UpdateSettings.WirelessRaopPort = previousPort;
        _wirelessSettingsSaveFailed = true;
        RefreshWirelessStatus();
        AddDiagnosticLog(AppLog.Event("wireless_backend_save_failed",
            ("backend", backend.ToString()), ("profile", profile.Id)));
        AddUiLog(LocalizationService.Get("WirelessBackendSettingsSaveFailed"));
        return false;
    }

    private void ReconcileDevices(
        IReadOnlyList<DeviceViewModel> discovered,
        string? previousSelectionUdid,
        bool captureActive,
        string? newlyConnectedWirelessUdid)
    {
        var desired = discovered.ToList();
        if (_isMediaCasting && _mediaCastDevice is not null)
            desired.Insert(0, _mediaCastDevice);

        // The actively mirrored phone temporarily leaves normal usbmux when
        // QuickTime configuration is enabled. Keep its existing card while
        // still merging every other phone returned by usbmux.
        if (captureActive && !string.IsNullOrWhiteSpace(_activeCaptureUdid) &&
            !desired.Any(device => DeviceViewModel.UdidEquals(device.Udid, _activeCaptureUdid)))
        {
            var activeCard = Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid, _activeCaptureUdid));
            if (activeCard is not null) desired.Add(activeCard);
        }
        foreach (var sessionUdid in _sessions.Values
                     .Where(session => session.HasSession).Select(session => session.Udid))
        {
            if (desired.Any(device => DeviceViewModel.UdidEquals(device.Udid, sessionUdid))) continue;
            var retained = Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid, sessionUdid));
            if (retained is not null) desired.Add(retained);
        }

        var desiredByUdid = desired
            .GroupBy(device => device.Udid, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        var hadWiredUsbControlDevice = HasWiredUsbControlDevice;

        // Preserve the order and identity of every existing card. usbmux does
        // not guarantee enumeration order; moving items to match each poll
        // makes WPF publish transient selection changes and the highlight
        // appears to jump between phones. New devices are appended once.
        _deferDeviceCardRefresh = true;
        try
        {
            foreach (var existing in Devices.ToArray())
            {
                if (desiredByUdid.TryGetValue(existing.Udid, out var incoming) &&
                    !ReferenceEquals(existing, incoming)) existing.UpdateFrom(incoming);
            }
            var stableOrder = StableDeviceSelection.MergeVisibleOrder(
                Devices.Select(device => device.Udid), desired.Select(device => device.Udid));
            foreach (var udid in stableOrder)
                if (!Devices.Any(existing => DeviceViewModel.UdidEquals(existing.Udid, udid)))
                {
                    var incoming = desiredByUdid[udid];
                    RefreshSourceCardMirroring(incoming);
                    Devices.Add(incoming);
                }

            for (var index = Devices.Count - 1; index >= 0; --index)
            {
                if (!desiredByUdid.ContainsKey(Devices[index].Udid))
                {
                    var removedUdid = Devices[index].Udid;
                    Devices.RemoveAt(index);
                    _ = DisableDeviceControlAsync(removedUdid, wireless: false);
                }
            }
        }
        finally { _deferDeviceCardRefresh = false; }
        if (hadWiredUsbControlDevice != HasWiredUsbControlDevice)
        {
            OnPropertyChanged(nameof(UsbControlStatus));
            OnPropertyChanged(nameof(UsbControlActionText));
            OnPropertyChanged(nameof(CanToggleUsbControl));
            OnPropertyChanged(nameof(CanToggleWiredControl));
            OnPropertyChanged(nameof(CanToggleWirelessControl));
            ToggleUsbControlCommand.NotifyCanExecuteChanged();
        }

        var previousCardKey = previousSelectionUdid is null ? null : PhysicalDeviceCardKey(previousSelectionUdid);
        var previousSource = Devices.FirstOrDefault(device => DeviceViewModel.UdidEquals(device.Udid, previousSelectionUdid))
            ?? Devices.FirstOrDefault(device => PhysicalDeviceCardKey(device) == previousCardKey);
        var nextUdid = StableDeviceSelection.ChooseUdid(
            Devices.Select(device => device.Udid), previousSource?.Udid, _activeCaptureUdid,
            newlyConnectedWirelessUdid, preferNewlyConnectedWireless: !IsMediaCastSelected);
        var nextSelection = Devices.FirstOrDefault(device =>
            DeviceViewModel.UdidEquals(device.Udid, nextUdid));
        SetSelectedDevice(nextSelection, updateDriverStatus: false);
        NotifySelectedDeviceProperties();
        RefreshDeviceCards();
        DeviceInventoryReconciled?.Invoke();

        // Never invoke the legacy libusb0 enumeration API while a capture
        // handle is live. The selected device's driver state is refreshed as
        // soon as capture stops or an automatic switch completes.
        if (!captureActive && !IsMediaCastSelected) UpdateSelectedDriverStatus();
    }

    internal void MoveDevice(
        DeviceViewModel source,
        DeviceViewModel? target,
        bool placeAfterTarget)
    {
        var cardIndex = DeviceCards.IndexOf(source);
        if (cardIndex >= 0)
        {
            int? cardTarget = target is null ? null : DeviceCards.IndexOf(target);
            var cardDestination = StableDeviceSelection.CalculateDropIndex(DeviceCards.Count, cardIndex, cardTarget, placeAfterTarget);
            if (cardDestination != cardIndex) DeviceCards.Move(cardIndex, cardDestination);
        }
        var sourceIndex = Devices.IndexOf(source);
        if (sourceIndex < 0) return;
        int? targetIndex = target is null ? null : Devices.IndexOf(target);
        var destinationIndex = StableDeviceSelection.CalculateDropIndex(
            Devices.Count, sourceIndex, targetIndex, placeAfterTarget);
        if (destinationIndex == sourceIndex) return;
        Devices.Move(sourceIndex, destinationIndex);
    }

    internal bool HasCaptureSessionFor(DeviceViewModel device) =>
        _sessions.TryGet(device.Udid, out var session) && session.HasSession;

    internal ulong GetDeviceSessionHandle(string udid) =>
        _sessions.TryGet(udid, out var session) && !session.IsStopping
            ? session.Handle?.RawHandle ?? 0 : 0;

    internal (uint Width, uint Height) GetIndependentSourceGeometry(string udid, ulong handle) =>
        handle != 0 && _sessions.TryGet(udid, out var session) && session.MatchesSessionHandle(handle)
            ? session.SourceGeometry : default;

    private static bool IsSessionPresentable(DeviceCaptureState? session) =>
        session is { HasSession: true, IsStopping: false };

    private bool IsSessionLifecycleOperationInProgress(string? udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return false;
        lock (_sessionLifecycleGate) return _sessionLifecycleDevices.Contains(udid);
    }

    private bool HasSessionLifecycleOperationInProgress
    {
        get { lock (_sessionLifecycleGate) return _sessionLifecycleDevices.Count != 0; }
    }

    private bool CanQueueSessionLifecycleOperation(DeviceViewModel? device) =>
        device is not null && !IsSessionLifecycleOperationInProgress(device.Udid) &&
        (!IsBusy || HasSessionLifecycleOperationInProgress);

    // Stopping a live mirror must stay available while unrelated work is
    // refreshing devices or applying settings. Starting remains serialized by
    // CanQueueSessionLifecycleOperation, but a real stop only conflicts with
    // teardown of that same session.
    private bool CanStopCurrentCapture() => CurrentDeviceSession is { HasSession: true,
        IsStopping: false } state && !IsSessionLifecycleOperationInProgress(state.Udid);

    private bool TryBeginSessionLifecycleOperation(string udid)
    {
        bool added;
        lock (_sessionLifecycleGate) added = _sessionLifecycleDevices.Add(udid);
        if (added)
        {
            _reconnectControlCommand?.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            RefreshUsbHealthCommand.NotifyCanExecuteChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
            {
                OnPropertyChanged(nameof(CanChangeUsbProjectionMode));
                if (SelectedDevice?.IsPairedNetwork == true) NotifyMirroringActionAvailability();
            }
        }
        return added;
    }

    private void EndSessionLifecycleOperation(string udid)
    {
        bool removed;
        lock (_sessionLifecycleGate) removed = _sessionLifecycleDevices.Remove(udid);
        if (removed)
        {
            _reconnectControlCommand?.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            RefreshUsbHealthCommand.NotifyCanExecuteChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
            {
                OnPropertyChanged(nameof(CanChangeUsbProjectionMode));
                if (SelectedDevice?.IsPairedNetwork == true) NotifyMirroringActionAvailability();
            }
        }
    }

    private void SetSelectedDevice(DeviceViewModel? value, bool updateDriverStatus)
    {
        // Collection notifications can cause a two-way ListBox binding to
        // offer null even though the selected stable item is still present.
        // It is not a user selection and must not supersede the real UDID.
        if (value is null && _selectedDevice is not null && Devices.Contains(_selectedDevice)) return;
        if (ReferenceEquals(_selectedDevice, value)) return;
        var previous = _selectedDevice;
        if (previous is not null) previous.PropertyChanged -= OnSelectedDeviceNameChanged;
        _selectedDevice = value;
        if (_batteryDevice is not null) RefreshUsbHealth();
        if (value is not null) value.PropertyChanged += OnSelectedDeviceNameChanged;
        CheckExplorerMappingConnection();
        RestoreDeviceControlPreferences(previous?.Udid, value?.Udid);
        // Restore persisted controls before selection notifications can cause
        // two-way bindings to write the previous device's defaults back.
        if (value is { IsMediaCast: false })
            RestoreSelectedVideoControls(GetOrCreateDeviceState(value));
        // A media cast bypasses ResetPreviewState and the capture status poll.
        if (value?.IsMediaCast == true) SetAudioOnlyAirPlay(false);
        var outputStatus = _deviceOutputStatus.GetValueOrDefault(value?.Udid ?? "", (string.Empty, "Hidden"));
        SetMediaOutputStatus(outputStatus.Item1, outputStatus.Item2);
        ResetClipboardTarget();
        OnPropertyChanged(nameof(SelectedDevice));
        if (value?.IsMediaCast == true)
        {
            NotifyControlInputModeChanged();
            Set(ref _usbOrientationWarning, false, nameof(UsbOrientationWarningVisibility));
            OnPropertyChanged(nameof(IsVideoProtected));
            NotifyMirroringActionAvailability();
            ApplyMediaCastStatistics();
            AddDiagnosticLog(AppLog.Event("source_selected",
                ("from", AppLog.Device(previous?.Udid)),
                ("to", AppLog.Device(value.Udid)),
                ("kind", "media_cast"), ("session", AppLog.Handle(0)),
                ("driver_refresh", updateDriverStatus)));
            NotifySelectedDeviceProperties();
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanStartBluetoothControl));
            OnPropertyChanged(nameof(CanStopBluetoothControl));
            OnPropertyChanged(nameof(CanToggleBluetoothControl));
            StartBluetoothControlCommand.NotifyCanExecuteChanged();
            StopBluetoothControlCommand.NotifyCanExecuteChanged();
            ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
            ApplyVideoSettingsCommand.NotifyCanExecuteChanged();
            MoreImageSettingsCommand.NotifyCanExecuteChanged();
            return;
        }
        var session = CurrentDeviceSession;
        var presentableSession = IsSessionPresentable(session);
        _activeCaptureUdid = presentableSession ? value?.Udid : null;
        IsCapturing = presentableSession;
        NotifyCaptureSessionChanged();
        // Capture the session into a local to avoid TOCTOU between the
        // presentable check and handle dereference on another thread.
        var sessionLocal = session;
        var handleToSelect = (presentableSession && sessionLocal is not null) ? sessionLocal.Handle : null;
        NativeCore.SelectPreviewSession(handleToSelect);
        RestoreSelectedVideoControls(session);
        // Selection restores controls only. These values already belong to
        // this session; invoking their public setters would resend native
        // audio commands while another core operation may be in progress.
        _playbackVolume = session?.Volume ?? 100;
        _playAudio = session?.PlayAudio ?? true;
        if (value is { IsWireless: false, IsMediaCast: false })
            RestoreSelectedSettingsStatus(session);
        CaptureStatus = presentableSession
            ? LocalizationService.Get("CaptureStreaming")
            : session?.IsStopping == true
                ? LocalizationService.Get("CaptureCleaningDevice")
                : value?.StatusDisplay ?? LocalizationService.Get("StatusWaitingDevice");
        if (presentableSession && session is not null &&
            _lastCaptureStatus is { } cached &&
            _lastCaptureStatusHandle == (session.Handle?.RawHandle ?? 0))
            ApplyCachedCaptureStatus(cached);
        else
        {
            ResetPreviewState();
            if (presentableSession && session?.HasUsbOrientationWarning == true)
                Set(ref _usbOrientationWarning, true, nameof(UsbOrientationWarningVisibility));
        }
        var sourceKind = value is null ? "none" :
            value.IsWireless ? "wireless" : "wired";
        AddDiagnosticLog(AppLog.Event("source_selected",
            ("from", AppLog.Device(previous?.Udid)),
            ("to", AppLog.Device(value?.Udid)),
            ("kind", sourceKind),
            ("session", AppLog.Handle(session?.Handle?.RawHandle ?? 0)),
            ("capturing", IsCapturing), ("driver_refresh", updateDriverStatus)));
        // Inventory and metadata refreshes also publish the selected device's labels.
        // Only a selection or protection change should invalidate mapped input here.
        OnPropertyChanged(nameof(IsVideoProtected));
        NotifySelectedDeviceProperties();
        NotifyUsbControlStateChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanStartBluetoothControl));
        OnPropertyChanged(nameof(CanStopBluetoothControl));
        OnPropertyChanged(nameof(CanToggleBluetoothControl));
        OnPropertyChanged(nameof(CanStartUsbControl));
        OnPropertyChanged(nameof(CanStartWirelessControl));
        OnPropertyChanged(nameof(CanToggleWiredControl));
        OnPropertyChanged(nameof(CanToggleWirelessControl));
        StartBluetoothControlCommand.NotifyCanExecuteChanged();
        StopBluetoothControlCommand.NotifyCanExecuteChanged();
        ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
        ApplyVideoSettingsCommand.NotifyCanExecuteChanged();
        MoreImageSettingsCommand.NotifyCanExecuteChanged();

        if (updateDriverStatus && !_sessions.AnySession)
            UpdateSelectedDriverStatus();
    }

    private void OnSelectedDeviceNameChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceViewModel.OsVersion)) NotifyControlInputModeChanged();
        if (e.PropertyName != nameof(DeviceViewModel.DisplayName)) return;
        OnPropertyChanged(nameof(ControlInputStatus));
        OnPropertyChanged(nameof(ControlInputScopeDescription));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedControlCapabilities));
    }

    private void NotifySelectedDeviceProperties()
    {
        NotifyProjectionAudio();
        OnPropertyChanged(nameof(SelectedControlCapabilities));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(SelectedOs));
        OnPropertyChanged(nameof(SelectedUdid));
        OnPropertyChanged(nameof(SelectedConnection));
        OnPropertyChanged(nameof(IsWirelessSelected));
        OnPropertyChanged(nameof(IsMediaCastSelected));
        OnPropertyChanged(nameof(PreviewAndObsVisibility));
        OnPropertyChanged(nameof(TargetResolutionDisplay));
        OnPropertyChanged(nameof(TargetFpsDisplay));
        OnPropertyChanged(nameof(AudioDetailDisplay));
        OnPropertyChanged(nameof(WiredVideoLimitSettingsVisibility));
        OnPropertyChanged(nameof(VideoSettingsVisibility));
        OnPropertyChanged(nameof(WirelessActualVideoSettingsVisibility));
        OnPropertyChanged(nameof(ProjectionProtocolSettingsVisibility));
        OnPropertyChanged(nameof(UsbProjectionSettingsVisibility));
        OnPropertyChanged(nameof(SelectedUsbProjectionMode));
        OnPropertyChanged(nameof(CanChangeUsbProjectionMode));
        OnPropertyChanged(nameof(SelectedDecoderPreference));
        OnPropertyChanged(nameof(CanChangeVideoPipeline));
        OnPropertyChanged(nameof(CanChangeDecoderPipeline));
        OnPropertyChanged(nameof(AdvancedSettingsVisibility));
        OnPropertyChanged(nameof(PlaybackVolume));
        OnPropertyChanged(nameof(PlayAudio));
        OnPropertyChanged(nameof(CanUseVisualPreviewTools));
        NotifyMediaOutputStateChanged();
        MediaOutputSettingsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanToggleUsbControl));
        ToggleUsbControlCommand?.NotifyCanExecuteChanged();
    }

    private void NotifyCaptureSessionChanged()
    {
        QueueDeviceCardRefresh();
        if (SelectedDevice is { } device) RefreshSourceCardMirroring(device);
        NotifyProjectionAudio();
        // Pairing advertises without sending input and is owned by the binding
        // dialog. A disappearing AirPlay source must not tear down its GATT service.
        if (!_disposed && _bluetoothControlEnabled && !_reverseControlSetupActive &&
            !HasBluetoothControlTargetSession)
            _ = StopBluetoothControlAsync();
        OnPropertyChanged(nameof(CurrentSessionHandle));
        OnPropertyChanged(nameof(HasCaptureSession));
        OnPropertyChanged(nameof(IsCaptureStopping));
        NotifyMirroringActionAvailability();
        OnPropertyChanged(nameof(PreviewAndObsVisibility));
        OnPropertyChanged(nameof(CanUseVisualPreviewTools));
        OnPropertyChanged(nameof(CanChangeUsbProjectionMode));
        OnPropertyChanged(nameof(CanChangeVideoPipeline));
        OnPropertyChanged(nameof(CanChangeDecoderPipeline));
        NotifyMediaOutputStateChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanStartBluetoothControl));
        OnPropertyChanged(nameof(CanStopBluetoothControl));
        OnPropertyChanged(nameof(CanToggleBluetoothControl));
        StartBluetoothControlCommand.NotifyCanExecuteChanged();
        StopBluetoothControlCommand.NotifyCanExecuteChanged();
        ToggleBluetoothControlCommand.NotifyCanExecuteChanged();
        MediaOutputSettingsCommand.NotifyCanExecuteChanged();
    }

    private static bool IsActiveCaptureState(CaptureState state) => state is
        CaptureState.ActivatingUsb or CaptureState.WaitingForDevice or
        CaptureState.Handshaking or CaptureState.Streaming or CaptureState.Stopping;

    private bool IsCurrentSession(DeviceCaptureState state, NativeSessionHandle handle) =>
        !_disposed && !state.IsStopping && !handle.IsClosed && !handle.IsInvalid &&
        ReferenceEquals(_sessions.Get(state.Udid), state) && ReferenceEquals(state.Handle, handle);

    private async Task<bool> PollBackgroundSessionErrorsAsync(bool coreGateHeld = false)
    {
        var wirelessDisconnected = false;
        foreach (var state in _sessions.Values.Where(value =>
                     value.HasSession && value.Handle?.RawHandle != CurrentSessionHandle).ToArray())
        {
            NativeCaptureStatus status;
            // Capture the handle locally; StopAndDestroyAsync may null it
            // between the HasSession check in the filter and this use.
            var h = state.Handle;
            if (h is null || h.IsInvalid) continue;
            var panelAtPoll = state.SourceGeometryRevision;
            try { status = await Task.Run(() => _captureStatusReader(h)); }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce(
                    $"background-session-status-{state.Handle?.RawHandle ?? 0:x}", "capture",
                    "background_session_status_failed", error,
                    ("device", AppLog.Device(state.Udid)),
                    ("handle", AppLog.Handle(state.Handle?.RawHandle ?? 0)));
                continue;
            }
            if (!IsCurrentSession(state, h)) continue;
            KeepNewerPanel(state, panelAtPoll, ref status);
            ObserveCaptureSession(state, status);
            if (status.State == CaptureState.Stopped && DeviceViewModel.IsWirelessUdid(state.Udid))
            {
                ObserveMirroringVideo(state, status);
                TryStartMirroringControl(state, status);
                wirelessDisconnected = true;
                continue;
            }
            state.MirrorPaused = status.Message == "AirPlay video paused";
            state.PausedHandle = state.MirrorPaused ? state.Handle?.RawHandle : null;
            if (status.HasDisplayGeometry)
            {
                state.SourceGeometry = (status.Width, status.Height);
                _ = UpdateCoreDeviceControlPreviewAsync(state.Udid, status.Width, status.Height);
                DeviceVideoSizeChanged?.Invoke(state.Udid, status.Width, status.Height);
            }
            UpdateProtectionState(state, ProtectedContentStatus.Parse(
                status.Message, status.AudioSampleRate, status.AudioChannels));
            UpdateUsbOrientationWarning(state, status);
            ObserveMirroringVideo(state, status);
            TryStartMirroringControl(state, status);
            if (state.ErrorShown || (status.State != CaptureState.Error &&
                !(status.State == CaptureState.Stopped && IsWaitingVirtualCameraSource(state)))) continue;
            state.ErrorShown = true;
            var name = Devices.FirstOrDefault(device =>
                DeviceViewModel.UdidEquals(device.Udid, state.Udid))?.DisplayName ?? state.Udid;
            var sessionClosedWarning =
                CaptureErrorGuidance.IsDeviceSessionClosedWarning(status);
            var errorTitle = LocalizationService.Format(
                sessionClosedWarning
                    ? "DeviceSessionClosedWarningTitleFormat"
                    : "DeviceCaptureErrorTitleFormat",
                name);
            var failure = CaptureErrorGuidance.Notice(status);
            if (sessionClosedWarning)
            {
                ShowDeviceSessionClosedWarningThenRelease(
                    state, h, status, errorTitle, failure.Message);
            }
            else
            {
                var handled = coreGateHeld
                    ? await HandleFailedCaptureLockedAsync(state, h, status)
                    : await HandleFailedCaptureAsync(state, h, status);
                if (!handled) _ = ShowCaptureErrorNoticeAsync(errorTitle, failure, state.Udid);
            }
        }
        return wirelessDisconnected;
    }

    private async Task<bool> HandleFailedCaptureAsync(DeviceCaptureState state,
        NativeSessionHandle expectedHandle, NativeCaptureStatus status)
    {
        await _coreGate.WaitAsync();
        try { return await HandleFailedCaptureLockedAsync(state, expectedHandle, status); }
        finally { _coreGate.Release(); }
    }

    private Task SendRoutedTouchAsync(UsbTouchBridgeHost bridge, string action,
        double x, double y, int pointerId, CancellationToken token,
        Func<bool>? canSend = null, long? expectedGeneration = null, bool edgeSwipe = false) =>
        bridge.SendTouchBatchAsync([new TouchPoint(pointerId, action, x, y) { EdgeSwipe = edgeSwipe }],
            DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(),
            Interlocked.Increment(ref _usbTouchSequence), token, canSend, expectedGeneration);

    private async Task ShowCaptureErrorNoticeAsync(string errorTitle, CaptureFailureNotice failure, string udid)
    {
        try
        {
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!_disposed) ShowWiredCaptureFailure(errorTitle, failure, udid);
            });
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("capture", "capture_error_notice_failed", error);
        }
    }

    private void ShowWiredCaptureFailure(string title, CaptureFailureNotice failure, string udid,
        bool usbConfiguration = false)
    {
        var refresh = usbConfiguration || failure.Stage is CaptureFailureStage.DeviceDiscovery or
            CaptureFailureStage.DeviceReenumeration or CaptureFailureStage.SessionTeardown;
        var hasSameSource = SelectedDevice is { IsWireless: false } device &&
            DeviceViewModel.UdidEquals(device.Udid, udid);
        Action? recovery = refresh ? () =>
        {
            if (!_disposed) RefreshCommand.Execute(null);
        } : hasSameSource ? () =>
        {
            if (!_disposed && DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid) &&
                StartCommand.CanExecute(null))
                StartCommand.Execute(null);
        } : null;
        CaptureStatusNoticeWindow.ShowError(title, failure, usbConfiguration, recovery,
            refresh ? "CaptureDetectAction" : "CaptureRetryAction");
    }

    private async Task<bool> ReleaseFailedSessionLockedAsync(DeviceCaptureState state,
        NativeSessionHandle failedHandle, NativeCaptureStatus status)
    {
        if (!IsCurrentSession(state, failedHandle)) return false;
        AddDiagnosticLog(AppLog.Event("capture_error_release_begin",
            ("device", AppLog.Device(state.Udid)),
            ("handle", AppLog.Handle(failedHandle?.RawHandle ?? 0)),
            ("failure_kind", status.FailureKind),
            ("failure_stage", status.FailureStage),
            ("error_code", status.ErrorCode)));
        try
        {
            // Hide the failed preview immediately, but let wired control
            // release its physical USB claim before native configuration restore.
            state.IsStopping = true;
            try { NotifyCaptureSessionChanged(); }
            finally
            {
                // UI observers must not be able to retain a failed USB claim.
                try { await DisableWiredControlForCaptureTeardownAsync(state.Udid); }
                finally
                {
                    var teardown = _sessions.StopAndDestroyAsync(state);
                    try { await StopMediaOutputForSessionAsync(state.Udid, preserveVirtualCamera: true); }
                    finally { await teardown; }
                }
            }
            return true;
        }
        catch (UsbConfigurationRestoreWarningException warning)
        {
            _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
            AddDiagnosticLog(AppLog.Event("usb_restore_recovery_required",
                ("device", AppLog.Device(state.Udid)),
                ("warning_code", warning.ErrorCode)));
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("capture", "capture_error_release_failed",
                error, ("device", AppLog.Device(state.Udid)),
                ("handle", AppLog.Handle(failedHandle?.RawHandle ?? 0)));
        }
        finally
        {
            NotifyCaptureSessionChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
                ClearSelectedSessionState(state.Udid);
        }
        return false;
    }

    private void ShowDeviceSessionClosedWarningThenRelease(
        DeviceCaptureState state, NativeSessionHandle expectedHandle, NativeCaptureStatus status,
        string errorTitle, string errorBody)
    {
        _ = ShowDeviceSessionClosedWarningAsync(state, expectedHandle, status, errorTitle, errorBody);
    }

    private async Task ShowDeviceSessionClosedWarningAsync(
        DeviceCaptureState state, NativeSessionHandle expectedHandle, NativeCaptureStatus status,
        string errorTitle, string errorBody)
    {
        try
        {
            // Never put ShowDialog on a caller's core-gate stack: its cleanup
            // callback needs that same gate while the notice is still visible.
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentSession(state, expectedHandle)) return;
                CaptureStatusNoticeWindow.ShowStoppedThen(errorTitle, errorBody,
                    () => HandleFailedCaptureAsync(state, expectedHandle, status),
                    CaptureErrorGuidance.Notice(status));
            });
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("capture", "capture_stopped_notice_failed", error);
            await HandleFailedCaptureAsync(state, expectedHandle, status);
        }
    }

    private void ResetPreviewState()
    {
        Set(ref _wirelessVideoStalled, false, nameof(CaptureWarningVisibility));
        Set(ref _usbOrientationWarning, false, nameof(UsbOrientationWarningVisibility));
        SetAudioOnlyAirPlay(false);
        OnPropertyChanged(nameof(IsVideoProtected));
        OnPropertyChanged(nameof(CanUseVisualPreviewTools));
        ProtectedAudioDisplay = CurrentDeviceSession is { VideoProtected: true } state
            ? new ProtectedContentPresentation(true, state.ProtectedAudioActive,
                state.ProtectedAudioSampleRate, state.ProtectedAudioChannels).AudioDisplay
            : LocalizationService.Get("StatusWaiting");
        SetDecoderStatus(string.Empty, "Hidden");
        _lastVideoOutputSignature = null;
        _sourceVideoWidth = 0;
        _sourceVideoHeight = 0;
        OnPropertyChanged(nameof(SourceVideoWidth));
        OnPropertyChanged(nameof(SourceVideoHeight));
        OnPropertyChanged(nameof(BluetoothDeviceOrientationDisplay));
        Resolution = NoStatistic;
        FpsDisplay = NoStatistic;
        UpdatePreviewRate(-1, 0, 0);
        LatencyDisplay = NoStatistic;
        AudioDisplay = NoStatistic;
    }

    private Task StartAsync() => StartSelectedCaptureAsync(automatically: false);

    private async Task StartSelectedCaptureAsync(bool automatically)
    {
        if (_disposed || SelectedDevice is null || HasCaptureSession) return;
        var requestedDevice = SelectedDevice;
        if (requestedDevice.IsPairedNetwork)
        {
            await StartPairedNetworkCaptureAsync(requestedDevice);
            return;
        }
        var requestedState = GetOrCreateDeviceState(requestedDevice);
        var queuedBehindAnotherOperation = IsBusy || HasSessionLifecycleOperationInProgress;
        if (!CanQueueSessionLifecycleOperation(requestedDevice) ||
            !TryBeginSessionLifecycleOperation(requestedDevice.Udid)) return;
        if (requestedState.IsStarting || requestedState.IsStopping)
        {
            EndSessionLifecycleOperation(requestedDevice.Udid);
            return;
        }
        if (!automatically && IsUsbMirroringDevice(requestedDevice))
            _usbAutoMirroring.Allow(requestedDevice.Udid);

        // A queued request still owns this device's lifecycle. Mark it before
        // waiting for the process-wide USB lock so the request is visible to
        // the user and device refresh never treats the transition as idle.
        requestedState.IsStarting = true;
        var startMarked = true;
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedDevice.Udid))
            CaptureStatus = LocalizationService.Get(queuedBehindAnotherOperation
                ? "CaptureQueued" : "StartRequested");
        var operation = Stopwatch.StartNew();
        AddDiagnosticLog(AppLog.Event("capture_start_begin",
            ("device", AppLog.Device(requestedDevice.Udid)),
            ("kind", requestedDevice.IsWireless ? "wireless" : "wired"),
            ("resolution", $"{SelectedResolutionPreset.Width}x{SelectedResolutionPreset.Height}"),
            ("render_fps_limit", SelectedFrameRate), ("audio", PlayAudio),
            ("decoder", requestedState.DecoderPreference),
            ("brightness", requestedState.Brightness),
            ("contrast", requestedState.Contrast),
            ("saturation", requestedState.Saturation),
            ("gamma", requestedState.Gamma),
            ("usb_mode", requestedState.UsbProjectionMode),
            ("queued", queuedBehindAnotherOperation)));
        var ownsBusyState = !IsBusy;
        if (ownsBusyState) IsBusy = true;
        var gateHeld = false;
        CaptureFailureNotice? startFailure = null;
        var usbConfigurationFailure = false;
        try
        {
            // A user click that lands during the short background poll should
            // run immediately after it, rather than being silently discarded.
            await _coreGate.WaitAsync();
            gateHeld = true;
            if (!ownsBusyState && !IsBusy)
            {
                IsBusy = true;
                ownsBusyState = true;
            }
            if (_disposed) return;
            // This request belongs to the device selected when the button was
            // clicked. Do not silently abandon it if the user changes tabs
            // while it waits behind another device's USB teardown.
            var device = requestedDevice;
            if (automatically && !CanStartAutomaticUsbMirroring(device)) return;
            if (requestedState.HasSession)
            {
                AddDiagnosticLog(AppLog.Event("capture_start_reused",
                    ("device", AppLog.Device(device.Udid)),
                    ("handle", AppLog.Handle(requestedState.Handle?.RawHandle ?? 0)),
                    ("elapsed_ms", operation.ElapsedMilliseconds)));
                IsCapturing = true;
                _activeCaptureUdid = device.Udid;
                NotifyCaptureSessionChanged();
                NativeCore.SelectPreviewSession(requestedState.Handle);
                OnPropertyChanged(nameof(CurrentSessionHandle));
                CaptureStatus = LocalizationService.Get("StartRequested");
                return;
            }
            // Keep readiness checks, teardown and native session creation on
            // one per-process path so independent windows cannot race the
            // selected device into a duplicate wired start.
            if (TryGetUsbRestoreRecoveryMessage(device, out var recoveryMessage))
            {
                CaptureStatus = recoveryMessage;
                AddUiLog(recoveryMessage);
                AddDiagnosticLog(AppLog.Event("capture_start_blocked",
                    ("device", AppLog.Device(device.Udid)),
                    ("reason", "usb_restore_reenumeration_required")));
                startFailure = new CaptureFailureNotice(recoveryMessage,
                    CaptureFailureStage.SessionTeardown, (int)NativeResult.UsbConfigurationRestoreWarning);
                return;
            }
            var preflight = await EnsureSourceReadyAsync(device);
            AddDiagnosticLog(AppLog.Event("capture_start_preflight",
                ("device", AppLog.Device(device.Udid)),
                ("success", preflight.Success),
                ("failure_kind", preflight.FailureKind),
                ("failure_stage", preflight.FailureStage),
                ("error_code", preflight.ErrorCode),
                ("message", preflight.Message)));
            if (!preflight.Success)
            {
                AddUiLog(LocalizationService.Format(
                    "StartFailedFormat", preflight.Message));
                if (preflight.ErrorCode != 0)
                {
                    usbConfigurationFailure = CaptureErrorGuidance.IsUsbConfigurationFailure(preflight.Message);
                    startFailure = CaptureErrorGuidance.StartFailureNotice(
                        preflight.ErrorCode, preflight.Message, preflight.FailureKind, preflight.FailureStage);
                }
                return;
            }
            var preference = (Success: true, Message: LocalizationService.Get("VideoPreferencesApplied"));
            // Own the session before the native start call can block in USB
            // activation. A device click or window close during that interval
            // must still queue an explicit stop for this exact phone, and the
            // top action changes to its red stop state immediately.
            var state = requestedState;
            if (device.IsWireless) _sessions.SetWirelessPaused(device.Udid, false);
            var startSettings = CaptureSessionStartSettings(state);
            var created = await Task.Run(() => CreateSession(device, startSettings));
            _sessions.SetHandle(state, created.Success ? created.Handle : null);
            if (created.Success) state.MarkVideoSettingsApplied(
                startSettings.RenderWidth, startSettings.RenderHeight,
                startSettings.FrameRate, startSettings.DecoderPreference,
                startSettings.Brightness, startSettings.Contrast,
                startSettings.Saturation, startSettings.Gamma);
            AddDiagnosticLog(AppLog.Event("capture_start_result",
                ("device", AppLog.Device(device.Udid)),
                ("success", created.Success),
                ("handle", AppLog.Handle(created.Handle?.RawHandle ?? 0)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error_code", created.ErrorCode),
                ("message", created.Message)));
            // Handle is not observable itself; explicitly refresh the style
            // trigger and command availability as soon as creation finishes.
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            var result = (created.Success, created.Message);
            NotifyCaptureSessionChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
            {
                IsCapturing = created.Success;
                _activeCaptureUdid = created.Success ? device.Udid : null;
                NativeCore.SelectPreviewSession(state.Handle);
                OnPropertyChanged(nameof(CurrentSessionHandle));
                CaptureStatus = result.Message;
                if (!preference.Success) SetRawSettingsStatus(preference.Message);
                else if (InterpolationEnabled) SetRawSettingsStatus(string.Empty);
                else SetSettingsStatus("AppliedRenderFormat", SelectedResolutionPreset, SelectedFrameRate);
            }
            AddUiLog(result.Success
                ? LocalizationService.Get("StartRequested")
                : LocalizationService.Format("StartFailedFormat", result.Message));
            if (!result.Success)
                startFailure = CaptureErrorGuidance.StartFailureNotice(created.ErrorCode, created.Message);
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("capture_start_failed",
                ("device", AppLog.Device(requestedDevice?.Udid)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error", AppLog.Error(error))));
            NotifyCaptureSessionChanged();
            var failure = LocalizationService.Format("StartFailedFormat", error.Message);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedDevice?.Udid))
            {
                _activeCaptureUdid = null;
                IsCapturing = false;
                CaptureStatus = failure;
            }
            AddUiLog(failure);
            startFailure = CaptureErrorGuidance.StartFailureNotice(
                (int)NativeResult.CaptureBackendUnavailable, error.Message);
        }
        finally
        {
            if (startMarked) requestedState.IsStarting = false;
            if (ownsBusyState) IsBusy = false;
            if (gateHeld) _coreGate.Release();
            EndSessionLifecycleOperation(requestedDevice.Udid);
            if (automatically && startFailure is not null) _usbAutoMirroring.RecordFailure(requestedDevice.Udid);
            if (automatically && usbConfigurationFailure) _usbAutoMirroring.Stop(requestedDevice.Udid);
            if (!_disposed && startFailure is { } failure &&
                (!automatically || usbConfigurationFailure || !_usbAutoMirroring.CanRetry(requestedDevice.Udid)))
            {
                var title = usbConfigurationFailure ? LocalizationService.Get("CaptureUsbConfigurationTitle") :
                    LocalizationService.Format("DeviceCaptureErrorTitleFormat", requestedDevice.DisplayName);
                ShowWiredCaptureFailure(title, failure, requestedDevice.Udid, usbConfigurationFailure);
            }
        }
    }

    private async Task ApplyVideoSettingsAsync()
    {
        if (_disposed) return;
        if (IsSettingsInteractionBlocked || !await _settingsGate.WaitAsync(0))
        {
            SetSettingsStatus("ImageAdjustmentsBusy");
            return;
        }
        try { await ApplyVideoSettingsCoreAsync(); }
        finally { _settingsGate.Release(); }
    }

    private async Task ApplyVideoSettingsCoreAsync()
    {
        if (_disposed || IsBusy) return;
        var requestedDevice = SelectedDevice;
        if (requestedDevice is null || requestedDevice.IsMediaCast) return;
        var requestedUdid = requestedDevice.Udid;
        var requestedState = GetOrCreateDeviceState(requestedDevice);
        var requestedHandle = requestedState.Handle;
        var requestedPreset = SelectedResolutionPreset;
        var requestedFrameRate = SelectedFrameRate;
        var requestedDecoder = requestedState.DecoderPreference;
        var requestedBrightness = requestedState.Brightness;
        var requestedContrast = requestedState.Contrast;
        var requestedSaturation = requestedState.Saturation;
        var requestedGamma = requestedState.Gamma;
        requestedState.RenderWidth = requestedPreset.Width;
        requestedState.RenderHeight = requestedPreset.Height;
        requestedState.FrameRate = requestedFrameRate;
        var operation = Stopwatch.StartNew();
        AddDiagnosticLog(AppLog.Event("video_settings_begin",
            ("device", AppLog.Device(requestedUdid)),
            ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
            ("resolution", $"{requestedPreset.Width}x{requestedPreset.Height}"),
            ("fps", requestedFrameRate),
            ("decoder", requestedDecoder),
            ("brightness", requestedBrightness), ("contrast", requestedContrast),
            ("saturation", requestedSaturation), ("gamma", requestedGamma)));

        // An earlier edit may have failed to write its preferences. Retry
        // before applying to a live session or claiming an offline save.
        if (!PersistDeviceVideoPreferences(requestedState)) return;
        if (requestedHandle is null || requestedHandle.IsInvalid)
        {
            requestedState.MarkVideoSettingsApplied(
                requestedPreset.Width, requestedPreset.Height,
                requestedFrameRate, requestedDecoder, requestedBrightness,
                requestedContrast, requestedSaturation, requestedGamma);
            var savedMessage = LocalizationService.Format("VideoSettingsSavedFormat",
                requestedPreset, requestedFrameRate,
                DecoderPreferenceLabel(requestedDecoder));
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedUdid))
                SetRawSettingsStatus(string.Empty);
            AddUiLog(savedMessage);
            AddDiagnosticLog(AppLog.Event("video_settings_saved",
                ("device", AppLog.Device(requestedUdid)),
                ("resolution", $"{requestedPreset.Width}x{requestedPreset.Height}"),
                ("fps", requestedFrameRate),
                ("decoder", requestedDecoder),
                ("brightness", requestedBrightness), ("contrast", requestedContrast),
                ("saturation", requestedSaturation), ("gamma", requestedGamma),
                ("elapsed_ms", operation.ElapsedMilliseconds)));
            return;
        }

        IsBusy = true;
        var gateHeld = false;
        var offerReconnect = false;
        var failureMessage = string.Empty;
        try
        {
            await _coreGate.WaitAsync();
            gateHeld = true;
            if (_disposed) return;
            if (requestedHandle is not null && !requestedHandle.IsInvalid &&
                (requestedUdid is null ||
                  !_sessions.TryGet(requestedUdid, out var currentState) ||
                  !ReferenceEquals(currentState, requestedState) ||
                  currentState.Handle?.RawHandle != requestedHandle?.RawHandle))
                return;

            var pipeline = _core.SetDevicePipelinePreferences(requestedHandle!,
                (uint)requestedDecoder, 1U);
            var render = (Success: true, Message: string.Empty);
            if (!requestedDevice.IsWireless)
            {
                render = _core.SetDeviceVideoPreferences(requestedHandle!,
                    requestedPreset.Width, requestedPreset.Height,
                    (uint)requestedFrameRate);
                if (render.Success)
                {
                    requestedState.MarkRenderSettingsApplied(
                        requestedPreset.Width, requestedPreset.Height,
                        requestedFrameRate);
                }
            }
            var success = pipeline.Success && render.Success;
            var targetStillSelected = DeviceViewModel.UdidEquals(
                SelectedDevice?.Udid, requestedUdid);
            failureMessage = LocalizationService.Join("; ", new[]
            {
                pipeline.Success ? string.Empty : pipeline.Message,
                render.Success ? string.Empty : render.Message,
            }.Where(message => !string.IsNullOrWhiteSpace(message)));
            AddDiagnosticLog(AppLog.Event("video_settings_result",
                ("device", AppLog.Device(requestedUdid)),
                ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
                ("success", success),
                ("pipeline_success", pipeline.Success),
                ("render_success", render.Success),
                ("decoder", requestedDecoder),
                ("brightness", requestedBrightness), ("contrast", requestedContrast),
                ("saturation", requestedSaturation), ("gamma", requestedGamma),
                ("transport_restarted", false),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("message", failureMessage)));
            if (!success)
            {
                if (targetStillSelected)
                    SetSettingsStatus("ApplySettingsFailedFormat", failureMessage);
                offerReconnect = requestedHandle is not null && !requestedHandle.IsInvalid && requestedDevice is
                    { IsWireless: false, IsMediaCast: false };
            }
            else
            {
                AddUiLog(LocalizationService.Format("AppliedRenderLogFormat",
                    requestedPreset.Label, requestedFrameRate, render.Message));
                if (targetStillSelected)
                {
                    if (requestedDevice is { IsWireless: false })
                    {
                        SetRawSettingsStatus(string.Empty);
                    }
                    else
                    {
                        SetRawSettingsStatus(string.Empty);
                    }
                }
            }
        }
        catch (Exception error)
        {
            failureMessage = error.Message;
            offerReconnect = requestedHandle is not null && !requestedHandle.IsInvalid && requestedDevice is
                { IsWireless: false, IsMediaCast: false };
            AddDiagnosticLog(AppLog.Event("video_settings_failed",
                ("device", AppLog.Device(requestedUdid)),
                ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error", AppLog.Error(error))));
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedUdid))
                SetSettingsStatus("ApplySettingsFailedFormat", error.Message);
        }
        finally
        {
            IsBusy = false;
            if (gateHeld) _coreGate.Release();
        }

        if (!offerReconnect || _disposed || requestedDevice is null ||
            requestedState is null || requestedState.Handle?.RawHandle != requestedHandle?.RawHandle ||
            !DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedUdid)) return;

        var reconnectBody = LocalizationService.Format("VideoSettingsReconnectBodyFormat",
            failureMessage, DecoderPreferenceLabel(requestedDecoder));
        if (!AppPromptWindow.Confirm(
                LocalizationService.Get("VideoSettingsReconnectTitle"), reconnectBody))
        {
            SetSettingsStatus("VideoSettingsReconnectCancelled");
            AddDiagnosticLog(AppLog.Event("video_settings_reconnect_cancelled",
                ("device", AppLog.Device(requestedUdid)),
                ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
                ("error", failureMessage)));
            return;
        }

        // ShowDialog pumps dispatcher work. The original session can disappear
        // or be replaced while the confirmation window is open; a stale answer
        // must never restart a newer handle or a device that is no longer selected.
        if (_disposed || IsBusy || requestedUdid is null ||
            !_sessions.TryGet(requestedUdid, out var confirmedState) ||
            !ReferenceEquals(confirmedState, requestedState) ||
            confirmedState.Handle?.RawHandle != requestedHandle?.RawHandle ||
            confirmedState.RenderWidth != requestedPreset.Width ||
            confirmedState.RenderHeight != requestedPreset.Height ||
            confirmedState.FrameRate != requestedFrameRate ||
            confirmedState.DecoderPreference != requestedDecoder ||
            Math.Abs(confirmedState.Brightness - requestedBrightness) > 0.001 ||
            Math.Abs(confirmedState.Contrast - requestedContrast) > 0.001 ||
            Math.Abs(confirmedState.Saturation - requestedSaturation) > 0.001 ||
            Math.Abs(confirmedState.Gamma - requestedGamma) > 0.001 ||
            !DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedUdid))
        {
            AddDiagnosticLog(AppLog.Event("video_settings_reconnect_stale",
                ("device", AppLog.Device(requestedUdid)),
                ("expected_handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
                ("current_handle", AppLog.Handle(requestedState.Handle?.RawHandle ?? 0)),
                ("selected", AppLog.Device(SelectedDevice?.Udid)),
                ("busy", IsBusy)));
            return;
        }

        AddDiagnosticLog(AppLog.Event("video_settings_reconnect_confirmed",
            ("device", AppLog.Device(requestedUdid)),
            ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
            ("decoder", requestedDecoder),
            ("brightness", requestedBrightness), ("contrast", requestedContrast),
            ("saturation", requestedSaturation), ("gamma", requestedGamma)));
        SetSettingsStatus("VideoPipelineRestarting");
        await RestartUsbSessionAsync(requestedDevice, requestedState, "video_settings");
    }

    private bool ConfirmAirPlayReceiverStop(DeviceCaptureState target, NativeSessionHandle handle)
    {
        if (!DeviceViewModel.IsWirelessUdid(target.Udid) || target.ExternalCapture is CoreDeviceCaptureFeed)
            return true;

        // The mirror host disconnects every sender on shutdown. Count the
        // receiver sessions, including background ones hidden by source cards.
        IEnumerable<NativeSessionHandle> ActiveSenders() => _sessions.Values
            .Where(state => state.HasSession && DeviceViewModel.IsWirelessUdid(state.Udid) &&
                state.ExternalCapture is not CoreDeviceCaptureFeed)
            .Select(state => state.Handle!);
        var senders = ActiveSenders().ToHashSet();
        if (senders.Count < 2) return true;
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current.MainWindow;
        if (owner is null || !AppPromptWindow.ConfirmDestructive(
            LocalizationService.Get("AirPlayStopAllTitle"),
            LocalizationService.Format("AirPlayStopAllWarningFormat", senders.Count),
            LocalizationService.Get("AirPlayStopAllAction"), owner)) return false;

        // Discovery and reconnects continue while the confirmation is open.
        return IsCurrentSession(target, handle) && ReferenceEquals(CurrentDeviceSession, target) &&
            CanStopCurrentCapture() && senders.IsSupersetOf(ActiveSenders());
    }

    private async Task StopAsync()
    {
        if (_disposed || !HasCaptureSession) return;
        var requestedState = CurrentDeviceSession;
        var requestedHandle = requestedState?.Handle;
        if (requestedState is null || requestedHandle is null || requestedHandle.IsInvalid) return;
        if (!CanStopCurrentCapture() || !ConfirmAirPlayReceiverStop(requestedState, requestedHandle) ||
            !TryBeginSessionLifecycleOperation(requestedState.Udid)) return;
        _usbAutoMirroring.Stop(requestedState.Udid);
        var operation = Stopwatch.StartNew();
        AddDiagnosticLog(AppLog.Event("capture_stop_begin",
            ("device", AppLog.Device(requestedState.Udid)),
            ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
            ("wireless", DeviceViewModel.IsWirelessUdid(requestedState.Udid))));
        var ownsBusyState = !IsBusy;
        if (ownsBusyState) IsBusy = true;
        var gateHeld = false;
        DeviceCaptureState? stoppedState = null;
        // A preview recording still needs the renderer to drain accepted GPU readbacks.
        // Otherwise hide the HwndHost immediately, before potentially slow USB teardown.
        var deferDetach = OutputFor(requestedState.Udid) is { } output &&
            (output.IsRecording || IsMediaOutputTransitioning);
        void DetachPreview()
        {
            requestedState.IsStopping = true;
            if (!ReferenceEquals(CurrentDeviceSession, requestedState)) return;
            _activeCaptureUdid = null;
            IsCapturing = false;
            NativeCore.SelectPreviewSession(null);
            NotifyCaptureSessionChanged();
            CaptureStatus = LocalizationService.Get("CaptureCleaningDevice");
            ResetPreviewState();
        }
        try
        {
            if (!deferDetach) DetachPreview();
            await _coreGate.WaitAsync();
            gateHeld = true;
            if (!ownsBusyState && !IsBusy)
            {
                IsBusy = true;
                ownsBusyState = true;
            }
            if (_disposed) return;
            // Native stop waits for USB release packets and configuration
            // restore. Keep that wait off the WPF UI thread.
            if (!_sessions.TryGet(requestedState.Udid, out var currentState) ||
                !ReferenceEquals(currentState, requestedState) ||
                currentState.Handle?.RawHandle != requestedHandle?.RawHandle)
            {
                if (DeviceViewModel.UdidEquals(
                    SelectedDevice?.Udid, requestedState.Udid) &&
                    currentState is not { HasSession: true })
                {
                    ClearSelectedSessionState(requestedState.Udid);
                    CaptureStatus = LocalizationService.Get("CaptureStopped");
                }
                else if (currentState is { HasSession: true } &&
                    DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedState.Udid))
                {
                    _activeCaptureUdid = currentState.Udid;
                    IsCapturing = true;
                    NativeCore.SelectPreviewSession(currentState.Handle);
                    NotifyCaptureSessionChanged();
                    OnPropertyChanged(nameof(CurrentSessionHandle));
                    CaptureStatus = LocalizationService.Get("CaptureStreaming");
                }
                return;
            }
            stoppedState = requestedState;
            var stoppedUdid = stoppedState.Udid;
            var externalCapture = stoppedState.ExternalCapture is CoreDeviceCaptureFeed;
            await StopMediaOutputForSessionAsync(stoppedState.Udid);
            if (deferDetach) DetachPreview();
            await DisableWiredControlForCaptureTeardownAsync(stoppedUdid);
            UsbConfigurationRestoreWarningException? restoreWarning = null;
            try
            {
                await _sessions.StopAndDestroyAsync(stoppedState);
            }
            catch (UsbConfigurationRestoreWarningException warning)
            {
                restoreWarning = warning;
                _usbRestoreRecovery.MarkRecoveryRequired(stoppedUdid);
                AddDiagnosticLog(AppLog.Event("usb_restore_recovery_required",
                    ("device", AppLog.Device(stoppedUdid)),
                    ("warning_code", warning.ErrorCode)));
            }
            if (DeviceViewModel.IsWirelessUdid(stoppedUdid) && !externalCapture)
            {
                _sessions.SetWirelessPaused(stoppedUdid, true);
                // Destroying the local decoder session only makes the preview
                // black; the iPhone keeps its AirPlay connection alive. Stop
                // the receiver process as well so the sender gets a real
                // transport disconnect and leaves its mirroring state. A short
                // auto-start holdoff prevents an immediate reconnect race.
                await _wireless.StopAsync(TimeSpan.FromSeconds(2));
                RefreshWirelessStatus();
            }
            NotifyCaptureSessionChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, stoppedUdid))
            {
                ClearSelectedSessionState(stoppedUdid);
                CaptureStatus = LocalizationService.Get("CaptureStopped");
            }
            AddUiLog(restoreWarning is null
                ? LocalizationService.Get("StopSessionReleased")
                : LocalizationService.Format("StopUsbRestoreWarningFormat",
                    AppLog.Message(restoreWarning.Message)));
            AddDiagnosticLog(AppLog.Event("capture_stop_complete",
                ("device", AppLog.Device(stoppedUdid)),
                ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("success", true),
                ("usb_restore_confirmed", restoreWarning is null),
                ("warning_code", restoreWarning?.ErrorCode ?? 0),
                ("warning", restoreWarning is null
                    ? string.Empty : AppLog.Message(restoreWarning.Message))));
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("capture_stop_failed",
                ("device", AppLog.Device(requestedState.Udid)),
                ("handle", AppLog.Handle(requestedHandle?.RawHandle ?? 0)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error", AppLog.Error(error))));
            // StopMediaOutput can fail before DeviceSessionManager takes
            // ownership of teardown. In that case the native session is still
            // usable, so restore only its presentation state instead of
            // leaving it permanently marked as "cleaning".
            if (requestedState.Handle?.RawHandle == requestedHandle?.RawHandle)
            {
                requestedState.IsStopping = false;
                if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, requestedState.Udid))
                {
                    _activeCaptureUdid = requestedState.Udid;
                    IsCapturing = true;
                    NativeCore.SelectPreviewSession(requestedHandle);
                    CaptureStatus = LocalizationService.Get("CaptureStreaming");
                }
            }
            NotifyCaptureSessionChanged();
            var failure = LocalizationService.Format("StopFailedFormat", error.Message);
            if (stoppedState is not null && !stoppedState.HasSession &&
                DeviceViewModel.UdidEquals(SelectedDevice?.Udid, stoppedState.Udid))
            {
                ClearSelectedSessionState(stoppedState.Udid);
                CaptureStatus = failure;
            }
            AddUiLog(failure);
            CaptureStatusNoticeWindow.ShowError(
                LocalizationService.Format("DeviceCaptureErrorTitleFormat",
                    SelectedDevice?.DisplayName ??
                    LocalizationService.Get("CaptureError")),
                CaptureErrorGuidance.StartFailureNotice(
                    (int)NativeResult.SessionTeardownFailed, error.Message));
        }
        finally
        {
            if (ownsBusyState) IsBusy = false;
            if (gateHeld) _coreGate.Release();
            EndSessionLifecycleOperation(requestedState.Udid);
        }
    }

    public async Task RefreshLogsAsync()
    {
        if (_disposed) return;
        IReadOnlyList<string> lines;
        try
        {
            lines = await _logReader.ReadNewLinesAsync();
        }
        catch (Exception error)
        {
            // This method is invoked by a DispatcherTimer without awaiting its
            // task. A transient log-file failure must never surface as an
            // unobserved exception on the UI thread.
            var failure = AppLog.Error(error);
            if (!string.Equals(_lastLogReadError, failure, StringComparison.Ordinal))
                AddDiagnosticLog(AppLog.Event("log_tail_read_failed",
                    ("error", failure)));
            _lastLogReadError = failure;
            return;
        }
        _lastLogReadError = null;
        if (_disposed) return;
        var added = 0;
        foreach (var line in lines)
        {
            // UI events are inserted immediately below and also persisted by
            // the native logger. Suppress their tail copy to avoid duplicates
            // while retaining them in the diagnostic file.
            if (NativeLogTailReader.IsUiEventLine(line)) continue;
            AddLogLine(AppLog.Sanitize(line));
            ++added;
        }
        if (added != 0) PublishLogText();
    }

    public void RefreshMediaCast()
    {
        if (_disposed) return;
        try
        {
            var receiver = _core.GetMediaCastReceiverStatus();
            _lastMediaPollError = null;
            if (!receiver.Running || (!receiver.Ready && !receiver.PartialFailure))
            {
                if (_isMediaCasting && !receiver.Running)
                {
                    AddDiagnosticLog(AppLog.Event("media_receiver_lost",
                        ("local_playback_stopping", true)));
                    MediaCastStopRequested?.Invoke();
                }
                else if (!receiver.Running)
                {
                    for (var index = 0; index < 64; index++)
                        if (_core.GetMediaCastRequest() is null) break;
                }
                return;
            }

            // The native side retains a bounded FIFO. Drain it in one dispatcher
            // tick so Play followed immediately by Seek/Pause cannot lose Play or
            // introduce a visible quarter-second delay per control.
            var drained = 0;
            for (var index = 0; index < 64; index++)
            {
                var request = _core.GetMediaCastRequest();
                if (request is null) break;
                if (request.CommandId == _lastMediaCastCommandId) continue;
                _lastMediaCastCommandId = request.CommandId;
                ++drained;
                MediaCastCommandReceived?.Invoke(request);
            }
            if (drained != 0)
                AddDiagnosticLog(AppLog.Event("media_command_queue_drained",
                    ("count", drained), ("last_command", _lastMediaCastCommandId)));
        }
        catch (Exception error)
        {
            var failure = AppLog.Error(error);
            if (!string.Equals(_lastMediaPollError, failure, StringComparison.Ordinal))
            {
                _lastMediaPollError = failure;
                AddDiagnosticLog(AppLog.Event("media_poll_failed", ("error", failure)));
            }
        }
    }

    internal void BeginMediaCast(double volume)
    {
        _mediaCastPlaybackVolume = double.IsFinite(volume)
            ? Math.Clamp(volume * 100.0, 0, 100) : 100;
        _mediaCastPlayAudio = true;
        var isNewSession = !_isMediaCasting;
        AddDiagnosticLog(AppLog.Event("media_cast_begin",
            ("new_session", isNewSession),
            ("volume", _mediaCastPlaybackVolume),
            ("previous_selection", AppLog.Device(SelectedDevice?.Udid))));
        if (isNewSession)
        {
            _selectionBeforeMediaCast = SelectedDevice?.Udid;
            _isMediaCasting = true;
            _mediaCastDevice ??= DeviceViewModel.CreateMediaCast();
            if (!Devices.Contains(_mediaCastDevice)) Devices.Insert(0, _mediaCastDevice);
            // A new media cast has always appeared at the top of the picker.
            // Its raw insertion must also update the independent card order.
            var mediaCardIndex = DeviceCards.IndexOf(_mediaCastDevice);
            if (mediaCardIndex > 0) DeviceCards.Move(mediaCardIndex, 0);
            OnPropertyChanged(nameof(IsMediaCasting));
            OnPropertyChanged(nameof(PreviewAndObsVisibility));
            OnPropertyChanged(nameof(CanUseVisualPreviewTools));
            OnPropertyChanged(nameof(DeviceCount));
            OnPropertyChanged(nameof(TargetResolutionDisplay));
            OnPropertyChanged(nameof(TargetFpsDisplay));
            OnPropertyChanged(nameof(AudioDetailDisplay));
            MediaCastStopCommand.NotifyCanExecuteChanged();
        }
        // Select the virtual source when a cast first arrives, but do not take
        // the selection back from the user when the sender later publishes a
        // new Play request (for example after Pause/Seek or changing videos).
        if (isNewSession)
            SetSelectedDevice(_mediaCastDevice, updateDriverStatus: false);
        _mediaCastWidth = _mediaCastHeight = 0;
        _mediaCastAudioEnabled = _mediaCastPlaybackVolume > 0;
        if (IsMediaCastSelected)
        {
            OnPropertyChanged(nameof(PlaybackVolume));
            OnPropertyChanged(nameof(PlayAudio));
        }
        if (IsMediaCastSelected) ApplyMediaCastStatistics();
        NotifyMediaOutputStateChanged();
    }

    internal void SetMediaCastOutputProviders(
        Func<uint, uint, Nv12VideoFrame?>? nv12FrameProvider,
        Func<uint, uint, VideoFrame?>? videoFrameProvider,
        Func<ulong, AudioPacket?>? audioPacketProvider)
    {
        _mediaCastNv12FrameProvider = nv12FrameProvider;
        _mediaCastVideoFrameProvider = videoFrameProvider;
        _mediaCastAudioPacketProvider = audioPacketProvider;
        NotifyMediaOutputStateChanged();
    }

    // MediaOutputService and VirtualCameraService pass the raw ulong handle
    // (CurrentSessionHandle) back into the frame providers. Resolve it to the
    // owning SafeHandle so the native call goes through the SafeHandle path.
    private NativeSessionHandle? FindSessionHandleByRaw(ulong rawHandle)
    {
        if (rawHandle == 0) return null;
        foreach (var state in _sessions.Values)
        {
            if (state.Handle?.RawHandle == rawHandle) return state.Handle;
        }
        return null;
    }

    private MediaOutputService CreateMediaOutputService()
    {
        var reader = _core.CreateOutputReader();
        return new MediaOutputService(
            (handle, width, height) => GetOutputNv12Frame(reader, handle, width, height),
            (handle, afterSequence) => GetOutputAudioPacket(reader, handle, afterSequence),
            (handle, width, height) => reader.GetVideoFrame(FindSessionHandleByRaw(handle),
                width, height, includeContentTime: true));
    }

    private Nv12VideoFrame? GetOutputNv12Frame(NativeOutputReader reader, ulong handle, uint width,
        uint height) => handle == MediaCastOutputHandle
            ? _mediaCastNv12FrameProvider?.Invoke(width, height)
            : reader.GetVideoFrame(FindSessionHandleByRaw(handle), width, height);

    private VideoFrame? GetOutputVideoFrame(ulong handle, uint width,
        uint height) => handle == MediaCastOutputHandle
            ? _mediaCastVideoFrameProvider?.Invoke(width, height)
            : _core.GetDeviceOutputFrame(FindSessionHandleByRaw(handle), width, height);

    private VideoFrame? GetVirtualCameraFrame(ulong handle, uint width, uint height)
    {
        try { return GetOutputVideoFrame(handle, width, height); }
        catch (ObjectDisposedException) when (_virtualCamera.SessionHandle != handle) { return null; }
    }

    private long? GetVirtualCameraTimestamp(ulong handle)
    {
        if (handle == MediaCastOutputHandle) return null;
        try { return _core.GetDeviceSessionLatestFrameTimestamp(FindSessionHandleByRaw(handle)); }
        catch (ObjectDisposedException) when (_virtualCamera.SessionHandle != handle) { return null; }
    }

    private AudioPacket? GetOutputAudioPacket(NativeOutputReader reader, ulong handle, ulong afterSequence) =>
        handle == MediaCastOutputHandle ? _mediaCastAudioPacketProvider?.Invoke(afterSequence) :
            reader.GetAudioPacket(FindSessionHandleByRaw(handle), afterSequence);

    internal void UpdateMediaCastStatistics(uint width, uint height, bool audioEnabled)
    {
        if (!_isMediaCasting) return;
        var dimensionsChanged = width > 0 && height > 0 &&
            (width != _mediaCastWidth || height != _mediaCastHeight);
        if (width > 0 && height > 0)
        {
            _mediaCastWidth = width;
            _mediaCastHeight = height;
        }
        _mediaCastAudioEnabled = audioEnabled;
        if (dimensionsChanged)
            AddDiagnosticLog(AppLog.Event("media_cast_dimensions",
                ("size", $"{width}x{height}"), ("audio", audioEnabled)));
        if (IsMediaCastSelected) ApplyMediaCastStatistics();
    }

    internal void UpdateMediaCastAudioControls(bool enabled, double volume)
    {
        _mediaCastPlayAudio = enabled;
        _mediaCastPlaybackVolume = double.IsFinite(volume)
            ? Math.Clamp(volume * 100.0, 0, 100) : _mediaCastPlaybackVolume;
        _mediaCastAudioEnabled = enabled && _mediaCastPlaybackVolume > 0;
        if (!IsMediaCastSelected) return;
        OnPropertyChanged(nameof(PlayAudio));
        OnPropertyChanged(nameof(PlaybackVolume));
        ApplyMediaCastStatistics();
    }

    internal void EndMediaCast()
    {
        if (!_isMediaCasting) return;
        if (HasOutputFor(DeviceViewModel.MediaCastUdid))
            _ = StopMediaOutputForSessionAsync(DeviceViewModel.MediaCastUdid);
        AddDiagnosticLog(AppLog.Event("media_cast_end",
            ("selection", AppLog.Device(SelectedDevice?.Udid)),
            ("size", $"{_mediaCastWidth}x{_mediaCastHeight}"),
            ("audio", _mediaCastAudioEnabled)));
        _isMediaCasting = false;
        OnPropertyChanged(nameof(IsMediaCasting));
        OnPropertyChanged(nameof(PreviewAndObsVisibility));
        OnPropertyChanged(nameof(CanUseVisualPreviewTools));
        OnPropertyChanged(nameof(TargetResolutionDisplay));
        OnPropertyChanged(nameof(TargetFpsDisplay));
        OnPropertyChanged(nameof(AudioDetailDisplay));
        MediaCastStopCommand.NotifyCanExecuteChanged();

        var restore = SelectedDevice is { IsMediaCast: false } current
            ? current
            : Devices.FirstOrDefault(device => !device.IsMediaCast &&
                DeviceViewModel.UdidEquals(device.Udid, _selectionBeforeMediaCast))
            ?? Devices.FirstOrDefault(device => !device.IsMediaCast);
        SetSelectedDevice(restore, updateDriverStatus: false);
        if (_mediaCastDevice is not null && Devices.Remove(_mediaCastDevice))
            OnPropertyChanged(nameof(DeviceCount));
        _selectionBeforeMediaCast = null;
        _mediaCastWidth = _mediaCastHeight = 0;
        NotifyMediaOutputStateChanged();
        if (restore is null || !HasCaptureSession) ResetPreviewState();
        else if (_lastCaptureStatus is { } status &&
            _lastCaptureStatusHandle == CurrentSessionHandle) ApplyCachedCaptureStatus(status);
    }

    private void ApplyMediaCastStatistics()
    {
        UpdatePreviewRate(-1, 0, 0);
        Resolution = _mediaCastWidth > 0 && _mediaCastHeight > 0
            ? $"{_mediaCastWidth}×{_mediaCastHeight}" : NoStatistic;
        if (_sourceVideoWidth != _mediaCastWidth || _sourceVideoHeight != _mediaCastHeight)
        {
            _sourceVideoWidth = _mediaCastWidth;
            _sourceVideoHeight = _mediaCastHeight;
            OnPropertyChanged(nameof(SourceVideoWidth));
            OnPropertyChanged(nameof(SourceVideoHeight));
            OnPropertyChanged(nameof(BluetoothDeviceOrientationDisplay));
        }
        FpsDisplay = LocalizationService.Format("MediaCastFpsDisplayFormat", MediaCastReceiverController.AdvertisedFrameRate);
        LatencyDisplay = LocalizationService.Get("MediaCastNetworkStream");
        AudioDisplay = LocalizationService.Get(_mediaCastAudioEnabled
            ? "MediaCastAudioActive" : "MediaCastAudioMuted");
        CaptureStatus = LocalizationService.Get("MediaCastDeviceActive");
    }

    internal void ReportMediaCastPlayback(ulong commandId,
        double duration, double position, double rate,
        MediaCastPlaybackStatus status = MediaCastPlaybackStatus.Unknown)
    {
        var accepted = _core.SetMediaCastPlaybackState(commandId, duration, position, rate, status);
        if (!accepted)
            AddDiagnosticLog(AppLog.Event("media_playback_state_rejected",
                ("command", commandId), ("duration", duration.ToString("F3")),
                ("position", position.ToString("F3")), ("rate", rate.ToString("F2")),
                ("state", status)));
    }

    internal void RequestMediaCastStop(bool allowInactive = false)
    {
        if (!IsMediaCasting && !allowInactive) return;
        AddDiagnosticLog(AppLog.Event("media_stop_requested", ("source", "ui")));
        try
        {
            var result = _core.RequestMediaCastStop();
            AddDiagnosticLog(AppLog.Event("media_stop_request_result",
                ("success", result.Success), ("message", result.Message)));
            if (!result.Success)
                AddUiLog(LocalizationService.Format(
                    "MediaCastStopRequestFailedFormat", result.Message));
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("media_stop_request_failed",
                ("error", AppLog.Error(error))));
            AddUiLog(LocalizationService.Format(
                "MediaCastStopRequestFailedFormat", AppLog.Error(error.Message)));
        }
        finally
        {
            // Local playback must still stop when the receiver process exits
            // between the click and the IPC write.
            try { MediaCastStopRequested?.Invoke(); }
            catch (Exception error)
            {
                AddDiagnosticLog(AppLog.Event("media_local_stop_failed",
                    ("error", AppLog.Error(error))));
            }
        }
    }

    internal void AddUiLog(string message)
    {
        var safeMessage = AppLog.Message(message);
        if (string.IsNullOrWhiteSpace(safeMessage)) return;
        DiagnosticLogger.Info("ui", "action", ("message", safeMessage));
        try { _ = _core.WriteLog($"action {safeMessage}"); }
        catch (Exception error)
        {
            DiagnosticLogger.ExceptionOnce("native-ui-log", "logging",
                "native_ui_write_failed", error);
        }
        AddLogLine($"{DateTime.Now:HH:mm:ss.fff} [UI] {safeMessage}");
        PublishLogText();
    }

    internal void AddDiagnosticLog(string message)
    {
        var safeMessage = AppLog.Message(message);
        if (!string.IsNullOrWhiteSpace(safeMessage))
        {
            DiagnosticLogger.Info("application", "diagnostic",
                ("message", safeMessage));
            try { _ = _core.WriteLog($"diagnostic {safeMessage}"); }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("native-diagnostic-log", "logging",
                    "native_diagnostic_write_failed", error);
            }
        }
    }

    internal bool IsDeviceAudioEnabled(string udid) =>
        _sessions.TryGet(udid, out var state) &&
        state.HasSession && state.PlayAudio;

    internal int ActiveDeviceSessionCount =>
        _sessions.Values.Count(state => state.HasSession);

    internal (bool Success, string Message) SetDeviceAudioEnabled(string udid, bool enabled)
    {
        if (!_sessions.TryGet(udid, out var state) || !state.HasSession)
            return (false, LocalizationService.Get("StatusWaitingDevice"));

        // Capture the handle locally; StopAndDestroyAsync may null it
        // between the HasSession check and this use.
        var h = state.Handle;
        if (h is null || h.IsInvalid)
            return (false, LocalizationService.Get("StatusWaitingDevice"));

        var result = InvokeDeviceSetting(() => _core.SetDeviceAudioEnabled(h, enabled));
        if (!result.Success) return result;

        state.PlayAudio = enabled;
        RememberPreviewAudio(state, enabled);
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
        {
            Set(ref _playAudio, enabled, nameof(PlayAudio));
        }
        SetSettingsStatus(enabled ? "AudioPlaybackEnabled" : "AudioPlaybackMuted");
        return (true, LocalizationService.Get(
            enabled ? "AudioPlaybackEnabled" : "AudioPlaybackMuted"));
    }

    internal (bool Success, string Message) MuteOtherDeviceSessions(string currentUdid)
    {
        var otherIds = IndependentWindowAudioPolicy.GetOtherDeviceIds(currentUdid,
            _sessions.Entries.Where(pair => pair.Value.HasSession)
                .Select(pair => pair.Key));
        foreach (var udid in otherIds)
        {
            var result = SetDeviceAudioEnabled(udid, false);
            if (!result.Success) return result;
        }
        return (true, LocalizationService.Get("IndependentWindowOtherWindowsMuted"));
    }

    internal async Task<(bool Success, ulong Handle, bool Created, string Message)> StartBackgroundSessionAsync(
        DeviceViewModel device, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_disposed)
            return (false, 0, false, LocalizationService.Get("CaptureStopped"));

        if (device.IsPairedNetwork)
        {
            if (_sessions.Get(device.Udid) is { HasSession: true, IsStopping: false, Handle: { } existingHandle } &&
                !IsSessionLifecycleOperationInProgress(device.Udid))
                return (true, existingHandle.RawHandle, false, string.Empty);
            try
            {
                if (!await StartPairedNetworkSessionAsync(device, cancellation))
                    return (false, 0, false, LocalizationService.Get("StatusWaiting"));
                var current = _sessions.Get(device.Udid);
                return (current?.HasSession == true, current?.Handle?.RawHandle ?? 0,
                    current?.HasSession == true, string.Empty);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                DiagnosticLogger.Exception("capture", "coredevice_mirror_start_failed", error,
                    ("device", AppLog.Device(device.Udid)));
                return (false, 0, false, CoreDeviceMirrorFailureMessage(error));
            }
        }

        var operation = Stopwatch.StartNew();
        AddDiagnosticLog(AppLog.Event("independent_session_begin",
            ("device", AppLog.Device(device.Udid)),
            ("kind", device.IsWireless ? "wireless" : "wired")));

        // Reusing an active session must not enumerate USB again. During
        // QuickTime capture the device can temporarily disappear from normal
        // enumeration even though its existing native handle remains valid.
        await _coreGate.WaitAsync(cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (_disposed)
                return (false, 0, false, LocalizationService.Get("CaptureStopped"));
            if (_sessions.TryGet(device.Udid, out var existing) && existing.HasSession)
            {
                AddDiagnosticLog(AppLog.Event("independent_session_reused",
                    ("device", AppLog.Device(device.Udid)),
                    ("handle", AppLog.Handle(existing.Handle?.RawHandle ?? 0)),
                    ("elapsed_ms", operation.ElapsedMilliseconds)));
                return (true, existing.Handle?.RawHandle ?? 0, false, string.Empty);
            }
            if (TryGetUsbRestoreRecoveryMessage(device, out var recoveryMessage))
            {
                AddDiagnosticLog(AppLog.Event("independent_session_blocked",
                    ("device", AppLog.Device(device.Udid)),
                    ("reason", "usb_restore_reenumeration_required")));
                return (false, 0, false, CaptureErrorGuidance.WithFailureDetails(recoveryMessage,
                    CaptureFailureStage.SessionTeardown, (int)NativeResult.UsbConfigurationRestoreWarning));
            }
            var preflight = await EnsureSourceReadyAsync(device, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!preflight.Success)
            {
                AddDiagnosticLog(AppLog.Event("independent_session_preflight_failed",
                    ("device", AppLog.Device(device.Udid)),
                    ("elapsed_ms", operation.ElapsedMilliseconds),
                    ("failure_kind", preflight.FailureKind),
                    ("failure_stage", preflight.FailureStage),
                    ("error_code", preflight.ErrorCode),
                    ("message", preflight.Message)));
                var message = preflight.ErrorCode == 0
                    ? preflight.Message
                    : CaptureErrorGuidance.StartFailureMessage(
                        preflight.ErrorCode, preflight.Message,
                        preflight.FailureKind, preflight.FailureStage);
                return (false, 0, false, message);
            }
            var state = GetOrCreateIndependentDeviceState(device);
            var startSettings = CaptureSessionStartSettings(state);
            if (state.IsStarting || state.IsStopping)
                return (false, 0, false, LocalizationService.Get("StatusWaiting"));
            state.IsStarting = true;
            NativeSessionCreateResult result;
            try
            {
                result = await _sessions.CreateAsync(() => CreateSession(device, startSettings), cancellation);
            }
            catch (UsbConfigurationRestoreWarningException)
            {
                _usbRestoreRecovery.MarkRecoveryRequired(device.Udid);
                throw;
            }
            finally
            {
                state.IsStarting = false;
            }
            _sessions.SetHandle(state, result.Success ? result.Handle : null);
            if (result.Success) state.MarkVideoSettingsApplied(
                startSettings.RenderWidth, startSettings.RenderHeight,
                startSettings.FrameRate, startSettings.DecoderPreference,
                startSettings.Brightness, startSettings.Contrast,
                startSettings.Saturation, startSettings.Gamma);
            AddDiagnosticLog(AppLog.Event("independent_session_result",
                ("device", AppLog.Device(device.Udid)),
                ("success", result.Success), ("created", result.Success),
                ("handle", AppLog.Handle(result.Handle?.RawHandle ?? 0)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error_code", result.ErrorCode),
                ("message", result.Message)));
            if (result.Success && device.IsWireless)
                _sessions.SetWirelessPaused(device.Udid, false);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
            {
                IsCapturing = result.Success;
                _activeCaptureUdid = result.Success ? device.Udid : null;
                NotifyCaptureSessionChanged();
                NativeCore.SelectPreviewSession(state.Handle);
                OnPropertyChanged(nameof(CurrentSessionHandle));
            }
            return (result.Success, result.Handle?.RawHandle ?? 0, result.Success,
                result.Success ? result.Message :
                    CaptureErrorGuidance.StartFailureMessage(result.ErrorCode, result.Message));
        }
        finally { _coreGate.Release(); }
    }

    // A wired control bridge claims the usbmux interface of the QuickTime USB
    // configuration. Stopping the mirror while that claim is alive leaves the
    // device stuck between configurations, forcing the teardown fallback to
    // issue a second disconnecting vendor request; iOS answers the resulting
    // double re-enumeration with a new Trust-This-Computer prompt. Retire the
    // control bridge first so the capture teardown observes a clean
    // transition back to the normal configuration.
    private async Task DisableWiredControlForCaptureTeardownAsync(string udid)
    {
        if (_sessions.Get(udid)?.ExternalCapture is CoreDeviceCaptureFeed) return;
        // An AirPlay mirror can own the wired bridge to this physical USB
        // device. Include startup/recovery, and leave Wi-Fi-only routes alone.
        var controls = _deviceControls.Values.Where(control =>
            (DeviceViewModel.UdidEquals(control.DeviceUdid, udid) ||
             DeviceViewModel.UdidEquals(control.AppleUdid, udid)) &&
            (control.WiredEnabled || control.WiredBridge is not null ||
             (!control.RequestedWireless && (control.Starting || control.Stopping))))
            .ToArray();
        foreach (var control in controls)
        {
            await DisableUsbControlAsync(control);
            if (control.WiredBridge is not null)
                throw new InvalidOperationException(LocalizationService.Get("ReverseControlStopFailureAdvice"));
        }
    }

    internal async Task StopDeviceSessionAsync(string udid, ulong expectedHandle = 0,
        bool preserveIfSelected = false, bool pauseWireless = false, bool sourceInterrupted = false)
    {
        if (_disposed) return;
        var operation = Stopwatch.StartNew();
        AddDiagnosticLog(AppLog.Event("independent_session_stop_begin",
            ("device", AppLog.Device(udid)),
            ("expected", AppLog.Handle(expectedHandle)),
            ("preserve_selected", preserveIfSelected)));
        await _coreGate.WaitAsync();
        DeviceCaptureState? state = null;
        try
        {
            if (_disposed || !_sessions.TryGet(udid, out state) || !state.HasSession ||
                expectedHandle != 0 && state.Handle?.RawHandle != expectedHandle)
                return;
            if (preserveIfSelected && !IsInteractiveTrayMode &&
                DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
                return;
            if (pauseWireless && DeviceViewModel.IsWirelessUdid(udid))
                _sessions.SetWirelessPaused(udid, true);
            if (!sourceInterrupted && !DeviceViewModel.IsWirelessUdid(udid))
                _usbAutoMirroring.Stop(udid);
            await StopMediaOutputForSessionAsync(state.Udid, preserveVirtualCamera: sourceInterrupted);
            await DisableWiredControlForCaptureTeardownAsync(state.Udid);
            await _sessions.StopAndDestroyAsync(state);
            AddDiagnosticLog(AppLog.Event("independent_session_stop_complete",
                ("device", AppLog.Device(udid)),
                ("elapsed_ms", operation.ElapsedMilliseconds), ("success", true)));
        }
        catch (UsbConfigurationRestoreWarningException warning)
        {
            _usbRestoreRecovery.MarkRecoveryRequired(udid);
            AddDiagnosticLog(AppLog.Event("independent_session_stop_complete",
                ("device", AppLog.Device(udid)),
                ("elapsed_ms", operation.ElapsedMilliseconds), ("success", true),
                ("usb_restore_confirmed", false),
                ("warning_code", warning.ErrorCode),
                ("warning", AppLog.Message(warning.Message))));
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("independent_session_stop_failed",
                ("device", AppLog.Device(udid)),
                ("elapsed_ms", operation.ElapsedMilliseconds),
                ("error", AppLog.Error(error))));
            throw;
        }
        finally
        {
            if (state is not null && !state.HasSession)
                ClearSelectedSessionState(udid);
            _coreGate.Release();
        }
    }

    internal Func<VideoFrame?> CreateDeviceScreenshotCapture(string source, uint width = 0, uint height = 0,
        bool includeOrientation = false)
    {
        var handle = _sessions.Get(source)?.Handle;
        return () => ReadDeviceScreenshot(source, handle, width, height, includeOrientation);
    }

    private VideoFrame? ReadDeviceScreenshot(string source, NativeSessionHandle? handle, uint width = 0, uint height = 0,
        bool includeOrientation = false)
    {
        bool Current() => !_disposed && handle is { IsClosed: false, IsInvalid: false } &&
            ReferenceEquals(_sessions.Get(source)?.Handle, handle);

        if (!Current()) return null;
        try
        {
            var frame = _core.GetDeviceOutputFrame(handle, width, height, owned: true, includeOrientation: includeOrientation);
            return Current() ? frame : null;
        }
        catch (ObjectDisposedException) when (!Current()) { return null; }
    }

    internal bool CanCopyDeviceScreenText(string source, ulong handle) => handle != 0 &&
        GetDeviceSessionHandle(source) == handle && _sessions.Get(source) is { VideoProtected: false };

    private void AddLogLine(string line)
    {
        _visibleLogLines.Enqueue(line);
        while (_visibleLogLines.Count > 240) _visibleLogLines.Dequeue();
    }

    private void PublishLogText() => LogText = _visibleLogLines.Count == 0
        ? LocalizationService.Get("StatusWaitingLog")
        : string.Join(Environment.NewLine, _visibleLogLines);

    private void ClearVisibleLog()
    {
        _visibleLogLines.Clear();
        LogText = LocalizationService.Get("LogViewCleared");
    }

    private void ApplyCachedCaptureStatus(NativeCaptureStatus status)
    {
        // Repainting the UI after a selection or language change supplies
        // no new evidence about the active display.
        if (status.Width > 0 && status.Height > 0 &&
            CurrentDeviceSession?.SourceGeometry is { Width: > 0, Height: > 0 } latest)
            (status.Width, status.Height) = latest;
        ApplyCaptureStatusCore(status, live: false);
    }

    private void ApplyCaptureStatus(NativeCaptureStatus status) => ApplyCaptureStatusCore(status, live: true);

    private void ApplyCaptureStatusCore(NativeCaptureStatus status, bool live)
    {
        if (CurrentDeviceSession is { } capture)
        {
            if (live) ObserveCaptureSession(capture, status);
            capture.MirrorPaused = status.Message == "AirPlay video paused";
            capture.PausedHandle = capture.MirrorPaused ? capture.Handle?.RawHandle : null;
        }
        Set(ref _wirelessVideoStalled,
            IsWirelessSelected && status.Message == "AirPlay video stalled",
            nameof(CaptureWarningVisibility));
        Set(ref _usbOrientationWarning, status.HasUsbOrientationWarning,
            nameof(UsbOrientationWarningVisibility));
        UpdateVideoOutputStatus();
        _lastCaptureStatus = status;
        _lastCaptureStatusHandle = CurrentSessionHandle;
        var statusChanged = _lastLoggedCaptureHandle != CurrentSessionHandle ||
            _lastLoggedCaptureState != status.State;
        if (statusChanged)
        {
            _lastLoggedCaptureHandle = CurrentSessionHandle;
            _lastLoggedCaptureState = status.State;
            AddDiagnosticLog(AppLog.Event("capture_state",
                ("device", AppLog.Device(SelectedDevice?.Udid)),
                ("handle", AppLog.Handle(CurrentSessionHandle)),
                ("state", status.State),
                ("size", $"{status.Width}x{status.Height}"),
                ("fps", status.Fps.ToString("F2")),
                ("latency_ms", status.LatencyMs.ToString("F1")),
                ("video_frames", status.VideoFrames),
                ("audio_packets", status.AudioPackets),
                ("failure_kind", status.FailureKind),
                ("failure_stage", status.FailureStage),
                ("error_code", status.ErrorCode),
                ("message", status.Message)));
        }
        var audioOnlyAirPlay = IsWirelessSelected && status.State == CaptureState.Streaming && status.AudioSampleRate > 0 &&
            status.Width == 0 && status.Height == 0;
        SetAudioOnlyAirPlay(audioOnlyAirPlay);
        var protection = ProtectedContentStatus.Parse(status.Message,
            status.AudioSampleRate, status.AudioChannels);
        var protectedVideo = !audioOnlyAirPlay && protection.IsProtected;
        if (CurrentDeviceSession is { } currentState)
        {
            ObserveAutomaticUsbStreaming(currentState, status);
            ObserveUsbCameraStart(currentState, status);
            ObserveUsbAudioFlow(currentState, status);
            protection = protection with { IsProtected = protectedVideo };
            UpdateProtectionState(currentState, protection);
            UpdateUsbOrientationWarning(currentState, status);
            ObserveMirroringVideo(currentState, status);
            if (live) TryStartMirroringControl(currentState, status);
        }
        var captureActive = IsActiveCaptureState(status.State);
        if (captureActive && !audioOnlyAirPlay && !protectedVideo && !IsMediaCastSelected)
        {
            var sample = NativeCore.PreviewRate(CurrentSessionHandle, MainPreviewHandle?.Invoke() ?? 0);
            UpdatePreviewRate(sample.Fps, sample.Mode, sample.Target);
        }
        else UpdatePreviewRate(-1, 0, 0);
        IsCapturing = captureActive;
        if (!captureActive && status.State is CaptureState.Idle or CaptureState.Stopped or CaptureState.Error)
            _activeCaptureUdid = null;
        if (status.State is not CaptureState.Idle || SelectedDevice is null)
            CaptureStatus = GetCaptureStatusText(status, IsWirelessSelected) +
                (status.Message == "AirPlay video paused" && CanWakeScreen(SelectedDevice?.Udid)
                    ? " · " + LocalizationService.Get("WakeNow") : "");
        if (CurrentDeviceSession is { ErrorShown: false, Handle: { } failedHandle } failedSession &&
            (status.State == CaptureState.Error ||
             status.State == CaptureState.Stopped && (CanAutomaticallyRecoverUsbCapture(failedSession, status) ||
                 IsWaitingVirtualCameraSource(failedSession))))
        {
            failedSession.ErrorShown = true;
            var sessionClosedWarning = CaptureErrorGuidance.IsDeviceSessionClosedWarning(status) &&
                !CanAutomaticallyRecoverUsbCapture(failedSession, status);
            var errorTitle = LocalizationService.Format(
                sessionClosedWarning
                    ? "DeviceSessionClosedWarningTitleFormat"
                    : "DeviceCaptureErrorTitleFormat",
                SelectedDevice?.DisplayName ?? LocalizationService.Get("CaptureError"));
            var failure = CaptureErrorGuidance.Notice(status);
            if (sessionClosedWarning)
            {
                ShowDeviceSessionClosedWarningThenRelease(
                    failedSession, failedHandle, status, errorTitle, failure.Message);
            }
            else
            {
                _ = ReleaseSelectedFailedSessionAsync(
                    failedSession, failedHandle, status, errorTitle, failure.Message);
            }
        }
        if (status.HasDisplayGeometry)
            SetSourceDimensions(status.Width, status.Height, captureActive && !audioOnlyAirPlay);
        else Resolution = NoStatistic;
        if (status.HasDisplayGeometry && SelectedDevice is { } selected)
        {
            if (live)
            {
                if (CurrentDeviceSession is { } state)
                    state.SourceGeometry = (status.Width, status.Height);
                _ = UpdateCoreDeviceControlPreviewAsync(selected.Udid, status.Width, status.Height);
            }
            DeviceVideoSizeChanged?.Invoke(selected.Udid, status.Width, status.Height);
        }
        FpsDisplay = captureActive && !audioOnlyAirPlay && status.Fps > 0 ? $"{status.Fps:F1}" : NoStatistic;
        LatencyDisplay = captureActive && status.LatencyMs > 0 ? $"{status.LatencyMs:F1}" : NoStatistic;
        AudioDisplay = captureActive && status.AudioSampleRate > 0
            ? $"{status.AudioSampleRate / 1000.0:0.#} · {(status.AudioChannels > 0 ? status.AudioChannels.ToString() : NoStatistic)}"
            : NoStatistic;
        ProtectedAudioDisplay = protection.AudioDisplay;
        EvaluateWirelessStall(status);
    }

    private void SetSourceDimensions(uint width, uint height, bool showResolution)
    {
        var changed = width != _sourceVideoWidth || height != _sourceVideoHeight;
        _sourceVideoWidth = width;
        _sourceVideoHeight = height;
        Resolution = showResolution ? $"{width}×{height}" : NoStatistic;
        if (!changed) return;
        OnPropertyChanged(nameof(SourceVideoWidth));
        OnPropertyChanged(nameof(SourceVideoHeight));
        OnPropertyChanged(nameof(BluetoothDeviceOrientationDisplay));
    }

    private void EvaluateWirelessStall(NativeCaptureStatus status)
    {
        var state = CurrentDeviceSession;
        var handle = CurrentSessionHandle;
        if (!IsWirelessSelected || state is null || handle == 0 ||
            status.State != CaptureState.Streaming)
        {
            _wirelessStallRecovery.Reset();
            return;
        }

        var timestamp = _core.GetDeviceSessionLatestFrameTimestamp(FindSessionHandleByRaw(handle));
        var action = _wirelessStallRecovery.Observe(handle, status, timestamp,
            DateTimeOffset.UtcNow);
        if (action == WirelessStallRecoveryAction.None) return;

        AddDiagnosticLog(AppLog.Event("wireless_stall_detected",
            ("device", AppLog.Device(state.Udid)),
            ("handle", AppLog.Handle(handle)),
            ("action", action),
            ("size", $"{status.Width}x{status.Height}"),
            ("fps", status.Fps.ToString("F2")),
            ("latency_ms", status.LatencyMs.ToString("F1")),
            ("video_frames", status.VideoFrames),
            ("latest_timestamp", timestamp),
            ("attempt", _wirelessStallRecovery.RecoveryAttempts)));

        if (action == WirelessStallRecoveryAction.RefreshPreview)
        {
            var refreshed = NativeCore.ForceDevicePreviewRefresh(handle);
            AddDiagnosticLog(AppLog.Event("wireless_orientation_recovery_attempt",
                ("device", AppLog.Device(state.Udid)),
                ("handle", AppLog.Handle(handle)),
                ("operation", "preview_refresh"), ("success", refreshed)));
            return;
        }

        lock (_wirelessRecoveryInFlight)
        {
            if (!_wirelessRecoveryInFlight.Add(handle)) return;
        }
        _ = RecoverWirelessSessionAsync(state.Udid, handle);
    }

    private async Task RecoverWirelessSessionAsync(string udid, ulong expectedHandle)
    {
        var recoveryAnnounced = false;
        try
        {
            AddDiagnosticLog(AppLog.Event("wireless_orientation_recovery_attempt",
                ("device", AppLog.Device(udid)),
                ("handle", AppLog.Handle(expectedHandle)),
                ("operation", "session_restart")));
            var device = Devices.FirstOrDefault(candidate =>
                DeviceViewModel.UdidEquals(candidate.Udid, udid));
            if (device is null || !_sessions.TryGet(udid, out var state) ||
                state.Handle?.RawHandle != expectedHandle || !device.IsWireless)
                return;

            DeviceSessionRecoveryStateChanged?.Invoke(udid, true);
            recoveryAnnounced = true;
            await StopDeviceSessionAsync(udid, expectedHandle, sourceInterrupted: true);
            if (_disposed) return;
            var result = await StartBackgroundSessionAsync(device);
            AddDiagnosticLog(AppLog.Event("wireless_orientation_recovery_result",
                ("device", AppLog.Device(udid)),
                ("old_handle", AppLog.Handle(expectedHandle)),
                ("new_handle", AppLog.Handle(result.Handle)),
                ("success", result.Success),
                ("message", result.Message)));
            if (!result.Success)
                AddUiLog(AppLog.Event("wireless recovery failed",
                    ("device", AppLog.Device(udid)),
                    ("message", result.Message)));
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("wireless_orientation_recovery_result",
                ("device", AppLog.Device(udid)),
                ("old_handle", AppLog.Handle(expectedHandle)),
                ("success", false), ("error", AppLog.Error(error))));
        }
        finally
        {
            if (recoveryAnnounced)
                DeviceSessionRecoveryStateChanged?.Invoke(udid, false);
            lock (_wirelessRecoveryInFlight) _wirelessRecoveryInFlight.Remove(expectedHandle);
        }
    }

    private async Task ReleaseSelectedFailedSessionAsync(
        DeviceCaptureState state, NativeSessionHandle expectedHandle, NativeCaptureStatus status,
        string errorTitle, string errorBody)
    {
        if (await HandleFailedCaptureAsync(state, expectedHandle, status)) return;

        // A modal prompt must never own the lifetime of a failed USB session.
        // Stop and destroy first so an unattended error dialog cannot retain
        // device handles or delay Windows shutdown.
        await ShowCaptureErrorNoticeAsync(errorTitle,
            new CaptureFailureNotice(errorBody, status.FailureStage, status.ErrorCode), state.Udid);
    }


    private void UpdateVideoOutputStatus()
    {
        var handle = CurrentSessionHandle;
        if (handle == 0 || SelectedDevice is null || SelectedDevice.IsMediaCast)
        {
            SetDecoderStatus(string.Empty, "Hidden");
            _lastVideoOutputSignature = null;
            return;
        }
        if (!_core.TryGetDeviceVideoOutputStatus(FindSessionHandleByRaw(handle), out var status))
        {
            SetDecoderStatus(LocalizationService.Get("DecoderStatusDetecting"),
                "Detecting");
            return;
        }

        var requestedDecoder = (DecoderPreference)Math.Min(
            status.RequestedDecoderPreference, 2U);
        var appliedDecoder = (DecoderPreference)Math.Min(
            status.AppliedDecoderPreference, 2U);
        var decoderState = status.DecoderSwitchState is
            DecoderSwitchState.Applied or DecoderSwitchState.Pending or
            DecoderSwitchState.Failed
                ? status.DecoderSwitchState
                : DecoderSwitchState.Pending;
        var runtimeMode = status.DecoderRuntimeMode is
            DecoderRuntimeMode.Hardware or DecoderRuntimeMode.Software or
            DecoderRuntimeMode.External
                ? status.DecoderRuntimeMode
                : DecoderRuntimeMode.Unknown;
        if (CurrentDeviceSession is { } state && state.Handle?.RawHandle == handle)
        {
            var wasPending = state.HasPendingVideoSettings;
            state.SynchronizeAppliedDecoderPreference(appliedDecoder);
            if (wasPending != state.HasPendingVideoSettings)
                RestoreSelectedSettingsStatus(state);
        }

        var signature = $"{handle}:{requestedDecoder}:" +
            $"{appliedDecoder}:{decoderState}:{runtimeMode}:" +
            $"{status.RequestedDecoderGeneration}:" +
            $"{status.AppliedDecoderGeneration}";
        if (!string.Equals(signature, _lastVideoOutputSignature,
                StringComparison.Ordinal))
        {
            _lastVideoOutputSignature = signature;
            AddDiagnosticLog(AppLog.Event("video_output_status",
                ("device", AppLog.Device(SelectedDevice?.Udid)),
                ("handle", AppLog.Handle(handle)),
                ("decoder_requested", requestedDecoder),
                ("decoder_applied", appliedDecoder),
                ("decoder_state", decoderState),
                ("decoder_runtime", runtimeMode),
                ("decoder_requested_generation", status.RequestedDecoderGeneration),
                ("decoder_applied_generation", status.AppliedDecoderGeneration)));
        }

        var decoderStatus = decoderState switch
        {
            DecoderSwitchState.Applied => LocalizationService.Format(
                "DecoderStatusAppliedFormat", DecoderPreferenceLabel(appliedDecoder),
                DecoderRuntimeModeLabel(runtimeMode)),
            DecoderSwitchState.Failed => LocalizationService.Format(
                "DecoderStatusFailedFormat", DecoderPreferenceLabel(appliedDecoder),
                DecoderRuntimeModeLabel(runtimeMode),
                DecoderPreferenceLabel(requestedDecoder)),
            _ => LocalizationService.Format("DecoderStatusPendingFormat",
                DecoderPreferenceLabel(appliedDecoder),
                DecoderPreferenceLabel(requestedDecoder),
                DecoderRuntimeModeLabel(runtimeMode)),
        };
        var tone = decoderState switch
        {
            DecoderSwitchState.Applied when runtimeMode != DecoderRuntimeMode.Unknown =>
                "Applied",
            DecoderSwitchState.Failed => "Failed",
            _ => "Pending",
        };
        SetDecoderStatus(decoderStatus, tone);
    }

    private void SetDecoderStatus(string text, string tone)
    {
        DecoderStatus = text;
        DecoderStatusTone = tone;
    }

    private void UpdateEnvironmentStatus(NativeEnvironmentInfo environment)
    {
        if (environment.CaptureMuxAvailable != 0)
        {
            EnvironmentStatus = LocalizationService.Get("EnvironmentReadyCapture");
            DriverState = LocalizationService.Get("DriverCaptureReady");
        }
        else if (environment.UsbDkBackendKnown != 0 &&
                 environment.UsbDkBackendAvailable != 0)
        {
            EnvironmentStatus = LocalizationService.Get("EnvironmentReadyUsbDk");
            DriverState = LocalizationService.Format("DriverLibUsbReadyFormat", environment.LibUsbVersion);
        }
        else if (environment.StandardMuxAvailable != 0)
        {
            EnvironmentStatus = LocalizationService.Get("EnvironmentReadyApple");
            DriverState = LocalizationService.Format("DriverAppleReadyFormat", environment.LibUsbVersion);
        }
        else
        {
            EnvironmentStatus = LocalizationService.Get("EnvironmentNeedsApple");
            DriverState = LocalizationService.Get("DriverNeedsApple");
        }
        ApplySelectedDriverState();
    }

    private void UpdateSelectedDriverStatus()
    {
        if (SelectedDevice?.IsPairedNetwork == true)
        {
            ApplySelectedDriverState();
            return;
        }
        if (IsWirelessSelected)
        {
            RefreshWirelessStatus();
            return;
        }
        if (SelectedDevice is not { IsMediaCast: false, IsPairedNetwork: false } selected) return;

        // Status refreshes run automatically at startup and every two seconds.
        // Keep them strictly in registry/SCM/SetupAPI territory: even a
        // read-only libusb0 enumeration enters the third-party kernel filter
        // and can bugcheck a machine with an incompatible driver stack. The
        // exact serial probe remains part of the explicit Start action below.
        _filterDriverStatus = _filterDriver.Inspect(selected.Udid);
        if (_lastEnvironment is { } environment)
            UpdateEnvironmentStatus(environment);
        else
            ApplySelectedDriverState();
    }

    private void ApplySelectedDriverState()
    {
        if (SelectedDevice is null) return;
        if (SelectedDevice.IsPairedNetwork)
        {
            DriverState = LocalizationService.Get("PairedNetworkOnline");
            return;
        }
        if (IsWirelessSelected)
        {
            DriverState = WirelessStatus;
            EnvironmentStatus = WirelessStatus;
            return;
        }
        DriverState = _filterDriverStatus.State switch
        {
            IPhoneFilterDriverState.Ready => LocalizationService.Format(
                "DriverDeviceFilterReadyFormat", _filterDriverStatus.InstalledVersion ?? "?"),
            IPhoneFilterDriverState.Provisional => LocalizationService.Format(
                "DriverDeviceFilterProvisionalFormat", _filterDriverStatus.InstalledVersion ?? "?"),
            IPhoneFilterDriverState.Missing => LocalizationService.Get("DriverDeviceFilterMissing"),
            IPhoneFilterDriverState.PendingRestart => LocalizationService.Get("DriverReplugRequired"),
            IPhoneFilterDriverState.InvalidStack => LocalizationService.Get("DriverInvalidAppleStack"),
            IPhoneFilterDriverState.UnsafeStack => LocalizationService.Get("DriverUnsafeAppleStack"),
            IPhoneFilterDriverState.Error => LocalizationService.Get("DriverFilterStateError"),
            _ => DriverState,
        };
    }

    private async Task<(bool Success, int ErrorCode,
        CaptureFailureKind FailureKind, string Message,
        CaptureFailureStage FailureStage)> EnsureSourceReadyAsync(
        DeviceViewModel device, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (device.IsPairedNetwork)
        {
            var message = LocalizationService.Get(CoreDeviceMirrorUnavailable(device) ?? "CoreDeviceMirrorFailed");
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid)) CaptureStatus = message;
            return (false, 0, CaptureFailureKind.None, message, CaptureFailureStage.None);
        }
        if (device.IsWireless)
        {
            if (!_wireless.IsAvailable || !_wireless.Running)
            {
                var message = _wireless.GetStatusText();
                if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
                    CaptureStatus = message;
                RefreshWirelessStatus();
                return (false, 0, CaptureFailureKind.Unknown, message, CaptureFailureStage.None);
            }

            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
                CaptureStatus = WirelessStatus;
            ApplySelectedDriverState();
            return (true, 0, CaptureFailureKind.None, WirelessStatus, CaptureFailureStage.None);
        }

        // Wireless devices return above and never enter the USB driver path.
        // Keep the UI preflight in registry/SCM territory. The native capture
        // start performs the one authoritative exact-device open after this
        // check; doing it here as well would enumerate the legacy filter twice
        // and could touch an already-streaming device in a multi-device setup.
        // A Windows-only row already carries the physical USB serial. An empty
        // Apple USBMux list affects pairing and metadata, but is not evidence
        // that the direct QuickTime USB backend cannot open that serial.
        var driverStatus = await Task.Run(() => _filterDriver.Inspect(device.Udid), cancellation)
            .WaitAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
        {
            _filterDriverStatus = driverStatus;
            ApplySelectedDriverState();
        }
        if (driverStatus.CanStartCapture)
        {
            if (device.State == ConnectionState.UsbPresentNoMux)
                AddDiagnosticLog(AppLog.Event("capture_start_direct_usb_without_mux",
                    ("device", AppLog.Device(device.Udid)), ("filter_state", driverStatus.State)));
            if (driverStatus.State == IPhoneFilterDriverState.UnsafeStack)
                AddUiLog(LocalizationService.Format("DriverSafetyWarningFormat", driverStatus.Diagnostic));
            return (true, 0, CaptureFailureKind.None, string.Empty, CaptureFailureStage.None);
        }
        var failure = driverStatus.State switch
        {
            IPhoneFilterDriverState.NoDevice => LocalizationService.Get("DriverReconnectPhone"),
            IPhoneFilterDriverState.PendingRestart => LocalizationService.Get("DriverReplugRequired"),
            IPhoneFilterDriverState.Missing => LocalizationService.Format("DriverExternalRequired", device.DisplayName),
            IPhoneFilterDriverState.InvalidStack => LocalizationService.Get("DriverInvalidAppleStack"),
            IPhoneFilterDriverState.UnsafeStack => LocalizationService.Get("DriverUnsafeAppleStack"),
            _ => LocalizationService.Get("DriverFilterStateError"),
        };
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
            CaptureStatus = failure;
        AddUiLog(LocalizationService.Format("DriverPreflightFormat", failure));
        AddDiagnosticLog(AppLog.Event("driver_preflight_failed", ("device", AppLog.Device(device.Udid)),
            ("filter_state", driverStatus.State), ("diagnostic", driverStatus.Diagnostic)));
        if (driverStatus.State is IPhoneFilterDriverState.PendingRestart or
            IPhoneFilterDriverState.Missing or IPhoneFilterDriverState.InvalidStack or
            IPhoneFilterDriverState.Error)
        {
            if (!IsAutomationBackground) OpenDriverManager(automatic: true);
        }
        var errorCode = driverStatus.State == IPhoneFilterDriverState.NoDevice
            ? (int)NativeResult.DeviceNotFound : (int)NativeResult.CaptureBackendUnavailable;
        var failureKind = driverStatus.State == IPhoneFilterDriverState.NoDevice
            ? CaptureFailureKind.UsbConnection
            : CaptureFailureKind.Driver;
        return (false, errorCode, failureKind, failure, CaptureFailureStage.UsbPreflight);
    }

    private bool TryGetUsbRestoreRecoveryMessage(DeviceViewModel device,
        out string message)
    {
        message = string.Empty;
        if (device.IsWireless || !_usbRestoreRecovery.IsBlocked(device.Udid))
            return false;
        message = LocalizationService.Get("CaptureUsbRestoreReplugRequired");
        return true;
    }

    private void ObserveUsbRestoreRecovery(bool enumerationCurrent, bool metadataCurrent)
    {
        if (enumerationCurrent) ObserveUsbRestoreInventory(_lastUsbDevices, metadataCurrent);
    }

    private void ObserveUsbRestoreInventory(IEnumerable<NativeDeviceInfo> inventory, bool metadataCurrent)
    {
        // Retained device cards and a deferred inventory cannot prove a USB
        // disappearance. Reappearance must also have a fresh readable tunnel,
        // rather than a Ready flag copied from the native metadata cache.
        var wired = inventory.Where(device => device.UsbConnected != 0 &&
            device.State != ConnectionState.UsbPresentNoMux).ToArray();
        foreach (var clearedDevice in _usbRestoreRecovery.Observe(
                     wired.Select(device => device.Udid),
                     metadataCurrent ? wired.Where(device => device.LockdownAccessible != 0)
                         .Select(device => device.Udid) : []))
        {
            AddDiagnosticLog(AppLog.Event("usb_restore_recovery_cleared",
                ("device", AppLog.Device(clearedDevice)),
                ("reason", "usb_management_channel_returned")));
        }
    }

    private bool OpenDriverManager(bool automatic = false)
    {
        var result = _driverManager.Launch();
        if (result.Success)
        {
            AddUiLog(LocalizationService.Get(automatic
                ? "DriverManagerOpenedAutomatically"
                : "DriverManagerOpened"));
            return true;
        }

        var failure = LocalizationService.Format("DriverManagerLaunchFailedFormat",
            result.Message);
        AddUiLog(failure);
        if (!automatic) CaptureStatus = failure;
        AppPromptWindow.Inform(LocalizationService.Get("DriverManagerTitle"), failure);
        return false;
    }

    private static string GetCaptureStatusText(NativeCaptureStatus status, bool wireless)
    {
        if (status.IsVideoFramePending)
            return LocalizationService.Get("CaptureWaitingFirstFrame");
        if (status.Message == "CoreDevice reconnecting")
            return LocalizationService.Get("CoreDeviceMirrorReconnecting");
        if (wireless && status.Message == "AirPlay video paused")
            return LocalizationService.Get("WirelessVideoPaused");
        if (wireless && status.Message == "AirPlay video reconnecting")
            return LocalizationService.Get("WirelessVideoReconnecting");
        if (wireless && status.Message == "AirPlay video stalled")
            return LocalizationService.Get("WirelessVideoStalled");
        if (status.State == CaptureState.Streaming &&
            ProtectedContentStatus.Parse(status.Message, status.AudioSampleRate,
                status.AudioChannels).IsProtected)
            return LocalizationService.Get("CaptureVideoProtected");
        if (wireless && status.AudioSampleRate > 0 &&
            status.Width == 0 && status.Height == 0)
            return LocalizationService.Get("WirelessMusicStreaming");
        if (status.State == CaptureState.Error)
            return CaptureErrorGuidance.StatusText(status);
        return LocalizationService.Get(status.State switch
        {
            CaptureState.Idle => "CaptureIdle",
            CaptureState.ActivatingUsb => wireless ? "WirelessStarting" : "CaptureActivating",
            CaptureState.WaitingForDevice => wireless ? "WirelessWaitingDevice" : "CaptureWaitingDevice",
            CaptureState.Handshaking => wireless ? "WirelessConnecting" : "CaptureHandshaking",
            CaptureState.Streaming => wireless ? "WirelessStreaming" : "CaptureStreaming",
            CaptureState.Stopping => wireless ? "WirelessStopping" : "CaptureStopping",
            CaptureState.Stopped => wireless ? "WirelessStopped" : "CaptureStopped",
            _ => "CaptureError",
        });
    }

    private void SetAudioOnlyAirPlay(bool value)
    {
        AirPlayMusic.Refresh(value ? SelectedDevice?.Udid : null);
        if (!Set(ref _isAudioOnlyAirPlay, value, nameof(IsAudioOnlyAirPlay))) return;
        NotifyMediaOutputStateChanged();
        OnPropertyChanged(nameof(CanUseVisualPreviewTools));
        OnPropertyChanged(nameof(TargetResolutionDisplay));
        OnPropertyChanged(nameof(TargetFpsDisplay));
        OnPropertyChanged(nameof(AudioDetailDisplay));
    }

    internal bool HasDeviceUsbOrientationWarning(string udid) =>
        _sessions.Get(udid)?.HasUsbOrientationWarning == true;

    private void UpdateUsbOrientationWarning(DeviceCaptureState state, NativeCaptureStatus status)
    {
        var warning = status.HasUsbOrientationWarning;
        if (state.HasUsbOrientationWarning != warning)
        {
            state.HasUsbOrientationWarning = warning;
            DeviceUsbOrientationWarningChanged?.Invoke(state.Udid, warning);
        }
        if (!status.UsbOrientationRetriesExhausted)
        {
            ClearUsbOrientationNotice(state.Udid);
            return;
        }
        if (_disposed || _usbOrientationNotices.ContainsKey(state.Udid)) return;

        var source = Devices.FirstOrDefault(device => DeviceViewModel.UdidEquals(device.Udid, state.Udid));
        var name = source?.DisplayName ?? LocalizationService.Get("UsbOrientationDevice");
        var originalHandle = state.Handle;
        var notice = CaptureStatusNoticeWindow.CreateUsbOrientationWarning(name, () =>
            source is not null && state.HasSession && state.Handle == originalHandle &&
            _sessions.Get(state.Udid) == state &&
            TrySetUsbProjectionMode(source, state, UsbProjectionModes.First(option => option.Mode == UsbProjectionMode.Demo)));
        _usbOrientationNotices.Add(state.Udid, notice);
        notice.Closed += (_, _) =>
        {
            // Remember dismissal until the same device recovers or the session ends.
            if (_usbOrientationNotices.GetValueOrDefault(state.Udid) == notice)
                _usbOrientationNotices[state.Udid] = null;
        };
        notice.Show();
    }

    private void ClearUsbOrientationNotice(string udid)
    {
        if (_usbOrientationNotices.Remove(udid, out var notice)) notice?.Close();
    }

    private void UpdateProtectionState(DeviceCaptureState state,
        ProtectedContentPresentation presentation)
    {
        if (!state.UpdateProtectionState(presentation.IsProtected,
                presentation.AudioActive, presentation.AudioSampleRate,
                presentation.AudioChannels))
            return;
        if (ReferenceEquals(state, CurrentDeviceSession))
        {
            OnPropertyChanged(nameof(IsVideoProtected));
            OnPropertyChanged(nameof(CanUseVisualPreviewTools));
            ProtectedAudioDisplay = presentation.AudioDisplay;
        }
        AddDiagnosticLog(AppLog.Event("protected_content_state",
            ("device", AppLog.Device(state.Udid)),
            ("handle", AppLog.Handle(state.Handle?.RawHandle ?? 0)),
            ("protected", presentation.IsProtected),
            ("audio_active", presentation.AudioActive),
            ("audio_rate", presentation.AudioSampleRate),
            ("audio_channels", presentation.AudioChannels)));
        PublishDeviceProtectionStateChanged(state.Udid, presentation);
    }

    private void PublishDeviceProtectionStateChanged(string udid,
        ProtectedContentPresentation presentation)
    {
        try { DeviceProtectionStateChanged?.Invoke(udid, presentation); }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("window", "protected_overlay_update_failed",
                error, ("device", AppLog.Device(udid)),
                ("protected", presentation.IsProtected));
        }
    }

    private void RefreshWirelessStatus()
    {
        WirelessStatus = _wireless.GetStatusText();
        ActiveWirelessReceiverName = _wireless.Ready ? _wireless.AppliedReceiverName : string.Empty;
        IsWirelessReceiverStarting = _wireless.Running && !_wireless.Ready;
        WirelessStatusTone = !_wireless.IsAvailable || _wireless.StartError is not null
            ? IPhoneMirror.UI.Controls.StatusTone.Error : _wireless.Ready
            ? IPhoneMirror.UI.Controls.StatusTone.Success : IPhoneMirror.UI.Controls.StatusTone.Info;
        if (_wirelessSettingsSaveFailed)
        {
            WirelessStatus = LocalizationService.Join(Environment.NewLine,
                [WirelessStatus, LocalizationService.Get("WirelessBackendSettingsSaveFailed")]);
            WirelessStatusTone = IPhoneMirror.UI.Controls.StatusTone.Error;
        }
        var signature = $"{_wireless.Backend}:{_wireless.AppliedBackend}:" +
            $"{_wireless.IsAvailable}:{_wireless.Running}:{_wireless.Ready}:" +
            $"{_wireless.AppliedProfile.Id}:{_wireless.AppliedProfile.FrameRate}:" +
            AppLog.Sanitize(_wireless.StartError);
        if (!string.Equals(_lastWirelessStatusSignature, signature,
                StringComparison.Ordinal))
        {
            _lastWirelessStatusSignature = signature;
            OnPropertyChanged(nameof(AppliedWirelessProfileDisplay));
            AddDiagnosticLog(AppLog.Event("wireless_receiver_state",
                ("backend", _wireless.Backend.ToString()),
                ("applied_backend", _wireless.AppliedBackend.ToString()),
                ("available", _wireless.IsAvailable),
                ("running", _wireless.Running),
                ("ready", _wireless.Ready),
                ("profile", _wireless.AppliedProfile.Label),
                ("error", AppLog.Error(_wireless.StartError))));
        }
        if (IsWirelessSelected) ApplySelectedDriverState();
    }

    private void RefreshMediaCastStatus()
    {
        MediaCastStatus = _mediaCast.GetStatusText();
        OnPropertyChanged(nameof(MediaCastStatusTone));
        var signature = $"{_mediaCast.SupportsCurrentWirelessBackend}:" +
            $"{_mediaCast.IsAvailable}:{_mediaCast.Running}:{_mediaCast.Ready}:" +
            AppLog.Sanitize(MediaCastStatus);
        if (!string.Equals(_lastMediaCastStatusSignature, signature,
                StringComparison.Ordinal))
        {
            _lastMediaCastStatusSignature = signature;
            AddDiagnosticLog(AppLog.Event("media_receiver_state",
                ("supports_wireless_backend", _mediaCast.SupportsCurrentWirelessBackend),
                ("available", _mediaCast.IsAvailable),
                ("running", _mediaCast.Running),
                ("ready", _mediaCast.Ready),
                ("error", AppLog.Error(MediaCastStatus))));
        }
    }

    private SessionStartSettings CaptureSessionStartSettings(
        DeviceCaptureState state) => new(
            state.RenderWidth,
            state.RenderHeight,
            state.FrameRate,
            _framesReady ? state.PreviewInterpolation : default,
            state.PlayAudio,
            state.Volume,
            state.AudioBuffer,
            state.SyncAudioPreview,
            state.AudioOnDevice,
            IsAdvancedMode ? state.AdvancedUsbWidth : 0,
            IsAdvancedMode ? state.AdvancedUsbHeight : 0,
            state.UsbProjectionMode,
            state.DecoderPreference,
            state.Brightness,
            state.Contrast,
            state.Saturation,
            state.Gamma);

    private NativeSessionCreateResult CreateSession(
        DeviceViewModel device, SessionStartSettings settings)
    {
        var created = device.IsWireless
            ? _core.CreateWirelessSession(device.Udid,
                settings.RenderWidth, settings.RenderHeight,
                (uint)settings.FrameRate, settings.PlayAudio,
                settings.Volume / 100.0)
            : _core.CreateDeviceSession(device.Udid,
                settings.RenderWidth, settings.RenderHeight,
                (uint)settings.FrameRate, settings.PlayAudio,
                settings.Volume / 100.0,
                settings.AdvancedUsbWidth, settings.AdvancedUsbHeight,
                (uint)settings.UsbProjectionMode,
                (uint)settings.DecoderPreference,
                1U);
        if (!created.Success) return created;
        var adjustments = device.IsWireless ? (Success: true, Message: string.Empty) :
            _core.SetDeviceImageAdjustments(created.Handle!, settings.Brightness, settings.Contrast,
                settings.Saturation, settings.Gamma);
        if (adjustments.Success && settings.Interpolation.Fps != 0)
            adjustments = _core.SetDeviceInterpolation(created.Handle!, settings.Interpolation);
        if (adjustments.Success && (settings.AudioBuffer != ProjectionAudioBuffer.Default ||
            settings.SyncAudioPreview || settings.AudioOnDevice))
            adjustments = InvokeDeviceSetting(() => _core.SetDeviceAudioPlaybackPreferences(created.Handle!,
                (uint)settings.AudioBuffer, settings.SyncAudioPreview, !device.IsWireless && settings.AudioOnDevice));
        if (adjustments.Success) return created;
        try { _core.StopDeviceSession(created.Handle!); }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("capture", "failed_session_rollback_stop",
                error, ("handle", AppLog.Handle(created.Handle?.RawHandle ?? 0)));
            if (error is UsbConfigurationRestoreWarningException)
                _usbRestoreRecovery.MarkRecoveryRequired(device.Udid);
        }
        _core.DestroyDeviceSession(created.Handle!);
        return new(false, null, (int)NativeResult.CaptureBackendUnavailable,
            adjustments.Message);
    }

    internal static DeviceCaptureState CreateWirelessDeviceState(DeviceViewModel device, bool playAudio)
    {
        var state = new DeviceCaptureState { Udid = device.Udid };
        if (Application.Current is App app && app.UpdateSettings.DeviceVideoPreferences?.TryGetValue(device.Udid, out var saved) == true)
            saved?.Apply(state);
        // A second sender starts silent even if it normally plays on its own.
        if (!playAudio) state.PlayAudio = false;
        return state;
    }

    private DeviceCaptureState GetOrCreateIndependentDeviceState(DeviceViewModel device)
    {
        if (_sessions.TryGet(device.Udid, out var state)) return state;
        // In tray mode the independent window is the primary presentation.
        // Preserve the selected device's controls just as StartAsync does.
        if (IsInteractiveTrayMode && DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
            return GetOrCreateDeviceState(device);
        state = new DeviceCaptureState
        {
            Udid = device.Udid,
            RenderWidth = 0,
            RenderHeight = 0,
            FrameRate = 60,
            PlayAudio = IsInteractiveTrayMode,
            Volume = 100,
        };
        if (Application.Current is App app && app.UpdateSettings.DeviceVideoPreferences?.TryGetValue(device.Udid, out var saved) == true)
            saved?.Apply(state);
        _sessions.Set(state);
        return state;
    }

    private DeviceCaptureState GetOrCreateDeviceState(DeviceViewModel device)
    {
        if (_sessions.TryGet(device.Udid, out var state)) return state;
        state = new DeviceCaptureState
        {
            Udid = device.Udid,
            RenderWidth = SelectedResolutionPreset.Width,
            RenderHeight = SelectedResolutionPreset.Height,
            FrameRate = SelectedFrameRate,
        };
        if (Application.Current is App app && app.UpdateSettings.DeviceVideoPreferences?.TryGetValue(device.Udid, out var saved) == true)
            saved?.Apply(state);
        _sessions.Set(state);
        return state;
    }

    private void RestoreSelectedVideoControls(DeviceCaptureState? state)
    {
        PreviewFpsDisplay = NoStatistic;
        NotifyInterpolationSettings();
        var frameRate = state?.FrameRate ?? 60;
        if (_selectedFrameRate != frameRate)
        {
            _selectedFrameRate = frameRate;
            OnPropertyChanged(nameof(SelectedFrameRate));
            OnPropertyChanged(nameof(TargetFpsDisplay));
        }

        var preset = state is null ? ResolutionPresets[0] :
            ResolutionPresets.FirstOrDefault(candidate =>
                candidate.Width == state.RenderWidth &&
                candidate.Height == state.RenderHeight) ?? ResolutionPresets[0];
        if (ReferenceEquals(_selectedResolutionPreset, preset)) return;
        _selectedResolutionPreset = preset;
        OnPropertyChanged(nameof(SelectedResolutionPreset));
        OnPropertyChanged(nameof(TargetResolutionDisplay));
    }

    private void RestoreSelectedSettingsStatus(DeviceCaptureState? state)
    {
        if (state is null)
        {
            SetSettingsStatus("StatusDefaultSettings");
            return;
        }
        if (state.HasSession && state.HasPendingVideoSettings)
        {
            SetPendingVideoSettingsStatus(state);
            return;
        }

        SetRawSettingsStatus(string.Empty);
    }

    private string DecoderPreferenceLabel(DecoderPreference preference) =>
        DecoderPreferences.FirstOrDefault(option => option.Preference == preference)?.Label ??
        preference.ToString();

    private static string DecoderRuntimeModeLabel(DecoderRuntimeMode mode) =>
        LocalizationService.Get(mode switch
        {
            DecoderRuntimeMode.Hardware => "DecoderRuntimeHardware",
            DecoderRuntimeMode.Software => "DecoderRuntimeSoftware",
            DecoderRuntimeMode.External => "DecoderRuntimeExternal",
            _ => "DecoderRuntimeUnknown",
        });

    private void SetPendingVideoSettingsStatus(DeviceCaptureState? state)
    {
        var decoder = state?.DecoderPreference ?? DecoderPreference.Auto;
        SetSettingsStatus("PendingVideoSettingsFormat", SelectedResolutionPreset,
            SelectedFrameRate, DecoderPreferenceLabel(decoder));
    }

    private void SetSettingsStatus(string resourceKey, params object?[] arguments)
    {
        _settingsStatusKey = resourceKey;
        _settingsStatusArguments = arguments;
        SettingsStatus = LocalizationService.Format(resourceKey, arguments);
    }

    private void SetRawSettingsStatus(string value)
    {
        _settingsStatusKey = null;
        _settingsStatusArguments = [];
        SettingsStatus = value;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        NotifyControlInputModeChanged();
        NotifyNativeKeyboardStateChanged();
        OnPropertyChanged(nameof(AirPlaySelectionInstruction));
        OnPropertyChanged(nameof(SelectedControlCapabilities));
        OnPropertyChanged(nameof(ApplicationModeVisibilityHint));
        OnPropertyChanged(nameof(ApplicationModeToolTip));
        OnPropertyChanged(nameof(MirroringAutoControlStatus));
        OnPropertyChanged(nameof(ApplicationSettingsStatus));
        OnPropertyChanged(nameof(MouseSettingsStatus));
        OnPropertyChanged(nameof(MouseDirectionSettingsStatus));
        OnPropertyChanged(nameof(BluetoothSensitivitySettingsStatus));
        OnPropertyChanged(nameof(KeyboardMappingStatus));
        OnPropertyChanged(nameof(KeyboardInputModeStatus));
        _selectedLanguage = LocalizationService.SelectedLanguage;
        OnPropertyChanged(nameof(SelectedLanguage));
        foreach (var preset in ResolutionPresets) preset.NotifyLanguageChanged();
        foreach (var profile in WirelessDisplayProfiles) profile.NotifyLanguageChanged();
        foreach (var backend in WirelessReceiverBackends) backend.NotifyLanguageChanged();
        foreach (var mode in ControlMethods) mode.NotifyLanguageChanged();
        OnPropertyChanged(nameof(ControlBackupOrder));
        NotifyUnifiedControl();
        foreach (var mode in ControlInputModes) mode.NotifyLanguageChanged();
        foreach (var mode in UsbProjectionModes) mode.NotifyLanguageChanged();
        foreach (var preference in DecoderPreferences) preference.NotifyLanguageChanged();
        _previewAdapters?.FirstOrDefault()?.NotifyLanguageChanged();
        NotifyFrameDownload();
        OnPropertyChanged(nameof(RifeLiteLabel));
        OnPropertyChanged(nameof(RifeLabel));
        OnPropertyChanged(nameof(DlssLabel));
        OnPropertyChanged(nameof(FsrLabel));
        NotifyPreviewRate();
        foreach (var direction in BluetoothMouseDirections)
            direction.NotifyLanguageChanged();

        foreach (var device in Devices) device.NotifyLanguageChanged();

        OnPropertyChanged(nameof(BluetoothControlStatus));
        OnPropertyChanged(nameof(MediaOutputStatus));
        OnPropertyChanged(nameof(MediaOutputCapabilitiesText));
        OnPropertyChanged(nameof(VirtualCameraStatusText));
        OnPropertyChanged(nameof(VirtualCameraSourceText));
        OnPropertyChanged(nameof(DecoderStatus));
        OnPropertyChanged(nameof(AudioDisplay));
        OnPropertyChanged(nameof(ProtectedAudioDisplay));
        OnPropertyChanged(nameof(CaptureStatus));
        OnPropertyChanged(nameof(UsbAutoMirroringStatus));
        NotifyUsbHealthProperties();
        OnPropertyChanged(nameof(SettingsStatus));
        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(SelectedOs));
        OnPropertyChanged(nameof(TargetResolutionDisplay));
        OnPropertyChanged(nameof(TargetFpsDisplay));
        OnPropertyChanged(nameof(AudioDetailDisplay));
        OnPropertyChanged(nameof(ProjectionAudioRouteHint));
        OnPropertyChanged(nameof(BluetoothObsStatus));
        OnPropertyChanged(nameof(VirtualCameraInstallActionText));
        OnPropertyChanged(nameof(SelectedWirelessReceiverBackend));
        OnPropertyChanged(nameof(WirelessRaopPortValidation));
        OnPropertyChanged(nameof(AppliedWirelessProfileDisplay));
        OnPropertyChanged(nameof(BluetoothControlActionText));
        OnPropertyChanged(nameof(UsbControlStatus));
        OnPropertyChanged(nameof(UsbControlActionText));
        OnPropertyChanged(nameof(WiredControlActionText));
        OnPropertyChanged(nameof(WirelessControlButtonText));
        OnPropertyChanged(nameof(WirelessControlActionText));
        OnPropertyChanged(nameof(ProjectionPictureActionText));
        OnPropertyChanged(nameof(PreviewWindowActionText));
        OnPropertyChanged(nameof(BluetoothDeviceOrientationDisplay));
        if (_lastEnvironment is { } environment) UpdateEnvironmentStatus(environment);
        else
        {
            EnvironmentStatus = LocalizationService.Get("StatusCheckingEnvironment");
            DriverState = LocalizationService.Get("StatusDetecting");
        }
        if (IsMediaCastSelected) ApplyMediaCastStatistics();
        else if (_lastCaptureStatus is { } capture &&
            _lastCaptureStatusHandle == CurrentSessionHandle) ApplyCachedCaptureStatus(capture);
        else if (SelectedDevice is null) CaptureStatus = LocalizationService.Get("StatusWaitingDevice");
        if (_settingsStatusKey is not null)
            SettingsStatus = LocalizationService.Format(_settingsStatusKey, _settingsStatusArguments);
        if (_visibleLogLines.Count == 0) PublishLogText();
        ApplySelectedDriverState();
        RefreshWirelessStatus();
        RefreshMediaCastStatus();
    }

    internal void EnableAdvancedMode()
    {
        IsAdvancedMode = true;
        AdvancedSettingsCommand.NotifyCanExecuteChanged();
    }

    private void ShowImageSettings()
    {
        var device = SelectedDevice;
        if (device is null || device.IsMediaCast) return;
        _ = GetOrCreateDeviceState(device);
        ShowImageSettings(device.Udid);
    }

    internal void ShowImageSettings(string udid, nint ownerHwnd = 0)
    {
        if (_disposed || string.IsNullOrWhiteSpace(udid) ||
            DeviceViewModel.IsMediaCastUdid(udid)) return;
        if (_imageSettingsWindows.TryGetValue(udid, out var existing))
        {
            existing.Activate();
            existing.Focus();
            return;
        }
        if (IsSettingsInteractionBlocked)
        {
            SetSettingsStatus("ImageAdjustmentsBusy");
            AddUiLog(LocalizationService.Get("ImageAdjustmentsBusy"));
            return;
        }
        if (!_sessions.TryGet(udid, out var state)) return;
        var expectedHandle = state.Handle?.RawHandle ?? 0;
        var original = new ImageAdjustmentValues(state.Brightness, state.Contrast,
            state.Saturation, state.Gamma);
        var window = new ImageSettingsWindow(original,
            values => PreviewImageAdjustments(udid, state, expectedHandle, values),
            values => SaveImageAdjustments(udid, state, expectedHandle, values),
            values => RevertImageAdjustments(udid, state, expectedHandle, values));
        var mainWindow = Application.Current?.MainWindow;
        if (ownerHwnd == 0 && mainWindow is not null)
            window.Owner = mainWindow;
        else if (ownerHwnd != 0)
            new WindowInteropHelper(window).Owner = ownerHwnd;
        _imageSettingsWindows[udid] = window;
        var completed = false;
        void CompleteWindow()
        {
            if (completed) return;
            completed = true;
            if (_imageSettingsWindows.TryGetValue(udid, out var tracked) &&
                ReferenceEquals(tracked, window))
                _imageSettingsWindows.Remove(udid);
            SetSettingsDialogOpen(false);
        }
        window.Closed += (_, _) =>
        {
            CompleteWindow();
        };
        AddDiagnosticLog(AppLog.Event("image_adjustments_window_opened",
            ("device", AppLog.Device(udid)), ("handle", AppLog.Handle(expectedHandle))));
        // Serialize image and video setting submissions without disabling the
        // owner window. Disabling it applies WPF's washed-out overlay to the
        // source list and makes the connected-device state appear unavailable.
        SetSettingsDialogOpen(true);
        try
        {
            window.Show();
            window.Activate();
            window.Focus();
        }
        catch (Exception error)
        {
            CompleteWindow();
            try { window.CloseForShutdown(); }
            catch (Exception closeError)
            {
                DiagnosticLogger.Exception("window", "failed_window_cleanup", closeError);
            }
            SetSettingsStatus("ImageAdjustmentsUpdateFailed");
            AddDiagnosticLog(AppLog.Event("image_adjustments_window_failed",
                ("device", AppLog.Device(udid)),
                ("handle", AppLog.Handle(expectedHandle)),
                ("owner", AppLog.Handle((ulong)ownerHwnd)),
                ("error", AppLog.Error(error))));
        }
    }

    internal void ShowProjectionSettings(string udid)
    {
        if (_disposed || string.IsNullOrWhiteSpace(udid)) return;
        if (IsSettingsInteractionBlocked)
        {
            SetSettingsStatus("ImageAdjustmentsBusy");
            AddUiLog(LocalizationService.Get("ImageAdjustmentsBusy"));
            return;
        }
        var device = Devices.FirstOrDefault(candidate =>
            DeviceViewModel.UdidEquals(candidate.Udid, udid));
        if (device is null || device.IsMediaCast) return;
        SetSelectedDevice(device, updateDriverStatus: true);
        ProjectionSettingsRequested?.Invoke(udid);
    }

    private void SetSettingsDialogOpen(bool value)
    {
        if (_isSettingsDialogOpen == value) return;
        _isSettingsDialogOpen = value;
        ApplyVideoSettingsCommand.NotifyCanExecuteChanged();
        MoreImageSettingsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanChangeUsbProjectionMode));
        OnPropertyChanged(nameof(CanChangeVideoPipeline));
        OnPropertyChanged(nameof(CanChangeDecoderPipeline));
        OnPropertyChanged(nameof(CanOpenImageSettings));
    }

    private (bool Success, string Message) PreviewImageAdjustments(
        string udid, DeviceCaptureState expectedState, ulong expectedHandle,
        ImageAdjustmentValues values)
    {
        return RunImageSettingsOperation(() =>
        {
            if (_disposed || !_sessions.TryGet(udid, out var state) ||
                !ReferenceEquals(state, expectedState) ||
                !state.MatchesSessionHandle(expectedHandle))
                return (false, LocalizationService.Get("ImageAdjustmentsUpdateFailed"));
            if (expectedHandle == 0) return (true, string.Empty);
            return _core.SetDeviceImageAdjustments(state.Handle!,
                values.Brightness, values.Contrast, values.Saturation, values.Gamma);
        });
    }

    private (bool Success, string Message) SaveImageAdjustments(
        string udid, DeviceCaptureState expectedState, ulong expectedHandle,
        ImageAdjustmentValues values)
    {
        return RunImageSettingsOperation(() =>
            SaveImageAdjustmentsLocked(udid, expectedState, expectedHandle, values));
    }

    private (bool Success, string Message) SaveImageAdjustmentsLocked(
        string udid, DeviceCaptureState expectedState, ulong expectedHandle,
        ImageAdjustmentValues values)
    {
        if (_disposed || !_sessions.TryGet(udid, out var state) ||
            !ReferenceEquals(state, expectedState) ||
            !state.MatchesSessionHandle(expectedHandle))
            return (false, LocalizationService.Get("ImageAdjustmentsUpdateFailed"));
        var hadSession = expectedHandle != 0;
        var result = !hadSession
            ? (Success: true, Message: string.Empty)
            : _core.SetDeviceImageAdjustments(state.Handle!, values.Brightness,
                values.Contrast, values.Saturation, values.Gamma);
        if (!result.Success)
        {
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
                SetSettingsStatus("ApplySettingsFailedFormat", result.Message);
            return result;
        }
        state.Brightness = values.Brightness;
        state.Contrast = values.Contrast;
        state.Saturation = values.Saturation;
        state.Gamma = values.Gamma;
        state.MarkImageAdjustmentsApplied(values.Brightness, values.Contrast,
            values.Saturation, values.Gamma);
        var statusKey = hadSession
            ? "ImageAdjustmentsApplied" : "ImageAdjustmentsSaved";
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
            SetSettingsStatus(statusKey);
        AddUiLog(LocalizationService.Get(statusKey));
        AddDiagnosticLog(AppLog.Event("image_adjustments_saved",
            ("device", AppLog.Device(udid)), ("handle", AppLog.Handle(state.Handle?.RawHandle ?? 0)),
            ("brightness", values.Brightness), ("contrast", values.Contrast),
            ("saturation", values.Saturation), ("gamma", values.Gamma),
            ("applied_live", hadSession)));
        return (true, LocalizationService.Get(statusKey));
    }

    private (bool Success, string Message) RevertImageAdjustments(
        string udid, DeviceCaptureState expectedState, ulong expectedHandle,
        ImageAdjustmentValues original)
    {
        return RunImageSettingsOperation(() =>
            RevertImageAdjustmentsLocked(udid, expectedState, expectedHandle, original));
    }

    private (bool Success, string Message) RevertImageAdjustmentsLocked(
        string udid, DeviceCaptureState expectedState, ulong expectedHandle,
        ImageAdjustmentValues original)
    {
        var result = !_sessions.TryGet(udid, out var state) ||
            !ReferenceEquals(state, expectedState) ||
            !state.MatchesSessionHandle(expectedHandle) || expectedHandle == 0
            ? (Success: true, Message: string.Empty)
            : _core.SetDeviceImageAdjustments(state.Handle!,
                original.Brightness, original.Contrast,
                original.Saturation, original.Gamma);
        AddDiagnosticLog(AppLog.Event("image_adjustments_reverted",
            ("device", AppLog.Device(udid)), ("success", result.Success),
            ("brightness", original.Brightness), ("contrast", original.Contrast),
            ("saturation", original.Saturation), ("gamma", original.Gamma),
            ("message", result.Success ? string.Empty : result.Message)));
        if (!result.Success && DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
            SetSettingsStatus("ApplySettingsFailedFormat", result.Message);
        return result;
    }

    private (bool Success, string Message) RunImageSettingsOperation(
        Func<(bool Success, string Message)> operation)
    {
        if (!_settingsGate.Wait(0))
            return (false, LocalizationService.Get("ImageAdjustmentsBusy"));
        try { return operation(); }
        finally { _settingsGate.Release(); }
    }

    private void InvalidateImageSettingsWindow(string udid)
    {
        if (!_imageSettingsWindows.Remove(udid, out var window)) return;
        window.CloseForSessionInvalidation();
    }

    internal async Task EnsureMediaOutputCapabilitiesAsync(bool force = false)
    {
        if (_disposed) return;
        RefreshVirtualCameraCapabilities();
        if (_mediaOutputCapabilitiesLoaded && !force &&
            _mediaOutputCapabilities.FfmpegAvailable) return;
        MediaOutputCapabilitiesText = LocalizationService.Get("MediaOutputChecking");
        var capabilities = await MediaOutputService.ProbeAsync(_shutdownCancellation.Token);
        _mediaOutputCapabilities = capabilities;
        _mediaOutputCapabilitiesLoaded = true;
        MediaOutputCapabilitiesText = capabilities.FfmpegAvailable
            ? LocalizationService.Format("MediaOutputCapabilitiesFormat",
                capabilities.HasRtmp ? "RTMP" : "—",
                capabilities.HasSrt ? "SRT" : "—",
                capabilities.HasWhip ? "WebRTC/WHIP" : "—",
                string.IsNullOrWhiteSpace(capabilities.PreferredH264Encoder)
                    ? "—" : capabilities.PreferredH264Encoder)
            : LocalizationService.Format("MediaOutputUnavailableFormat", capabilities.Detail);
        OnPropertyChanged(nameof(CanRecordMediaOutput));
        OnPropertyChanged(nameof(CanStreamRtmp));
        OnPropertyChanged(nameof(CanStreamSrt));
        OnPropertyChanged(nameof(CanStreamWhip));
        OnPropertyChanged(nameof(CanStartMediaOutput));
        OnPropertyChanged(nameof(CanUseVirtualCamera));
        OnPropertyChanged(nameof(CanInstallVirtualCamera));
        OnPropertyChanged(nameof(CanUninstallVirtualCamera));
        OnPropertyChanged(nameof(VirtualCameraInstallVisibility));
        OnPropertyChanged(nameof(VirtualCameraStartVisibility));
        OnPropertyChanged(nameof(VirtualCameraUninstallVisibility));
        AddDiagnosticLog(AppLog.Event("media_output_capabilities",
            ("ffmpeg", capabilities.FfmpegAvailable),
            ("path", capabilities.FfmpegPath),
            ("encoder", capabilities.PreferredH264Encoder),
            ("rtmp", capabilities.HasRtmp),
            ("srt", capabilities.HasSrt),
            ("whip", capabilities.HasWhip),
            ("detail", capabilities.Detail)));
    }

    private void RefreshVirtualCameraCapabilities()
    {
        _virtualCameraCapabilities = _virtualCameraCapabilityReader();
        RefreshVirtualCameraStatusText();
        OnPropertyChanged(nameof(CanUseVirtualCamera));
        OnPropertyChanged(nameof(CanInstallVirtualCamera));
        OnPropertyChanged(nameof(CanUninstallVirtualCamera));
        OnPropertyChanged(nameof(VirtualCameraInstallVisibility));
        OnPropertyChanged(nameof(VirtualCameraStartVisibility));
        OnPropertyChanged(nameof(VirtualCameraUninstallVisibility));
        OnPropertyChanged(nameof(VirtualCameraInstallActionText));
        AddDiagnosticLog(AppLog.Event("virtual_camera_capabilities",
            ("backend", _virtualCameraCapabilities.BackendAvailable),
            ("supported", _virtualCameraCapabilities.Supported),
            ("registered", _virtualCameraCapabilities.Registered),
            ("updateRequired", _virtualCameraCapabilities.UpdateRequired),
            ("running", _virtualCameraCapabilities.Running),
            ("detail", _virtualCameraCapabilities.Detail)));
    }

    private string ActiveVirtualCameraStatusKey => _virtualCamera.IsShowingPlaceholder
        ? "VirtualCameraWaitingForSource" : "VirtualCameraRunning";

    private void RefreshVirtualCameraStatusText() =>
        VirtualCameraStatusText = LocalizationService.Get(
            _virtualCamera.IsRunning ? ActiveVirtualCameraStatusKey :
            !_virtualCameraCapabilities.BackendAvailable ? "VirtualCameraBackendMissing" :
            !_virtualCameraCapabilities.Supported ? "VirtualCameraUnsupported" :
            !_virtualCameraCapabilities.Registered ? "VirtualCameraInstallRequired" :
            _virtualCameraCapabilities.UpdateRequired ? "VirtualCameraUpdateRequired" : "VirtualCameraReady");

    internal async Task<(bool Success, string Message)> StartRecordingAsync(
        uint width, uint height, int frameRate, int bitrateKbps, string? source = null, string? microphoneDevice = null,
        bool followPreview = false, int deviceAudioOffsetMs = 0)
    {
        var device = source is null ? SelectedDevice :
            Devices.FirstOrDefault(item => DeviceViewModel.UdidEquals(item.Udid, source));
        if (device is null) return (false, LocalizationService.Get("MediaOutputNoSession"));
        if (PendingRecordingFor(device.Udid) is not null)
            return (false, LocalizationService.Get("RecordingPendingSave"));
        string path;
        try { path = PendingRecordingStore.CreatePath(device.DisplayName); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("recording", "pending_path_unavailable", error);
            return (false, LocalizationService.Get("RecordingSaveRetry"));
        }
        var request = new MediaOutputRequest(MediaOutputKind.Recording, path,
            width, height, frameRate, bitrateKbps, MicrophoneDevice: microphoneDevice, FollowPreview: followPreview,
            DeviceAudioOffsetMs: deviceAudioOffsetMs);
        var result = await StartMediaOutputForSourceAsync(request, device);
        if (!result.Success && !string.Equals(path, _pendingRecordings.GetValueOrDefault(device.Udid),
                StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or
                                          UnauthorizedAccessException)
            {
                DiagnosticLogger.Exception("recording", "failed_output_cleanup",
                    error, ("file", Path.GetFileName(path)));
            }
        }
        return result;
    }

    internal static RecordingPreferences? SavedRecordingFor(string? source) =>
        (Application.Current as App)?.UpdateSettings.RecordingFor(source);

    internal Task<(bool Success, string Message)> StartShortcutRecordingAsync(string source)
    {
        if (SavedRecordingFor(source) is { } saved)
            return StartRecordingAsync(saved.Width, saved.Height, saved.FollowPreview ? 30 : saved.FrameRate,
                saved.BitrateKbps, source, followPreview: saved.FollowPreview, deviceAudioOffsetMs: saved.AudioOffsetMs);
        var size = SuggestedMediaOutputSize();
        if (!DeviceViewModel.IsMediaCastUdid(source) && _sessions.Get(source)?.Handle is { IsClosed: false, IsInvalid: false } handle)
        {
            var status = _captureStatusReader(handle);
            if (status.Width > 0 && status.Height > 0) size = FitMediaOutputSize(status.Width, status.Height);
        }
        return StartRecordingAsync(size.Width, size.Height, 30, 6000, source);
    }

    internal bool IsRecordingSource(string source) => OutputFor(source)?.IsRecording == true;

    internal void MarkPendingRecordingSaved(string path)
    {
        _recoveredRecordings.Remove(path);
        foreach (var (source, completed) in _pendingRecordings.ToArray())
            if (string.Equals(completed, path, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(PendingRecordingStore.CreateStagingPath(completed), path, StringComparison.OrdinalIgnoreCase))
                _pendingRecordings.Remove(source);
        NotifyMediaOutputStateChanged();
    }

    internal bool DiscardPendingRecording(string path)
    {
        if (IsRecordingMediaOutput || !string.Equals(path, PendingRecordingPath, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            PendingRecordingStore.Discard(path);
            MarkPendingRecordingSaved(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("recording", "discard_failed", error,
                ("file", Path.GetFileName(path)));
            return false;
        }
    }

    internal Task<IReadOnlyList<MicrophoneDevice>> GetMicrophonesAsync(CancellationToken cancellationToken) =>
        MediaOutputMicrophone.EnumerateAsync(_mediaOutputCapabilities.FfmpegPath, cancellationToken);

    internal async Task<(bool Success, string Message)> StartStreamingAsync(
        MediaOutputKind kind, string destination, string authorization,
        uint width, uint height, int frameRate, int bitrateKbps, string? microphoneDevice = null,
        bool interpolateStream = false, int deviceAudioOffsetMs = 0)
    {
        if (kind is MediaOutputKind.Recording)
            return (false, LocalizationService.Get("MediaOutputInvalidProtocol"));
        var request = new MediaOutputRequest(kind, destination,
            width, height, frameRate, bitrateKbps, authorization, microphoneDevice,
            InterpolateStream: interpolateStream, DeviceAudioOffsetMs: deviceAudioOffsetMs);
        return await StartMediaOutputAsync(request);
    }

    internal async Task<(bool Success, string Message)> InstallVirtualCameraAsync()
    {
        await _mediaOutputGate.WaitAsync(_shutdownCancellation.Token);
        SetMediaOutputTransitioning(true);
        try
        {
            await EnsureMediaOutputCapabilitiesAsync();
            if (AnyMediaOutputRunning)
                return (false, LocalizationService.Get("MediaOutputAlreadyRunning"));
            if (!_virtualCameraCapabilities.BackendAvailable ||
                !_virtualCameraCapabilities.Supported)
                return (false, VirtualCameraStatusText);
            var updating = _virtualCameraCapabilities.UpdateRequired;
            SetMediaOutputStatus(LocalizationService.Get(updating
                    ? "VirtualCameraUpdating" : "VirtualCameraInstalling"),
                "Pending");
            await VirtualCameraService.InstallAsync(_shutdownCancellation.Token);
            RefreshVirtualCameraCapabilities();
            if (!_virtualCameraCapabilities.Registered ||
                _virtualCameraCapabilities.UpdateRequired)
                throw new InvalidOperationException(
                    LocalizationService.Get("VirtualCameraInstallNotDetected"));
            var message = LocalizationService.Get(updating
                ? "VirtualCameraUpdated" : "VirtualCameraInstalled");
            SetMediaOutputStatus(message, "Applied");
            AddDiagnosticLog(AppLog.Event("virtual_camera_installed"));
            return (true, message);
        }
        catch (Exception error)
        {
            RefreshVirtualCameraCapabilities();
            var message = LocalizationService.Format(
                "VirtualCameraInstallFailedFormat", error.Message);
            SetMediaOutputStatus(message, "Failed");
            AddDiagnosticLog(AppLog.Event("virtual_camera_install_failed",
                ("error", AppLog.Error(error))));
            return (false, message);
        }
        finally
        {
            SetMediaOutputTransitioning(false);
            _mediaOutputGate.Release();
        }
    }

    internal async Task<(bool Success, string Message)> UninstallVirtualCameraAsync()
    {
        await _mediaOutputGate.WaitAsync(_shutdownCancellation.Token);
        SetMediaOutputTransitioning(true);
        try
        {
            if (AnyMediaOutputRunning)
                return (false, LocalizationService.Get("MediaOutputAlreadyRunning"));
            SetMediaOutputStatus(LocalizationService.Get("VirtualCameraUninstalling"),
                "Pending");
            await VirtualCameraService.UninstallAsync(_shutdownCancellation.Token);
            RefreshVirtualCameraCapabilities();
            if (_virtualCameraCapabilities.Registered)
                throw new InvalidOperationException(
                    LocalizationService.Get("VirtualCameraUninstallStillDetected"));
            var message = LocalizationService.Get("VirtualCameraUninstalled");
            SetMediaOutputStatus(message, "Applied");
            AddDiagnosticLog(AppLog.Event("virtual_camera_uninstalled"));
            return (true, message);
        }
        catch (Exception error)
        {
            RefreshVirtualCameraCapabilities();
            var message = LocalizationService.Format(
                "VirtualCameraUninstallFailedFormat", error.Message);
            SetMediaOutputStatus(message, "Failed");
            AddDiagnosticLog(AppLog.Event("virtual_camera_uninstall_failed",
                ("error", AppLog.Error(error))));
            return (false, message);
        }
        finally
        {
            SetMediaOutputTransitioning(false);
            _mediaOutputGate.Release();
        }
    }

    internal async Task<(bool Success, string Message)> StartVirtualCameraAsync(
        uint width, uint height, int frameRate, bool automatic = false)
    {
        if (_disposed) return (false, LocalizationService.Get("CaptureStopped"));
        var device = SelectedDevice;
        var handle = CurrentSessionHandle;
        await _mediaOutputGate.WaitAsync(_shutdownCancellation.Token);
        SetMediaOutputTransitioning(true);
        try
        {
            if (IsAudioOnlyAirPlay)
                return (false, LocalizationService.Get("MediaOutputRequiresVideo"));
            await EnsureMediaOutputCapabilitiesAsync();
            if (IsAudioOnlyAirPlay)
                return (false, LocalizationService.Get("MediaOutputRequiresVideo"));
            if (AnyMediaOutputRunning)
                return (false, LocalizationService.Get("MediaOutputAlreadyRunning"));
            if (automatic && (!UsbAutoVirtualCameraEnabled || _disposed || IsMediaCasting ||
                device is null || !AutomationHumanAllowed(device.Udid))) return (false, string.Empty);
            if (!ReferenceEquals(device, SelectedDevice) || handle != CurrentSessionHandle)
                return (false, LocalizationService.Get("MediaOutputNoSession"));
            var mediaCast = IsMediaCasting && IsMediaCastSelected;
            DeviceCaptureState? expectedState = null;
            if (!mediaCast && device is not null)
                _sessions.TryGet(device.Udid, out expectedState);
            if (!_virtualCameraCapabilities.Registered ||
                _virtualCameraCapabilities.UpdateRequired || device is null ||
                (!mediaCast && (handle == 0 || expectedState is null ||
                    !expectedState.MatchesSessionHandle(handle))) ||
                (mediaCast && _mediaCastVideoFrameProvider is null))
                return (false, _virtualCameraCapabilities.Registered &&
                    !_virtualCameraCapabilities.UpdateRequired
                        ? LocalizationService.Get("MediaOutputNoSession")
                        : VirtualCameraStatusText);
            if (mediaCast) handle = MediaCastOutputHandle;
            // RGB32 Frame Server rows are aligned to 64 bytes. Four bytes per
            // pixel therefore requires a width aligned to 16 pixels; choose
            // the nearest aligned width to preserve the source aspect ratio.
            (width, height) = NormalizeVirtualCameraSize(width, height);
            frameRate = Math.Clamp(frameRate, 10, 60);
            await _virtualCamera.StartAsync(handle, width, height,
                frameRate, _shutdownCancellation.Token);
            if (_disposed || !DeviceViewModel.UdidEquals(SelectedDevice?.Udid,
                device.Udid) || (!mediaCast &&
                 (!_sessions.TryGet(device.Udid, out var currentState) ||
                  !ReferenceEquals(expectedState, currentState) ||
                  currentState.Handle?.RawHandle != handle)))
            {
                await _virtualCamera.StopAsync();
                var staleMessage = LocalizationService.Get("MediaOutputNoSession");
                SetMediaOutputStatus(staleMessage, "Failed");
                return (false, staleMessage);
            }
            _virtualCameraUdid = device.Udid;
            _virtualCameraSourceName = device.DisplayName;
            RefreshVirtualCameraCapabilities();
            var message = LocalizationService.Get("VirtualCameraStarted");
            SetDeviceOutputStatus(device.Udid, message, "Applied");
            NotifyMediaOutputStateChanged();
            AddDiagnosticLog(AppLog.Event("virtual_camera_started",
                ("device", AppLog.Device(device.Udid)),
                ("handle", AppLog.Handle(handle)),
                ("size", $"{width}x{height}"), ("fps", frameRate)));
            return (true, message);
        }
        catch (Exception error)
        {
            RefreshVirtualCameraCapabilities();
            var message = LocalizationService.Format(
                "MediaOutputStartFailedFormat", error.Message);
            SetMediaOutputStatus(message, "Failed");
            AddDiagnosticLog(AppLog.Event("virtual_camera_start_failed",
                ("error", AppLog.Error(error))));
            return (false, message);
        }
        finally
        {
            SetMediaOutputTransitioning(false);
            _mediaOutputGate.Release();
        }
    }

    internal Task StopMediaOutputAsync() => StopOutputsAsync(SelectedDevice?.Udid);

    internal Task StopRecordingAsync(string? source = null) =>
        StopOutputsAsync(source ?? SelectedDevice?.Udid, MediaOutputKind.Recording);

    internal Task StopStreamingAsync() => StopOutputsAsync(SelectedDevice?.Udid, MediaOutputKind.Rtmp);

    internal async Task StopVirtualCameraAsync()
    {
        await _mediaOutputGate.WaitAsync();
        SetMediaOutputTransitioning(true);
        try
        {
            if (_virtualCamera.IsRunning) await _virtualCamera.StopAsync();
            _virtualCameraUdid = null;
            _virtualCameraSourceName = null;
            RefreshVirtualCameraCapabilities();
        }
        finally
        {
            SetMediaOutputTransitioning(false);
            _mediaOutputGate.Release();
        }
    }

    private Task StopMediaOutputForSessionAsync(string udid, ulong? replacementHandle = null,
        bool preserveVirtualCamera = false) =>
        StopOutputsAsync(udid, releaseDevice: true, replacementHandle: replacementHandle,
            preserveVirtualCamera: preserveVirtualCamera);

    private async Task StopOutputsAsync(string? udid, MediaOutputKind? kind = null,
        bool releaseDevice = false, ulong? replacementHandle = null, bool preserveVirtualCamera = false)
    {
        if (udid is null) return;
        await _mediaOutputGate.WaitAsync();
        SetMediaOutputTransitioning(true);
        try
        {
            if (OutputFor(udid) is { } output &&
                (replacementHandle is null || output.SessionHandle != replacementHandle))
            {
                if (output.IsRunning)
                    SetDeviceOutputStatus(udid, LocalizationService.Get("MediaOutputStopping"), "Pending");
                try { await output.StopAsync(kind); }
                finally
                {
                    if (releaseDevice)
                    {
                        _deviceOutputs.Remove(udid);
                        _streamDestinations.Remove(udid);
                        await output.DisposeAsync();
                    }
                }
            }
            if (!preserveVirtualCamera && kind is null && _virtualCamera.IsRunning &&
                DeviceViewModel.UdidEquals(_virtualCameraUdid, udid) &&
                (replacementHandle is null || _virtualCamera.SessionHandle != replacementHandle))
            {
                await _virtualCamera.StopAsync();
                _virtualCameraUdid = null;
                _virtualCameraSourceName = null;
                RefreshVirtualCameraCapabilities();
            }
        }
        finally
        {
            SetMediaOutputTransitioning(false);
            _mediaOutputGate.Release();
        }
    }

    internal (uint Width, uint Height) SuggestedMediaOutputSize()
    {
        var state = CurrentDeviceSession;
        var width = SourceVideoWidth;
        var height = SourceVideoHeight;
        if (width == 0 || height == 0)
        {
            width = state?.AppliedRenderWidth > 0
                ? state.AppliedRenderWidth : state?.RenderWidth ?? 0;
            height = state?.AppliedRenderHeight > 0
                ? state.AppliedRenderHeight : state?.RenderHeight ?? 0;
        }
        if (width == 0 || height == 0)
        {
            width = SelectedResolutionPreset.Width;
            height = SelectedResolutionPreset.Height;
        }
        if (width == 0 || height == 0)
        {
            width = 1280;
            height = 720;
        }
        return FitMediaOutputSize(width, height);
    }

    private static (uint Width, uint Height) FitMediaOutputSize(uint width, uint height)
    {
        if (width > 3840 || height > 2160)
        {
            var scale = Math.Min(3840.0 / width, 2160.0 / height);
            width = (uint)Math.Max(160, Math.Round(width * scale));
            height = (uint)Math.Max(160, Math.Round(height * scale));
        }
        return (NormalizeOutputWidth(width), NormalizeOutputHeight(height));
    }

    private Task<(bool Success, string Message)> StartMediaOutputAsync(MediaOutputRequest request) =>
        StartMediaOutputForSourceAsync(request, SelectedDevice);

    private async Task<(bool Success, string Message)> StartMediaOutputForSourceAsync(
        MediaOutputRequest request, DeviceViewModel? device)
    {
        if (_disposed) return (false, LocalizationService.Get("CaptureStopped"));
        if (device is null) return (false, LocalizationService.Get("MediaOutputNoSession"));
        var mediaCast = device.IsMediaCast;
        var expectedState = mediaCast ? null : _sessions.Get(device.Udid);
        var expectedHandle = expectedState?.Handle;
        var handle = mediaCast ? MediaCastOutputHandle : expectedHandle?.RawHandle ?? 0;
        var mediaProvider = _mediaCastNv12FrameProvider;
        bool SourceCurrent() => !_disposed &&
            (ReferenceEquals(SelectedDevice, device) || Devices.Contains(device)) &&
            (mediaCast ? IsMediaCasting && mediaProvider is not null && ReferenceEquals(mediaProvider, _mediaCastNv12FrameProvider) :
                handle != 0 && IsSessionPresentable(expectedState) && ReferenceEquals(expectedState!.Handle, expectedHandle) &&
                ReferenceEquals(_sessions.Get(device.Udid), expectedState));
        await _mediaOutputGate.WaitAsync(_shutdownCancellation.Token);
        SetMediaOutputTransitioning(true);
        try
        {
            if (IsAudioOnlyAirPlay && ReferenceEquals(device, SelectedDevice))
                return (false, LocalizationService.Get("MediaOutputRequiresVideo"));
            if (!SourceCurrent()) return (false, LocalizationService.Get("MediaOutputNoSession"));
            await EnsureMediaOutputCapabilitiesAsync();
            if (IsAudioOnlyAirPlay && ReferenceEquals(device, SelectedDevice))
                return (false, LocalizationService.Get("MediaOutputRequiresVideo"));
            if (!SourceCurrent()) return (false, LocalizationService.Get("MediaOutputNoSession"));
            if (_virtualCamera.IsRunning)
                return (false, LocalizationService.Get("MediaOutputAlreadyRunning"));
            if (!_deviceOutputs.TryGetValue(device.Udid, out var output))
            {
                output = new MediaOutputCoordinator(CreateMediaOutputService(), CreateMediaOutputService());
                var source = device.Udid;
                output.StatusChanged += (message, failed) => OnDeviceOutputStatusChanged(source, message, failed);
                _deviceOutputs.Add(device.Udid, output);
            }
            if (request.Kind != MediaOutputKind.Recording && _streamDestinations.Any(pair =>
                OutputFor(pair.Key)?.IsStreaming == true && string.Equals(pair.Value, request.Destination, StringComparison.Ordinal)))
                return (false, LocalizationService.Get("StreamDestinationInUse"));
            if (!output.CanStart(request.Kind, handle) ||
                (request.Kind == MediaOutputKind.Recording && PendingRecordingFor(device.Udid) is not null))
                return (false, LocalizationService.Get("MediaOutputAlreadyRunning"));
            _mediaCastAudioStarting = mediaCast;
            OnPropertyChanged(nameof(NeedsMediaCastAudioDecode));
            await output.StartAsync(handle, request, _mediaOutputCapabilities,
                _shutdownCancellation.Token);
            if (request.Kind == MediaOutputKind.Recording) _pendingRecordings[device.Udid] = request.Destination;
            if (!SourceCurrent())
            {
                await output.StopAsync(request.Kind);
                var staleMessage = LocalizationService.Get("MediaOutputNoSession");
                SetDeviceOutputStatus(device.Udid, staleMessage, "Failed");
                AddDiagnosticLog(AppLog.Event("media_output_start_invalidated",
                    ("device", AppLog.Device(device.Udid)),
                    ("handle", AppLog.Handle(handle))));
                return (false, staleMessage);
            }
            if (request.Kind != MediaOutputKind.Recording) _streamDestinations[device.Udid] = request.Destination;
            var message = OutputStateText(output);
            SetDeviceOutputStatus(device.Udid, message, "Applied");
            NotifyMediaOutputStateChanged();
            AddUiLog($"{device.DisplayName} — {message}");
            AddDiagnosticLog(AppLog.Event("media_output_started",
                ("device", AppLog.Device(device.Udid)),
                ("handle", AppLog.Handle(handle)),
                ("kind", request.Kind),
                ("size", $"{request.Width}x{request.Height}"),
                ("fps", request.FollowPreview ? (object)"preview-vfr" : request.OutputRate),
                ("bitrate_kbps", request.BitrateKbps)));
            return (true, message);
        }
        catch (Exception error)
        {
            var message = LocalizationService.Format(
                "MediaOutputStartFailedFormat", error.Message);
            SetDeviceOutputStatus(device.Udid, message, "Failed");
            AddDiagnosticLog(AppLog.Event("media_output_start_failed",
                ("kind", request.Kind), ("error", AppLog.Error(error))));
            return (false, message);
        }
        finally
        {
            _mediaCastAudioStarting = false;
            OnPropertyChanged(nameof(NeedsMediaCastAudioDecode));
            SetMediaOutputTransitioning(false);
            _mediaOutputGate.Release();
        }
    }

    private static string OutputStateText(MediaOutputCoordinator? output) =>
        LocalizationService.Get((output?.IsRecording == true, output?.IsStreaming == true) switch
        {
            (true, true) => "MediaOutputRecordingAndStreaming",
            (true, false) => "MediaOutputRecording",
            (false, true) => "MediaOutputStreaming",
            _ => "MediaOutputStopped",
        });

    private void OnMediaOutputStatusChanged(string message, bool failed)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() => OnMediaOutputStatusChanged(message, failed));
            return;
        }
        if (_disposed) return;
        RefreshVirtualCameraStatusText();
        OnDeviceOutputStatusChanged(_virtualCameraUdid ?? SelectedDevice?.Udid, message, failed);
    }

    private void OnDeviceOutputStatusChanged(string? source, string message, bool failed)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() => OnDeviceOutputStatusChanged(source, message, failed));
            return;
        }
        if (_disposed || source is null) return;
        var localized = failed ? LocalizationService.Format("MediaOutputFailedFormat", message) :
            _virtualCamera.IsRunning && DeviceViewModel.UdidEquals(_virtualCameraUdid, source)
                ? LocalizationService.Get(ActiveVirtualCameraStatusKey) : OutputStateText(OutputFor(source));
        SetDeviceOutputStatus(source, localized, failed ? "Failed" : HasOutputFor(source) ? "Applied" : "Hidden");
        if (failed)
        {
            var name = Devices.FirstOrDefault(device => DeviceViewModel.UdidEquals(device.Udid, source))?.DisplayName;
            AddUiLog($"{name} — {localized}");
        }
        if (OutputFor(source)?.IsStreaming != true) _streamDestinations.Remove(source);
        NotifyMediaOutputStateChanged();
    }

    private void SetDeviceOutputStatus(string source, string text, string tone)
    {
        _deviceOutputStatus[source] = (text, tone);
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, source)) SetMediaOutputStatus(text, tone);
    }

    private void NotifyMediaOutputStateChanged()
    {
        OnPropertyChanged(nameof(ActiveOutputsText));
        OnPropertyChanged(nameof(NeedsMediaCastAudioDecode));
        OnPropertyChanged(nameof(IsMediaOutputRunning));
        OnPropertyChanged(nameof(IsMediaOutputTransitioning));
        OnPropertyChanged(nameof(CanStopMediaOutput));
        OnPropertyChanged(nameof(CanDiscardRecording));
        OnPropertyChanged(nameof(CanStartMediaOutput));
        OnPropertyChanged(nameof(IsRecordingMediaOutput));
        OnPropertyChanged(nameof(IsStreamingMediaOutput));
        OnPropertyChanged(nameof(IsVirtualCameraOutputRunning));
        OnPropertyChanged(nameof(VirtualCameraSourceText));
        OnPropertyChanged(nameof(CanEditVirtualCameraFormat));
        MediaOutputSettingsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanStopVirtualCamera));
        OnPropertyChanged(nameof(CanStartRecording));
        OnPropertyChanged(nameof(CanStartStreaming));
        OnPropertyChanged(nameof(CanStopRecording));
        OnPropertyChanged(nameof(CanStopStreaming));
        OnPropertyChanged(nameof(CanUseVirtualCamera));
        OnPropertyChanged(nameof(CanInstallVirtualCamera));
        OnPropertyChanged(nameof(CanUninstallVirtualCamera));
        OnPropertyChanged(nameof(VirtualCameraUninstallVisibility));
        NotifyProjectionAudio();
    }

    private void SetMediaOutputTransitioning(bool value)
    {
        if (_isMediaOutputTransitioning == value) return;
        _isMediaOutputTransitioning = value;
        NotifyMediaOutputStateChanged();
    }

    private void SetMediaOutputStatus(string text, string tone)
    {
        MediaOutputStatus = text;
        MediaOutputTone = tone;
    }

    private static uint NormalizeOutputWidth(uint value) =>
        Math.Clamp(value == 0 ? 1280U : value & ~1U, 160U, 3840U);

    private static uint NormalizeOutputHeight(uint value) =>
        Math.Clamp(value == 0 ? 720U : value & ~1U, 160U, 2160U);

    private static uint NormalizeVirtualCameraWidth(uint value)
    {
        value = NormalizeOutputWidth(value);
        return Math.Clamp((value + 8U) & ~15U, 160U, 3840U);
    }

    internal (uint Width, uint Height) SuggestedVirtualCameraSize() =>
        SourceVideoWidth > 0 && SourceVideoHeight > 0
            ? NormalizeVirtualCameraSize(SourceVideoWidth, SourceVideoHeight)
            : SuggestedMediaOutputSize();

    private static (uint Width, uint Height) NormalizeVirtualCameraSize(uint width, uint height)
    {
        width = NormalizeVirtualCameraWidth(width);
        height = Math.Clamp(height == 0 ? 720U : height & ~1U, 160U, 3840U);
        const ulong maximumPixels = 3840UL * 2160;
        if ((ulong)width * height > maximumPixels)
        {
            var scale = Math.Sqrt(maximumPixels / ((double)width * height));
            width = Math.Max(160U, (uint)(width * scale) & ~15U);
            height = Math.Max(160U, (uint)(height * scale) & ~1U);
        }
        return (width, height);
    }

    private static string MediaOutputKindLabel(MediaOutputKind kind) => kind switch
    {
        MediaOutputKind.Rtmp => "RTMP",
        MediaOutputKind.Srt => "SRT",
        MediaOutputKind.Whip => "WebRTC/WHIP",
        _ => "MP4",
    };

    private void ShowAdvancedSettings()
    {
        if (SelectedDevice is null || SelectedDevice.IsWireless) return;
        var state = GetOrCreateDeviceState(SelectedDevice);
        var device = SelectedDevice;
        var window = new Windows.AdvancedSettingsWindow(state.AdvancedUsbWidth, state.AdvancedUsbHeight)
        {
            Owner = Application.Current?.MainWindow,
        };
        if (window.ShowDialog() == true)
        {
            state.AdvancedUsbWidth = window.RequestedWidth;
            state.AdvancedUsbHeight = window.RequestedHeight;
            SetRawSettingsStatus($"USB {window.RequestedWidth}×{window.RequestedHeight}");
            AddUiLog(AppLog.Event("advanced usb request saved",
                ("size", $"{window.RequestedWidth}x{window.RequestedHeight}"),
                ("device", AppLog.Device(state.Udid))));
            if (state.HasSession)
                _ = RestartUsbSessionAsync(device, state, "usb_display");
        }
        if (window.DisableAdvancedModeRequested)
        {
            IsAdvancedMode = false;
            AdvancedSettingsCommand.NotifyCanExecuteChanged();
            state.AdvancedUsbWidth = state.AdvancedUsbHeight = 0;
            SetRawSettingsStatus(LocalizationService.Get("AdvancedModeDisabled"));
            if (state.HasSession)
                _ = RestartUsbSessionAsync(device, state, "usb_display");
        }
    }

    private async Task RestartUsbSessionAsync(DeviceViewModel device,
        DeviceCaptureState state, string reason)
    {
        if (_disposed || device.IsWireless || IsBusy || state.ExternalCapture is not null ||
            state.IsStarting || state.IsStopping ||
            state.Handle is not { IsClosed: false, IsInvalid: false } oldHandle ||
            !TryBeginSessionLifecycleOperation(state.Udid)) return;

        IsBusy = true;
        var startSettings = CaptureSessionStartSettings(state);
        var cancellation = _shutdownCancellation.Token;
        var switchingMode = reason == "usb_projection";
        var keepingPreview = false;
        var gateHeld = false;
        CaptureFailureNotice? failure = null;
        var failureStage = CaptureFailureStage.SessionTeardown;
        try
        {
            await _coreGate.WaitAsync(cancellation);
            gateHeld = true;
            if (!IsCurrentSession(state, oldHandle))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!switchingMode) return;
                var message = LocalizationService.Get("CaptureActionDeviceDisconnected");
                failure = new CaptureFailureNotice(message, CaptureFailureStage.DeviceReenumeration,
                    (int)NativeResult.DeviceNotFound);
                throw new InvalidOperationException(message);
            }

            keepingPreview = true;
            DeviceSessionRecoveryStateChanged?.Invoke(state.Udid, true);
            state.IsStopping = true;
            ClearSelectedSessionState(state.Udid);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
                CaptureStatus = LocalizationService.Get("CaptureCleaningDevice");
            await StopMediaOutputForSessionAsync(state.Udid);
            await DisableWiredControlForCaptureTeardownAsync(state.Udid);
            try
            {
                await _sessions.StopAndDestroyAsync(state);
            }
            catch (UsbConfigurationRestoreWarningException) when (switchingMode)
            {
                _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
                if (!await WaitForUsbRestoreAfterModeSwitchAsync(state.Udid, cancellation)) throw;
            }
            cancellation.ThrowIfCancellationRequested();

            state.IsStarting = true;
            failureStage = CaptureFailureStage.UsbPreflight;
            NotifyCaptureSessionChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
                CaptureStatus = LocalizationService.Get("CaptureHandshaking");
            if (switchingMode)
            {
                var preflight = await EnsureSourceReadyAsync(device, cancellation);
                if (!preflight.Success)
                {
                    failure = CaptureErrorGuidance.StartFailureNotice(preflight.ErrorCode,
                        preflight.Message, preflight.FailureKind, preflight.FailureStage);
                    throw new InvalidOperationException(preflight.Message);
                }
            }

            var created = await _sessions.CreateAsync(() => CreateSession(device, startSettings), cancellation);
            if (!created.Success || created.Handle is not { } newHandle)
            {
                failure = CaptureErrorGuidance.StartFailureNotice(created.ErrorCode, created.Message);
                if (created.ErrorCode == (int)NativeResult.UsbConfigurationRestoreWarning)
                    _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
                throw new InvalidOperationException(created.Message);
            }

            _sessions.SetHandle(state, newHandle);
            NotifyCaptureSessionChanged();
            failureStage = CaptureFailureStage.VideoStream;
            var status = await WaitForRestartedUsbFrameAsync(newHandle, cancellation);
            if (status.State == CaptureState.Error && CaptureErrorGuidance.IsUsbWriteTimeout(status) &&
                await HandleFailedCaptureLockedAsync(state, newHandle, status, lifecycleAlreadyOwned: true) &&
                state.Handle is { } recoveredHandle)
                status = await WaitForRestartedUsbFrameAsync(recoveredHandle, cancellation);

            cancellation.ThrowIfCancellationRequested();
            if (status.State != CaptureState.Streaming)
            {
                failure = CaptureErrorGuidance.Notice(status);
                throw new InvalidOperationException(status.Message);
            }

            state.MarkVideoSettingsApplied(
                startSettings.RenderWidth, startSettings.RenderHeight,
                startSettings.FrameRate, startSettings.DecoderPreference,
                startSettings.Brightness, startSettings.Contrast, startSettings.Saturation, startSettings.Gamma);
            ObserveCaptureSession(state, status);
            ObserveMirroringVideo(state, status);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
            {
                _activeCaptureUdid = state.Udid;
                IsCapturing = true;
                NativeCore.SelectPreviewSession(state.Handle);
                OnPropertyChanged(nameof(CurrentSessionHandle));
                CaptureStatus = GetCaptureStatusText(status, wireless: false);
                var appliedMode = UsbProjectionModes.First(option => option.Mode == state.UsbProjectionMode).Label;
                var appliedDecoder = DecoderPreferences.First(option => option.Preference == state.DecoderPreference).Label;
                switch (reason)
                {
                    case "decoder_preference":
                        SetSettingsStatus("DecoderPreferenceAppliedFormat", appliedDecoder);
                        break;
                    case "image_adjustments":
                        SetSettingsStatus("ImageAdjustmentsApplied");
                        break;
                    case "usb_display":
                        SetSettingsStatus("VideoPipelineAppliedFormat",
                            $"{state.AdvancedUsbWidth}x{state.AdvancedUsbHeight}");
                        break;
                    default:
                        SetSettingsStatus("UsbProjectionModeAppliedFormat", appliedMode);
                        break;
                }
            }
            AddUiLog(AppLog.Event("video pipeline restarted",
                ("reason", reason), ("mode", state.UsbProjectionMode),
                ("decoder", state.DecoderPreference), ("device", AppLog.Device(state.Udid))));
            AddDiagnosticLog(AppLog.Event("video_pipeline_restart_complete",
                ("reason", reason), ("mode", state.UsbProjectionMode),
                ("device", AppLog.Device(state.Udid)),
                ("handle", AppLog.Handle(state.Handle?.RawHandle ?? 0)),
                ("video_frames", status.VideoFrames), ("size", $"{status.Width}x{status.Height}")));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            AddDiagnosticLog(AppLog.Event("video_pipeline_restart_cancelled",
                ("reason", reason), ("device", AppLog.Device(state.Udid))));
        }
        catch (Exception error)
        {
            if (error is UsbConfigurationRestoreWarningException warning)
            {
                if (!_usbRestoreRecovery.IsBlocked(state.Udid))
                    _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
                failure = new CaptureFailureNotice(LocalizationService.Get("CaptureUsbRestoreReplugRequired"),
                    CaptureFailureStage.SessionTeardown, warning.ErrorCode);
            }
            failure ??= failureStage switch
            {
                CaptureFailureStage.SessionTeardown => new CaptureFailureNotice(
                    LocalizationService.Get("CaptureActionWaitForCleanup"), failureStage,
                    (int)NativeResult.SessionTeardownFailed),
                CaptureFailureStage.VideoStream => new CaptureFailureNotice(
                    LocalizationService.Get("CaptureActionVideoRetry"), failureStage, 0),
                _ => CaptureErrorGuidance.StartFailureNotice((int)NativeResult.TransportUnavailable, error.Message),
            };
            SetRawSettingsStatus(failure.Value.Message);
            AddDiagnosticLog(AppLog.Event("video_pipeline_restart_failed",
                ("reason", reason), ("mode", state.UsbProjectionMode),
                ("device", AppLog.Device(state.Udid)), ("error", AppLog.Error(error))));
            if (keepingPreview && state.HasSession)
            {
                try { await _sessions.StopAndDestroyAsync(state); }
                catch (UsbConfigurationRestoreWarningException)
                {
                    _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
                }
                catch (Exception cleanupError)
                {
                    DiagnosticLogger.Exception("capture", "restart_cleanup_failed",
                        cleanupError, ("device", AppLog.Device(state.Udid)));
                }
            }
            if (keepingPreview) ClearSelectedSessionState(state.Udid);
            if (switchingMode && DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
                CaptureStatus = failure.Value.Message;
        }
        finally
        {
            if (keepingPreview)
            {
                state.IsStarting = false;
                state.IsStopping = false;
            }
            if (gateHeld) _coreGate.Release();
            EndSessionLifecycleOperation(state.Udid);
            IsBusy = false;
            if (keepingPreview) DeviceSessionRecoveryStateChanged?.Invoke(state.Udid, false);
            NotifyCaptureSessionChanged();
        }
        if (!_disposed && failure is { } restartFailure)
            await ShowCaptureErrorNoticeAsync(
                LocalizationService.Format(switchingMode ? "UsbProjectionModeSwitchFailedFormat" :
                    "DeviceCaptureErrorTitleFormat", device.DisplayName),
                restartFailure, state.Udid);
    }

    private async Task<bool> WaitForUsbRestoreAfterModeSwitchAsync(string udid, CancellationToken cancellation)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(500, cancellation);
            try
            {
                var inventory = await Task.Run(() => _core.GetDevices(refreshMetadata: true), cancellation);
                ObserveUsbRestoreInventory(inventory, metadataCurrent: true);
            }
            catch (UsbDeviceRefreshDeferredException) { continue; }
            if (!_usbRestoreRecovery.IsBlocked(udid)) return true;
        }
        return false;
    }

    private async Task<NativeCaptureStatus> WaitForRestartedUsbFrameAsync(
        NativeSessionHandle handle, CancellationToken cancellation)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(90))
        {
            await Task.Delay(250, cancellation);
            var status = await Task.Run(() => _captureStatusReader(handle), cancellation);
            if (status.State is CaptureState.Error or CaptureState.Stopped ||
                (status.State == CaptureState.Streaming && !status.IsVideoFramePending &&
                 status.VideoFrames > 0 && status.Width > 0 && status.Height > 0))
                return status;
        }
        throw new InvalidOperationException("USB capture session did not deliver its first frame before the readiness timeout");
    }

    // Snapshot before ShutdownAsync revokes handles. Native teardown is serial
    // across devices and may need protocol drain, restore lease, helper and PnP
    // observation. The 45s base also covers both bridge-stop budgets and other
    // bounded shutdown stages. A healthy shutdown still completes immediately.
    // An affected USB port may require up to 60s for administrator consent,
    // followed by a bounded cycle and a fresh Apple-management observation.
    internal TimeSpan NormalShutdownTimeout => TimeSpan.FromSeconds(45 + 110 *
        _sessions.Values.Count(state => state.HasSession || state.IsStarting || state.IsStopping)) +
        MediaOutputShutdownTimeout;

    private TimeSpan MediaOutputShutdownTimeout => _deviceOutputs.Values.Any(output => output.IsRecording)
        ? MediaOutputService.RecordingFinalizationTimeout + TimeSpan.FromSeconds(5)
        : _deviceOutputs.Values.Any(output => output.IsStreaming)
            ? MediaOutputService.StreamShutdownTimeout + TimeSpan.FromSeconds(5)
            : TimeSpan.FromSeconds(2);

    internal async Task ShutdownAsync()
    {
        if (_disposed) return;
        var shutdownTimer = Stopwatch.StartNew();
        // Shutdown runs from WPF's close path. A native USB/GATT call that
        // never completes must not keep that path blocked indefinitely. Each
        // stage below is therefore best-effort and bounded; process teardown
        // is safer than leaving the window in an unresponsive state.
        var shutdownStageTimeout = TimeSpan.FromMilliseconds(1500);
        var mediaOutputTimeout = MediaOutputShutdownTimeout;
        // Bridge stop allows extra time to release a phone-side media stream.
        // Do not change USB configuration while that bridge still owns mux I/O.
        var controlShutdownTimeout = TimeSpan.FromSeconds(15);
        AddDiagnosticLog(AppLog.Event("app_shutdown_begin",
            ("sessions", _sessions.Values.Count(state => state.HasSession)),
            ("media_cast", _isMediaCasting), ("uptime_ms", _lifetime.ElapsedMilliseconds)));
        foreach (var window in _imageSettingsWindows.Values.ToArray())
            window.CloseForShutdown();
        _imageSettingsWindows.Clear();
        FlushPreviewAudioSettings();
        _disposed = true;
        _shutdownCancellation.Cancel();
        var monitors = _usbVolumeMonitors.Values.ToArray();
        foreach (var udid in _usbVolumeMonitors.Keys.ToArray()) StopUsbVolumeMonitor(udid);
        await AwaitShutdownStageAsync("stop_usb_volume", Task.WhenAll(monitors.Select(m => m.Completion)),
            TimeSpan.FromSeconds(3));
        // The independent settings adapter probe may also be in a non-cancellable
        // vendor SDK call. Cancellation only prevents the next call, not this one.
        var frameWork = Task.WhenAll(_frameLoadTask ?? Task.CompletedTask, _adapterProbe ?? Task.CompletedTask);
        await AwaitShutdownStageAsync("stop_frame_components", frameWork, TimeSpan.FromSeconds(5));
        await AwaitShutdownStageAsync("stop_bluetooth_obs", StopBluetoothObsAsync(), shutdownStageTimeout);
        _clipboardSyncState?.Stop();
        _reverseBindings.ProfilesChanged -= QueueDeviceCardRefresh;
        if (_selectedDevice is not null) _selectedDevice.PropertyChanged -= OnSelectedDeviceNameChanged;
        await AwaitShutdownStageAsync("unmap_explorer_drive", StopExplorerMappingAsync(), TimeSpan.FromSeconds(12));
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        await AwaitShutdownStageAsync("disable_usb_control",
            Task.WhenAll(_deviceControls.Values.ToArray().Select(DisableUsbControlAsync)), controlShutdownTimeout);
        await AwaitShutdownStageAsync("disable_wireless_control",
            Task.WhenAll(_deviceControls.Values.ToArray().Select(DisableWirelessControlAsync)), controlShutdownTimeout);
        await AwaitShutdownStageAsync("dispose_bluetooth_control",
            _bluetoothControl.DisposeAsync().AsTask(), shutdownStageTimeout);
        _virtualCamera.StatusChanged -= OnMediaOutputStatusChanged;
        await AwaitShutdownStageAsync("dispose_media_output",
            DisposeMediaOutputAsync(), mediaOutputTimeout);
        // The bounded wait may have timed out. Other cleanup may have given the
        // loader/probe time to finish; if not, leave the core and crash guard
        // intact for process teardown rather than racing a native SDK call.
        if (!frameWork.IsCompleted)
        {
            AddDiagnosticLog(AppLog.Event("app_shutdown_core_skipped_frame_work_pending",
                ("elapsed_ms", shutdownTimer.ElapsedMilliseconds)));
            return;
        }
        AddDiagnosticLog(AppLog.Event("app_shutdown_wait_core_gate"));
        var coreGateHeld = false;
        try
        {
            coreGateHeld = await _coreGate.WaitAsync(shutdownStageTimeout);
            if (!coreGateHeld)
            {
                AddDiagnosticLog(AppLog.Event("app_shutdown_core_gate_timeout",
                    ("elapsed_ms", shutdownTimer.ElapsedMilliseconds),
                    ("limit_ms", shutdownStageTimeout.TotalMilliseconds)));
                return;
            }
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("app_shutdown_core_gate_failed",
                ("elapsed_ms", shutdownTimer.ElapsedMilliseconds),
                ("error", AppLog.Error(error))));
            return;
        }
        AddDiagnosticLog(AppLog.Event("app_shutdown_core_gate_acquired"));
        try
        {
            await _shutdownCoordinator.StopAndDisposeOnceAsync(
                async () =>
                {
                    try
                    {
                        foreach (var session in _sessions.Values.Where(value => value.HasSession).ToArray())
                        {
                            AddDiagnosticLog(AppLog.Event("app_shutdown_stop_session",
                                ("device", AppLog.Device(session.Udid)),
                                ("handle", AppLog.Handle(session.Handle?.RawHandle ?? 0))));
                            try
                            {
                                await _sessions.StopAndDestroyAsync(session);
                            }
                            catch (UsbConfigurationRestoreWarningException warning)
                            {
                                AddDiagnosticLog(AppLog.Event("app_shutdown_stop_warning",
                                    ("device", AppLog.Device(session.Udid)),
                                    ("warning_code", warning.ErrorCode),
                                    ("warning", AppLog.Message(warning.Message))));
                            }
                        }
                        // Defensive cleanup for a legacy session created by an
                        // older component in the same process.
                        await Task.Run(_core.StopCapture);
                    }
                    finally
                    {
                        NotifyCaptureSessionChanged();
                        _activeCaptureUdid = null;
                        IsCapturing = false;
                    }
                },
                async () =>
                {
                    AddDiagnosticLog(AppLog.Event("app_shutdown_core_dispose_begin",
                        ("elapsed_ms", shutdownTimer.ElapsedMilliseconds)));
                    // Detach even if native shutdown fails; only a successful join
                    // of the preview workers and initializers permits guard cleanup.
                    await _mfg.DisposeCoreAndDetachFirstGenerationAsync(() => Task.Run(_core.Dispose));
                });
        }
        catch (Exception error)
        {
            // Keep the exception in the native log before releasing the gate;
            // the window owner can still complete its best-effort close path.
            try
            {
                AddDiagnosticLog(AppLog.Event("app_shutdown_failed",
                    ("elapsed_ms", shutdownTimer.ElapsedMilliseconds),
                    ("error", AppLog.Error(error))));
            }
            catch (Exception loggingError)
            {
                DiagnosticLogger.Exception("logging", "shutdown_log_failed",
                    loggingError);
            }
            throw;
        }
        finally
        {
            if (coreGateHeld) _coreGate.Release();
        }
    }

    private async Task DisposeMediaOutputAsync()
    {
        try
        {
            try { await Task.WhenAll(_deviceOutputs.Values.Select(output => output.DisposeAsync().AsTask())); }
            finally { await _virtualCamera.DisposeAsync(); }
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("media_output_shutdown_failed",
                ("error", AppLog.Error(error))));
        }
    }

    private async Task AwaitShutdownStageAsync(string stage, Task operation,
        TimeSpan timeout)
    {
        try
        {
            var completed = await Task.WhenAny(operation, Task.Delay(timeout))
                .ConfigureAwait(false);
            if (!ReferenceEquals(completed, operation))
            {
                AddDiagnosticLog(AppLog.Event("app_shutdown_stage_timeout",
                    ("stage", stage), ("elapsed_ms", timeout.TotalMilliseconds)));
                _ = operation.ContinueWith(task =>
                {
                    if (task.Exception is not null)
                        DiagnosticLogger.Exception("shutdown",
                            "late_shutdown_stage_failed",
                            task.Exception.GetBaseException(), ("stage", stage));
                }, TaskScheduler.Default);
                return;
            }
            await operation.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            AddDiagnosticLog(AppLog.Event("app_shutdown_stage_failed",
                ("stage", stage), ("error", AppLog.Error(error))));
        }
    }

    private void ClearSelectedSessionState(string udid)
    {
        if (!DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid)) return;
        NativeCore.SelectPreviewSession(null);
        _activeCaptureUdid = null;
        IsCapturing = false;
        NotifyCaptureSessionChanged();
        OnPropertyChanged(nameof(CurrentSessionHandle));
        ResetPreviewState();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name is nameof(SelectedDevice) or nameof(CanToggleBluetoothControl) or nameof(CanToggleWiredControl)
            or nameof(UsbControlStatus) or nameof(BluetoothControlStatus) or nameof(HasMirroringVideo))
            NotifyUnifiedControl();
        if (name is nameof(SelectedName) or nameof(SelectedControlCapabilities))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ClipboardTarget)));
        if (name is nameof(CanUseVisualPreviewTools) or nameof(IsVirtualCameraOutputRunning))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenPreviewMediaOutput)));
        if (name == nameof(CanUseVisualPreviewTools))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanTogglePreviewWindow)));
    }
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
