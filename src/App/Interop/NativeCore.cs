using System.Runtime.InteropServices;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Interop;

internal readonly record struct PreviewInterpolationOptions(uint Fps, uint Mode, uint Adapter, uint Multiplier = 0);

internal enum NativeResult : int
{
    Ok = 0,
    BufferTooSmall = -3,
    TransportUnavailable = -4,
    DeviceNotFound = -6,
    CaptureBackendUnavailable = -7,
    SessionAlreadyExists = -8,
    DriverSafetyBlocked = -9,
    UsbConfigurationNotReady = -10,
    SessionTeardownFailed = -11,
    UsbConfigurationRestoreWarning = -12,
}

internal sealed class NativeSessionHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
{
    public NativeSessionHandle() : base(ownsHandle: true) { }

    // Construct from a raw native handle obtained via out parameter. Takes
    // ownership by default; tests can wrap fake handles without owning them.
    internal NativeSessionHandle(ulong handle, bool ownsHandle = true) : base(ownsHandle)
    {
        SetHandle((IntPtr)handle);
    }

    internal ulong RawHandle => IsClosed || IsInvalid ? 0UL : (ulong)DangerousGetHandle();

    protected override bool ReleaseHandle()
    {
        // Best-effort destroy. im_session_destroy is void and tolerant of
        // already-released handles.
        NativeCore.im_session_destroy((ulong)handle);
        return true;
    }
}

internal readonly record struct NativeSessionCreateResult(
    bool Success, NativeSessionHandle? Handle, int ErrorCode, string Message);

internal sealed class UsbDeviceRefreshDeferredException(string message)
    : InvalidOperationException(message);

internal sealed class UsbConfigurationRestoreWarningException(
    string message, int errorCode) : InvalidOperationException(message)
{
    internal int ErrorCode { get; } = errorCode;
}

internal enum ConnectionState : int
{
    Disconnected,
    UsbPresentNoMux,
    Connected,
    Paired,
    Ready,
    Error,
}

internal enum CaptureState : int
{
    Idle,
    ActivatingUsb,
    WaitingForDevice,
    Handshaking,
    Streaming,
    Stopping,
    Stopped,
    Error,
}

internal enum CaptureFailureKind : int
{
    None,
    UsbConnection,
    SessionCreation,
    Driver,
    VideoStream,
    InvalidVideoDimensions,
    NoVideoFrames,
    SystemClosed,
    DeviceDisconnected,
    Timeout,
    ExistingSession,
    ChildProcessExited,
    Unknown = 100,
}

internal enum CaptureFailureStage : int
{
    None,
    UsbPreflight,
    UsbActivation,
    DeviceReenumeration,
    InterfaceOpen,
    QuickTimeHandshake,
    VideoStream,
    Decoder,
    SessionTeardown,
    DeviceDiscovery,
}

internal enum MonitorHdrCapability : uint
{
    Unknown,
    Sdr,
    Hdr,
}

internal enum DecoderSwitchState : uint
{
    Applied,
    Pending,
    Failed,
}

internal enum DecoderRuntimeMode : uint
{
    Unknown,
    Hardware,
    Software,
    External,
}

internal enum MediaCastPlaybackStatus : uint
{
    Unknown = 0,
    Playing = 1,
    Paused = 2,
    Loading = 3,
    Stopped = 4,
    Failed = 5,
    Completed = 6,
}

internal enum MediaCastCommand : uint
{
    None,
    Play,
    Stop,
    Pause,
    Resume,
    Seek,
    Volume,
}

[Flags]
internal enum MediaCastFlags : uint
{
    None = 0,
    MuteSpecified = 1,
    Muted = 2,
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeDeviceInfo
{
    public uint StructSize;
    public uint ApiVersion;
    public uint DeviceId;
    public uint MuxPort;
    public ConnectionState State;
    public int UsbConnected;
    public int PairRecordPresent;
    public int LockdownAccessible;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Udid;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ProductType;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string OsVersion;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ConnectionType;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 192)] public string Status;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeDeviceAppearance
{
    public uint StructSize;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceColor;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string EnclosureColor;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string HousingColor;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeEnvironmentInfo
{
    public uint StructSize;
    public uint ApiVersion;
    public int ServiceInstalled;
    public int ServiceRunning;
    public int StandardMuxAvailable;
    public int CaptureMuxAvailable;
    public uint PhysicalAppleUsbDevices;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)] public string Diagnostic;
    public int LibUsbRuntimeAvailable;
    public int UsbDkBackendAvailable;
    public uint LibUsbAppleDevices;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string LibUsbVersion;
    public int UsbDkBackendKnown;
    public int LibUsbAppleDevicesKnown;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeCaptureStatus
{
    public uint StructSize;
    public uint ApiVersion;
    public CaptureState State;
    public uint Width;
    public uint Height;
    public double Fps;
    public double LatencyMs;
    public ulong VideoFrames;
    public ulong AudioPackets;
    public uint AudioSampleRate;
    public uint AudioChannels;
    public CaptureFailureKind FailureKind;
    public CaptureFailureStage FailureStage;
    public int ErrorCode;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 192)] public string Message;

    internal readonly bool HasUsbOrientationWarning =>
        State == CaptureState.Streaming && Message == "USB_ORIENTATION_UNAVAILABLE";

    internal readonly bool UsbOrientationRetriesExhausted =>
        State == CaptureState.Streaming && Message == "USB_ORIENTATION_RETRIES_EXHAUSTED";

    internal readonly bool IsVideoFramePending => Message == "VIDEO_FRAME_PENDING";
    // A pending stream may report the encoder canvas before the first
    // display-oriented frame is available. Never size a preview from it.
    internal readonly bool HasDisplayGeometry => !IsVideoFramePending && Width != 0 && Height != 0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeVideoOutputStatus
{
    public uint StructSize;
    public uint ApiVersion;
    public MonitorHdrCapability MonitorHdrCapability;
    public int SourceHdrKnown;
    public int SourceHdr;
    public int ActualHdrSurface;
    public int HdrEffective;
    public uint RequestedColorOutputPreference;
    public uint RequestedDecoderPreference;
    public uint AppliedDecoderPreference;
    public DecoderSwitchState DecoderSwitchState;
    public DecoderRuntimeMode DecoderRuntimeMode;
    public ulong RequestedDecoderGeneration;
    public ulong AppliedDecoderGeneration;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeVideoFrameInfo
{
    public uint StructSize;
    public uint ApiVersion;
    public uint Width;
    public uint Height;
    public uint Stride;
    public uint PixelFormat;
    public long Timestamp100Ns;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeAudioPacketInfo
{
    public uint StructSize;
    public uint ApiVersion;
    public ulong Sequence;
    public uint SampleRate;
    public ushort Channels;
    public ushort BitsPerSample;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeCaptureOptions
{
    public uint StructSize;
    public uint ApiVersion;
    public uint RequestedWidth;
    public uint RequestedHeight;
    public uint TargetFps;
    public int PlayAudio;
    public float AudioVolume;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 5)] public uint[] Reserved;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeMediaCastRequest
{
    public uint StructSize;
    public uint ApiVersion;
    public ulong CommandId;
    public MediaCastCommand Command;
    public uint Reserved;
    public double Duration;
    public double StartPosition;
    public double Volume;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16384)] public string Url;
}

public sealed record VideoFrame(uint Width, uint Height, uint Stride, long Timestamp100Ns, byte[] Pixels)
{
    internal int? DeviceOrientationTurns { get; init; }
}
internal sealed record Nv12VideoFrame(uint Width, uint Height, uint Stride,
    long Timestamp100Ns, byte[] Pixels)
{
    internal long ContentTimeNs { get; init; }
}
internal sealed record AudioPacket(ulong Sequence, uint SampleRate,
    ushort Channels, ushort BitsPerSample, byte[] Pcm);
internal sealed record MediaCastRequest(ulong CommandId, MediaCastCommand Command,
    MediaCastFlags Flags, string Url, double Duration, double StartPosition,
    double Volume);

internal enum AirPlayMusicCommand : uint { Previous = 1, PlayPause = 2, Next = 3, Play = 4, Pause = 5 }

internal sealed record AirPlayMusicInfo(ulong Generation, ulong Revision, string Title,
    string Artist, byte[]? Artwork, bool CanControl)
{
    internal ulong ArtworkRevision { get; init; }
    internal uint TrackNumber { get; init; }
    internal bool? SenderPaused { get; init; }
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeWirelessMusicInfo
{
    public ulong Generation, Revision, ArtworkRevision;
    public uint TitleBytes, ArtistBytes, ArtworkBytes, ControlFlags;
}

internal sealed partial class NativeCore : IDisposable
{
    private const string Library = "iPhoneMirror.Core";

    internal sealed class DlssOutput : SafeHandle
    {
        public DlssOutput() : base(0, true) { }
        public override bool IsInvalid => handle == 0;

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern DlssOutput im_session_open_dlss_output(ulong session,
            uint width, uint height);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int im_read_dlss_output(DlssOutput output,
            long time, long interval, [Out] byte[] pixels, uint size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int im_read_dlss_output_timed(DlssOutput output,
            long time, long interval, [Out] byte[] pixels, uint size, out long contentNs);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void im_close_dlss_output(nint output);

        internal static DlssOutput? Open(ulong session, uint width, uint height, bool requireTiming = false)
        {
            if (session == 0) return null;
            try
            {
                var result = im_session_open_dlss_output(session, width, height);
                if (!result.IsInvalid)
                {
                    // Probe the additive ABI without consuming a frame. Older cores
                    // fall back to raw-only output instead of mixing unorderable sources.
                    try
                    {
                        if (requireTiming) im_read_dlss_output_timed(result, 0, 0, [], 0, out _);
                        return result;
                    }
                    catch { result.Dispose(); throw; }
                }
                result.Dispose();
            }
            catch (EntryPointNotFoundException) { } // Previous core without preview output support.
            catch (DllNotFoundException) { }
            return null;
        }

        internal int Read(long time, long interval, byte[] pixels) =>
            im_read_dlss_output(this, time, interval, pixels, (uint)pixels.Length);

        internal int ReadTimed(long time, long interval, byte[] pixels, out long contentNs) =>
            im_read_dlss_output_timed(this, time, interval, pixels, (uint)pixels.Length, out contentNs);

        protected override bool ReleaseHandle()
        {
            im_close_dlss_output(handle);
            return true;
        }
    }

    internal sealed class PreviewRecording : SafeHandle
    {
        public PreviewRecording() : base(0, true) { }
        public override bool IsInvalid => handle == 0;

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern PreviewRecording im_session_open_preview_recording(ulong session,
            uint width, uint height);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int im_arm_preview_recording(PreviewRecording handle, long epoch);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void im_stop_preview_recording(PreviewRecording handle, long cutoff);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int im_read_preview_recording(PreviewRecording handle,
            [Out] byte[] pixels, uint size, out long time, out ulong submitted, uint timeout);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void im_close_preview_recording(nint handle);

        internal static PreviewRecording? Open(ulong session, uint width, uint height)
        {
            try
            {
                var result = im_session_open_preview_recording(session, width, height);
                if (!result.IsInvalid) return result;
                result.Dispose();
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
            return null;
        }

        internal bool Arm(long epoch) => im_arm_preview_recording(this, epoch) != 0;
        internal void Stop(long cutoff) => im_stop_preview_recording(this, cutoff);
        internal int Read(byte[] pixels, out long time, out ulong submitted) =>
            im_read_preview_recording(this, pixels, (uint)pixels.Length, out time, out submitted, 50);
        protected override bool ReleaseHandle()
        {
            im_close_preview_recording(handle);
            return true;
        }
    }

    private bool _initialized;
    private byte[]? _frameBuffer;
    private byte[]? _outputFrameBuffer;

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_initialize();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void im_shutdown();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl,
        CharSet = CharSet.Unicode)]
    private static extern int im_log_message(
        [MarshalAs(UnmanagedType.LPWStr)] string message);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_refresh_devices([Out] NativeDeviceInfo[]? devices, ref uint count);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_refresh_devices_ex([Out] NativeDeviceInfo[]? devices,
        ref uint count, int refreshMetadata);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_wireless_receiver_start(
        [MarshalAs(UnmanagedType.LPWStr)] string receiverName,
        [MarshalAs(UnmanagedType.LPWStr)] string hostPath);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_wireless_receiver_start_ex(
        [MarshalAs(UnmanagedType.LPWStr)] string receiverName,
        [MarshalAs(UnmanagedType.LPWStr)] string hostPath,
        uint width, uint height, uint frameRate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_wireless_receiver_start_with_port(
        [MarshalAs(UnmanagedType.LPWStr)] string receiverName,
        [MarshalAs(UnmanagedType.LPWStr)] string hostPath,
        uint width, uint height, uint frameRate, uint raopPort);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_wireless_receiver_start_uxplay(
        string receiverName, string hostPath, string uxPlayPath, uint width, uint height, uint frameRate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void im_wireless_receiver_stop();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_wireless_receiver_get_status(out int running, out int ready);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern int im_wireless_music_read(string deviceId, ulong knownRevision,
        ulong knownArtworkRevision, out NativeWirelessMusicInfo info, [Out] byte[]? text,
        uint textCapacity, [Out] byte[]? artwork, uint artworkCapacity);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern int im_wireless_music_control(string deviceId, ulong generation,
        AirPlayMusicCommand command);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_refresh_wireless_devices(
        [Out] NativeDeviceInfo[]? devices, ref uint count);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_media_cast_receiver_start(
        [MarshalAs(UnmanagedType.LPWStr)] string receiverName,
        [MarshalAs(UnmanagedType.LPWStr)] string hostPath);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void im_media_cast_receiver_stop();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_media_cast_receiver_get_status(out int running, out int ready);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_media_cast_get_request(ref NativeMediaCastRequest request);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_media_cast_set_playback_state_ex(
        ulong commandId, double duration, double position, double rate,
        MediaCastPlaybackStatus status);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_media_cast_request_stop();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_get_environment(ref NativeEnvironmentInfo environment);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_is_libusb0_device_available(
        [MarshalAs(UnmanagedType.LPWStr)] string udid, out int available);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_start_capture([MarshalAs(UnmanagedType.LPWStr)] string udid);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_start_capture_ex(
        [MarshalAs(UnmanagedType.LPWStr)] string udid, int playAudio);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_stop_capture();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_set_audio_enabled(int enabled);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_set_audio_volume(float volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_set_video_preferences(uint width, uint height, uint maxFps);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_get_capture_status(ref NativeCaptureStatus status);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_copy_latest_video_frame(
        ref NativeVideoFrameInfo info, [Out] byte[]? buffer, ref uint bufferSize);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_attach_preview_window(nint hwnd);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void im_detach_preview_window();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_force_preview_refresh();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_set_preview_corner_profile(float normalizedRadius, float curveExponent);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_window_opacity(ulong handle, nint hwnd, float opacity);

    internal static bool SetDeviceWindowOpacity(ulong handle, nint hwnd, double opacity)
    {
        if (handle == 0 || hwnd == 0 || !double.IsFinite(opacity)) return false;
        try { return im_session_set_window_opacity(handle, hwnd, (float)Math.Clamp(opacity, 0.1, 1.0)) == 0; }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-window-opacity", "native",
                "window_opacity_unavailable", error);
            return false;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_session_create([MarshalAs(UnmanagedType.LPWStr)] string udid,
        ref NativeCaptureOptions options, out ulong handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_wireless_session_create(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
        ref NativeCaptureOptions options, out ulong handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_stop(ulong handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void im_session_destroy(ulong handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_get_status(ulong handle, ref NativeCaptureStatus status);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_get_video_output_status(ulong handle, nint hwnd,
        ref NativeVideoOutputStatus status);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_attach_preview(ulong handle, nint hwnd);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void im_session_detach_preview(ulong handle, nint hwnd);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern double im_session_preview_rate(ulong handle, nint hwnd, out uint mode, out uint target);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_interpolation_ex(ulong handle, uint fps, uint mode, uint adapter, uint multiplier);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int im_get_preview_adapter(uint index, out uint key, System.Text.StringBuilder name, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int NativeDlssLifecycleCallback(uint lifecycleEvent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int im_set_frame_runtime([MarshalAs(UnmanagedType.LPWStr)] string directory);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void im_set_dlss_lifecycle_callback(NativeDlssLifecycleCallback? callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint im_get_preview_adapter_capabilities(uint key);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_video_preferences(ulong handle, uint width, uint height, uint fps);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_pipeline_preferences(ulong handle,
        uint decoderPreference, uint colorOutputPreference);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_image_adjustments(ulong handle,
        float brightness, float contrast, float saturation, float gamma);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_audio_enabled(ulong handle, int enabled);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_audio_volume(ulong handle, float volume);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_corner_profile(ulong handle, float radius, float exponent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_try_get_latest_video_size(ulong handle, out uint width, out uint height);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_try_get_latest_video_geometry(ulong handle, out uint width, out uint height, out int orientationTurns);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_copy_latest_video_frame(ulong handle,
        ref NativeVideoFrameInfo info, [Out] byte[]? buffer, ref uint bufferSize,
        uint maxWidth, uint maxHeight);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_copy_latest_video_frame_with_orientation(ulong handle,
        ref NativeVideoFrameInfo info, [Out] byte[]? buffer, ref uint bufferSize,
        uint maxWidth, uint maxHeight, out int orientationTurns);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_copy_latest_video_frame_nv12(ulong handle,
        ref NativeVideoFrameInfo info, [Out] byte[]? buffer, ref uint bufferSize,
        uint outputWidth, uint outputHeight);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_copy_latest_video_frame_nv12_timed(ulong handle,
        ref NativeVideoFrameInfo info, [Out] byte[]? buffer, ref uint bufferSize,
        uint outputWidth, uint outputHeight, out long contentNs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_copy_next_audio_packet(ulong handle,
        ulong afterSequence, ref NativeAudioPacketInfo info, [Out] byte[]? buffer,
        ref uint bufferSize);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_force_preview_refresh(ulong handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_get_latest_video_timestamp(ulong handle,
        out long timestamp100Ns);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_window_corner_profile(ulong handle, nint hwnd,
        float radius, float exponent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_window_rotation(ulong handle, nint hwnd,
        int quarterTurns);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint im_last_error();

    private static long _selectedPreviewSession;
    private static nint _selectedPreviewWindow;
    private static readonly object PreviewSelectionGate = new();

    internal static void SelectPreviewSession(NativeSessionHandle? handle)
    {
        // _selectedPreviewSession stays a raw long to avoid SafeHandle finalizer
        // ordering issues on cross-thread access. We only extract the raw value
        // here; the SafeHandle itself remains owned by the caller.
        var raw = handle?.RawHandle ?? 0;
        lock (PreviewSelectionGate)
        {
            var previous = unchecked((ulong)_selectedPreviewSession);
            if (previous == raw) return;

            // Release the HWND before publishing its new owner. Flip-model
            // swap chains cannot overlap on the same window, even briefly.
            if (_selectedPreviewWindow != 0)
            {
                if (previous != 0)
                    im_session_detach_preview(previous, _selectedPreviewWindow);
                else
                    im_detach_preview_window();
                PreviewWindowProperties.ResetFrameGeometry(_selectedPreviewWindow);
            }
            else if (previous == 0 && raw != 0)
            {
                im_detach_preview_window();
            }

            _selectedPreviewSession = unchecked((long)raw);
        }
    }

    internal static bool AttachPreviewWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        lock (PreviewSelectionGate)
        {
            var handle = unchecked((ulong)_selectedPreviewSession);
            var attached = handle != 0 ? im_session_attach_preview(handle, hwnd) == 0
                : im_attach_preview_window(hwnd) == 0;
            if (attached) _selectedPreviewWindow = hwnd;
            return attached;
        }
    }

    internal static void DetachPreviewWindow()
    {
        lock (PreviewSelectionGate)
        {
            var handle = unchecked((ulong)_selectedPreviewSession);
            if (handle != 0 && _selectedPreviewWindow != 0)
                im_session_detach_preview(handle, _selectedPreviewWindow);
            else im_detach_preview_window();
            if (_selectedPreviewWindow != 0) PreviewWindowProperties.ResetFrameGeometry(_selectedPreviewWindow);
            _selectedPreviewWindow = 0;
        }
    }

    internal static bool AttachDevicePreview(NativeSessionHandle handle, nint hwnd) =>
        handle is not null && !handle.IsInvalid && hwnd != 0 &&
        im_session_attach_preview(handle.RawHandle, hwnd) == 0;

    // Overload accepting a raw ulong handle. Used by NativePreviewWindow which
    // only stores the raw identity (the SafeHandle is owned by DeviceCaptureState).
    internal static bool AttachDevicePreview(ulong handle, nint hwnd) =>
        handle != 0 && hwnd != 0 && im_session_attach_preview(handle, hwnd) == 0;

    internal static void DetachDevicePreview(NativeSessionHandle handle, nint hwnd)
    {
        if (handle is null || handle.IsInvalid || hwnd == 0) return;
        im_session_detach_preview(handle.RawHandle, hwnd);
    }

    internal static void DetachDevicePreview(ulong handle, nint hwnd)
    {
        if (handle != 0 && hwnd != 0) im_session_detach_preview(handle, hwnd);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_window_phone_frame(ulong handle, nint hwnd, int enabled);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_set_window_device_frame(ulong handle, nint hwnd, uint width, uint height,
        byte[] bgra, byte[] mask, float x, float y, float w, float h);

    internal static bool SetDeviceWindowFrameArtwork(ulong handle, nint hwnd, Services.DeviceFrameProfile frame) =>
        im_session_set_window_device_frame(handle, hwnd, (uint)frame.FrameWidth, (uint)frame.FrameHeight,
            frame.Pixels, frame.Mask, frame.ScreenX / (float)frame.FrameWidth, frame.ScreenY / (float)frame.FrameHeight,
            frame.ScreenWidth / (float)frame.FrameWidth, frame.ScreenHeight / (float)frame.FrameHeight) == 0;

    internal static bool SetDeviceWindowPhoneFrame(ulong handle, nint hwnd, bool enabled) =>
        im_session_set_window_phone_frame(handle, hwnd, enabled ? 1 : 0) == 0;

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_session_get_window_phone_frame_orientation(ulong handle, nint hwnd);

    internal static int GetDeviceWindowPhoneFrameOrientation(ulong handle, nint hwnd)
    {
        if (handle == 0 || hwnd == 0) return -1;
        try { return im_session_get_window_phone_frame_orientation(handle, hwnd); }
        catch (EntryPointNotFoundException) { return -1; }
    }

    internal static bool SetDeviceWindowCornerProfile(NativeSessionHandle handle, nint hwnd,
        double radius, double exponent) => handle is not null && !handle.IsInvalid && hwnd != 0 &&
        im_session_set_window_corner_profile(handle.RawHandle, hwnd,
            Math.Clamp((float)radius, 0, 0.5f), Math.Clamp((float)exponent, 1.5f, 8)) == 0;

    internal static bool SetDeviceWindowCornerProfile(ulong handle, nint hwnd,
        double radius, double exponent) => handle != 0 && hwnd != 0 &&
        im_session_set_window_corner_profile(handle, hwnd,
            Math.Clamp((float)radius, 0, 0.5f), Math.Clamp((float)exponent, 1.5f, 8)) == 0;

    internal static bool SetDeviceWindowRotation(NativeSessionHandle handle, nint hwnd, int turns) =>
        handle is not null && !handle.IsInvalid && hwnd != 0 &&
        im_session_set_window_rotation(handle.RawHandle, hwnd, turns) == 0;

    internal static bool SetDeviceWindowRotation(ulong handle, nint hwnd, int turns) =>
        handle != 0 && hwnd != 0 && im_session_set_window_rotation(handle, hwnd, turns) == 0;

    internal static bool ForcePreviewRefresh()
    {
        try
        {
            lock (PreviewSelectionGate)
            {
                var handle = unchecked((ulong)_selectedPreviewSession);
                return (handle != 0 ? im_session_force_preview_refresh(handle)
                    : im_force_preview_refresh()) == 0;
            }
        }
        catch (EntryPointNotFoundException error)
        {
            DiagnosticLogger.ExceptionOnce("native-force-refresh", "native",
                "force_refresh_entrypoint_missing", error);
            return false;
        }
    }

    internal static bool ForceDevicePreviewRefresh(NativeSessionHandle handle)
    {
        if (handle is null || handle.IsInvalid) return false;
        try { return im_session_force_preview_refresh(handle.RawHandle) == 0; }
        catch (Exception error) when (error is EntryPointNotFoundException or
                                      DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-session-force-refresh", "native",
                "session_force_refresh_unavailable", error);
            return false;
        }
    }

    internal static bool ForceDevicePreviewRefresh(ulong handle)
    {
        if (handle == 0) return false;
        try { return im_session_force_preview_refresh(handle) == 0; }
        catch (Exception error) when (error is EntryPointNotFoundException or
                                      DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-session-force-refresh", "native",
                "session_force_refresh_unavailable", error);
            return false;
        }
    }

    internal static bool SetPreviewCornerProfile(double normalizedRadius, double curveExponent)
    {
        try
        {
            var handle = unchecked((ulong)Interlocked.Read(ref _selectedPreviewSession));
            if (handle != 0) return SetDeviceCornerProfile(handle, normalizedRadius, curveExponent);
            return im_set_preview_corner_profile(
                Math.Clamp((float)normalizedRadius, 0.0f, 0.5f),
                Math.Clamp((float)curveExponent, 1.5f, 8.0f)) == 0;
        }
        catch (EntryPointNotFoundException error)
        {
            // A mismatched older native DLL should keep rendering with its
            // historical iPhone curve instead of crashing the GUI.
            DiagnosticLogger.ExceptionOnce("native-corner-profile", "native",
                "corner_profile_entrypoint_missing", error);
            return false;
        }
    }

    public NativeCore()
    {
        var result = im_initialize();
        if (result != 0) throw new InvalidOperationException(GetLastError(
            LocalizationService.Get("NativeCoreInitFailed")));
        _initialized = true;
    }

    public NativeEnvironmentInfo GetEnvironment()
    {
        var info = new NativeEnvironmentInfo
        {
            StructSize = (uint)Marshal.SizeOf<NativeEnvironmentInfo>(),
            Diagnostic = string.Empty,
            LibUsbVersion = string.Empty,
        };
        var result = im_get_environment(ref info);
        if (result != 0) throw new InvalidOperationException(GetLastError(
            LocalizationService.Get("ReadEnvironmentFailed")));
        return info;
    }

    /// <summary>
    /// Checks whether libusb0 can enumerate and open this exact iPhone serial.
    /// Call only after an explicit wired-capture action: even this read-only
    /// enumeration enters the legacy kernel filter and can bugcheck an
    /// incompatible driver stack. It never changes the active USB
    /// configuration or driver state.
    /// </summary>
    public bool IsLibUsb0DeviceAvailable(string udid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        var result = im_is_libusb0_device_available(udid, out var available);
        if (result != 0)
            throw new InvalidOperationException(GetLastError(
                LocalizationService.Get("ReadEnvironmentFailed")));
        return available != 0;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_get_device_appearance(string udid, ref NativeDeviceAppearance appearance);

    internal static Services.DeviceAppearance GetDeviceAppearance(string? udid)
    {
        // AirPlay's sender id is not a USB identity. Never match two devices by model/name.
        if (string.IsNullOrWhiteSpace(udid) || Models.DeviceViewModel.IsWirelessUdid(udid) ||
            Models.DeviceViewModel.IsMediaCastUdid(udid)) return Services.DeviceAppearance.Unknown;
        var appearance = new NativeDeviceAppearance { StructSize = (uint)Marshal.SizeOf<NativeDeviceAppearance>() };
        try
        {
            return im_get_device_appearance(udid, ref appearance) == 0
                ? new(appearance.DeviceColor ?? "", appearance.EnclosureColor ?? "", appearance.HousingColor ?? "")
                : Services.DeviceAppearance.Unknown;
        }
        catch (EntryPointNotFoundException) { return Services.DeviceAppearance.Unknown; }
    }

    public IReadOnlyList<NativeDeviceInfo> GetDevices(bool refreshMetadata = false)
    {
        // usbmux is live state: another iPhone can appear or disappear between
        // the count query and the fill call. Retry a changed-size snapshot and
        // return only the entries actually written by the native core.
        for (var attempt = 0; attempt < 3; ++attempt)
        {
            uint count = 0;
            var result = im_refresh_devices_ex(null, ref count,
                refreshMetadata ? 1 : 0);
            if (result == (int)NativeResult.UsbConfigurationNotReady)
                throw new UsbDeviceRefreshDeferredException(GetLastError(
                    LocalizationService.Get("EnumerateDevicesFailed")));
            if (result != 0) throw new InvalidOperationException(GetLastError(
                LocalizationService.Get("EnumerateDevicesFailed")));
            if (count == 0) return [];

            var devices = new NativeDeviceInfo[count];
            for (var i = 0; i < devices.Length; i++)
            {
                devices[i].StructSize = (uint)Marshal.SizeOf<NativeDeviceInfo>();
                devices[i].Udid = string.Empty;
                devices[i].Name = string.Empty;
                devices[i].ProductType = string.Empty;
                devices[i].OsVersion = string.Empty;
                devices[i].ConnectionType = string.Empty;
                devices[i].Status = string.Empty;
            }
            var capacity = count;
            result = im_refresh_devices_ex(devices, ref capacity,
                refreshMetadata ? 1 : 0);
            if (result == (int)NativeResult.BufferTooSmall) continue;
            if (result == (int)NativeResult.UsbConfigurationNotReady)
                throw new UsbDeviceRefreshDeferredException(GetLastError(
                    LocalizationService.Get("ReadDeviceInfoFailed")));
            if (result != 0) throw new InvalidOperationException(GetLastError(
                LocalizationService.Get("ReadDeviceInfoFailed")));
            return devices.Take(checked((int)Math.Min(capacity, (uint)devices.Length))).ToArray();
        }

        throw new InvalidOperationException(LocalizationService.Get("EnumerateDevicesFailed"));
    }

    public (bool Success, string Message) StartWirelessReceiver(
        string receiverName, string hostPath, uint width, uint height, uint frameRate,
        int raopPort = 5001, string? uxPlayPath = null)
    {
        var result = uxPlayPath is null
            ? im_wireless_receiver_start_with_port(receiverName, hostPath, width, height, frameRate, (uint)raopPort)
            : im_wireless_receiver_start_uxplay(receiverName, hostPath, uxPlayPath, width, height, frameRate);
        return result == 0
            ? (true, LocalizationService.Get("WirelessReady"))
            : (false, GetLastError(LocalizationService.Get("WirelessReceiverMissing")));
    }

    public (bool Running, bool Ready) GetWirelessReceiverStatus()
    {
        var result = im_wireless_receiver_get_status(out var running, out var ready);
        return result == 0 ? (running != 0, ready != 0) : (false, false);
    }

    public void StopWirelessReceiver() => im_wireless_receiver_stop();

    internal AirPlayMusicInfo? GetAirPlayMusic(string deviceId, AirPlayMusicInfo? previous)
    {
        if (!_initialized || string.IsNullOrEmpty(deviceId)) return null;
        byte[]? text = null, artwork = null;
        ulong generation = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = im_wireless_music_read(deviceId, previous?.Revision ?? 0,
                previous?.ArtworkRevision ?? 0, out var info, text, (uint)(text?.Length ?? 0),
                artwork, (uint)(artwork?.Length ?? 0));
            if (info.Generation == 0 || info.TitleBytes > 4096 || info.ArtistBytes > 4096 ||
                info.ArtworkBytes > 2 * 1024 * 1024) return null;
            generation = info.Generation;
            if (result == (int)NativeResult.BufferTooSmall)
            {
                text = new byte[info.TitleBytes + info.ArtistBytes];
                if (info.ArtworkBytes > 0 && info.ArtworkRevision != previous?.ArtworkRevision)
                    artwork = new byte[info.ArtworkBytes];
                continue;
            }
            if (result != 0) return null;
            if (previous?.Revision == info.Revision) return previous;
            var title = info.TitleBytes == 0 ? "" :
                System.Text.Encoding.UTF8.GetString(text!, 0, (int)info.TitleBytes);
            var artist = info.ArtistBytes == 0 ? "" :
                System.Text.Encoding.UTF8.GetString(text!, (int)info.TitleBytes, (int)info.ArtistBytes);
            if (info.ArtworkBytes == 0) artwork = null;
            else if (info.ArtworkRevision == previous?.ArtworkRevision) artwork = previous.Artwork;
            else if (artwork!.Length != info.ArtworkBytes) Array.Resize(ref artwork, (int)info.ArtworkBytes);
            return new(info.Generation, info.Revision, title, artist, artwork, (info.ControlFlags & 1) != 0)
            {
                ArtworkRevision = info.ArtworkRevision,
                TrackNumber = info.ControlFlags >> 3,
                SenderPaused = (info.ControlFlags & 2) != 0 ? (info.ControlFlags & 4) != 0 : null,
            };
        }
        // The sender advanced between the size and data reads. The next UI
        // tick can retry without displaying a mixture of the two tracks.
        return previous?.Generation == generation ? previous : null;
    }

    internal bool SendAirPlayMusicCommand(string deviceId, ulong generation, AirPlayMusicCommand command) =>
        _initialized && generation != 0 && im_wireless_music_control(deviceId, generation, command) == 0;

    public (bool Success, string Message) StartMediaCastReceiver(
        string receiverName, string hostPath)
    {
        var result = im_media_cast_receiver_start(receiverName, hostPath);
        return result == 0
            ? (true, LocalizationService.Get("MediaCastReady"))
            : (false, GetLastError(LocalizationService.Get("MediaCastReceiverMissing")));
    }

    public (bool Running, bool Ready, bool PartialFailure) GetMediaCastReceiverStatus()
    {
        var result = im_media_cast_receiver_get_status(out var running, out var ready);
        return result == 0 ? (running != 0, ready == 1, ready == 2) : (false, false, false);
    }

    public MediaCastRequest? GetMediaCastRequest()
    {
        var request = new NativeMediaCastRequest
        {
            StructSize = (uint)Marshal.SizeOf<NativeMediaCastRequest>(),
            Url = string.Empty,
        };
        return im_media_cast_get_request(ref request) == 0 &&
            request.Command != MediaCastCommand.None
            ? new(request.CommandId, request.Command,
                (MediaCastFlags)request.Reserved, request.Url,
                request.Duration, request.StartPosition, request.Volume)
            : null;
    }

    public bool SetMediaCastPlaybackState(ulong commandId,
        double duration, double position, double rate,
        MediaCastPlaybackStatus status = MediaCastPlaybackStatus.Unknown) =>
        im_media_cast_set_playback_state_ex(commandId, duration, position, rate, status) == 0;

    public (bool Success, string Message) RequestMediaCastStop()
    {
        var result = im_media_cast_request_stop();
        return result == 0
            ? (true, LocalizationService.Get("MediaCastStopped"))
            : (false, GetLastError(LocalizationService.Get(
                "MediaCastStopRequestFailed")));
    }

    public bool WriteLog(string message)
    {
        if (!_initialized || string.IsNullOrWhiteSpace(message)) return false;
        try
        {
            return im_log_message(message) == 0;
        }
        catch (EntryPointNotFoundException error)
        {
            DiagnosticLogger.ExceptionOnce("native-log-entrypoint", "native",
                "log_entrypoint_missing", error);
            return false;
        }
    }

    public void StopMediaCastReceiver() => im_media_cast_receiver_stop();

    public IReadOnlyList<NativeDeviceInfo> GetWirelessDevices()
    {
        for (var attempt = 0; attempt < 3; ++attempt)
        {
            uint count = 0;
            var result = im_refresh_wireless_devices(null, ref count);
            if (result != 0) throw new InvalidOperationException(GetLastError(
                LocalizationService.Get("EnumerateDevicesFailed")));
            if (count == 0) return [];

            var devices = new NativeDeviceInfo[count];
            for (var i = 0; i < devices.Length; ++i)
            {
                devices[i].StructSize = (uint)Marshal.SizeOf<NativeDeviceInfo>();
                devices[i].Udid = string.Empty;
                devices[i].Name = string.Empty;
                devices[i].ProductType = string.Empty;
                devices[i].OsVersion = string.Empty;
                devices[i].ConnectionType = string.Empty;
                devices[i].Status = string.Empty;
            }
            var capacity = count;
            result = im_refresh_wireless_devices(devices, ref capacity);
            if (result == (int)NativeResult.BufferTooSmall) continue;
            if (result != 0) throw new InvalidOperationException(GetLastError(
                LocalizationService.Get("EnumerateDevicesFailed")));
            return devices.Take(checked((int)Math.Min(capacity, (uint)devices.Length))).ToArray();
        }
        throw new InvalidOperationException(LocalizationService.Get("EnumerateDevicesFailed"));
    }

    public (bool Success, string Message) StartCapture(string udid, bool playAudio = true)
    {
        var result = im_start_capture_ex(udid, playAudio ? 1 : 0);
        return result == 0
            ? (true, LocalizationService.Get("CaptureStarted"))
            : (false, GetLastError(LocalizationService.Get("CannotStartCapture")));
    }

    public NativeSessionCreateResult CreateDeviceSession(string udid,
        uint width, uint height, uint fps, bool playAudio, double volume,
        uint usbWidth = 0, uint usbHeight = 0, uint usbProjectionMode = 1,
        uint decoderPreference = 0, uint colorOutputPreference = 0)
    {
        var options = new NativeCaptureOptions
        {
            StructSize = (uint)Marshal.SizeOf<NativeCaptureOptions>(),
            ApiVersion = 18,
            RequestedWidth = width,
            RequestedHeight = height,
            TargetFps = fps,
            PlayAudio = playAudio ? 1 : 0,
            AudioVolume = Math.Clamp((float)volume, 0, 1),
            Reserved = new uint[5],
        };
        options.Reserved[0] = usbWidth;
        options.Reserved[1] = usbHeight;
        options.Reserved[2] = usbProjectionMode <= 1U ? usbProjectionMode : 1U;
        options.Reserved[3] = Math.Min(decoderPreference, 2U);
        options.Reserved[4] = Math.Min(colorOutputPreference, 2U);
        var result = im_session_create(udid, ref options, out var handle);
        return result == 0
            ? new(true, new NativeSessionHandle(handle), 0, LocalizationService.Get("CaptureStarted"))
            : new(false, null, result,
                GetLastError(LocalizationService.Get("CannotStartCapture")));
    }

    public NativeSessionCreateResult CreateWirelessSession(
        string deviceId, uint width, uint height, uint fps,
        bool playAudio, double volume)
    {
        var options = new NativeCaptureOptions
        {
            StructSize = (uint)Marshal.SizeOf<NativeCaptureOptions>(),
            ApiVersion = 18,
            RequestedWidth = width,
            RequestedHeight = height,
            TargetFps = fps,
            PlayAudio = playAudio ? 1 : 0,
            AudioVolume = Math.Clamp((float)volume, 0, 1),
            Reserved = new uint[5],
        };
        var result = im_wireless_session_create(deviceId, ref options, out var handle);
        return result == 0
            ? new(true, new NativeSessionHandle(handle), 0, LocalizationService.Get("CaptureStarted"))
            : new(false, null, result,
                GetLastError(LocalizationService.Get("CannotStartCapture")));
    }

    public void StopDeviceSession(NativeSessionHandle handle)
    {
        if (handle is null || handle.IsInvalid) return;
        var result = im_session_stop(handle.RawHandle);
        if (result == 0) return;
        var message = GetLastError(LocalizationService.Format("StopFailedFormat", result));
        if (result == (int)NativeResult.UsbConfigurationRestoreWarning)
            throw new UsbConfigurationRestoreWarningException(message, result);
        throw new InvalidOperationException(message);
    }

    public void DestroyDeviceSession(NativeSessionHandle handle)
    {
        if (handle is null || handle.IsInvalid) return;
        // Let ReleaseHandle own the native destroy. Calling im_session_destroy
        // here and then Dispose() would double-destroy because Dispose() runs
        // ReleaseHandle which calls im_session_destroy again.
        handle.Dispose();
    }

    public NativeCaptureStatus GetDeviceSessionStatus(NativeSessionHandle handle)
    {
        var status = new NativeCaptureStatus
        {
            StructSize = (uint)Marshal.SizeOf<NativeCaptureStatus>(),
            Message = string.Empty,
        };
        if (handle is null || handle.IsInvalid) throw new InvalidOperationException(
            GetLastError(LocalizationService.Get("ReadCaptureStatusFailed")));
        var result = im_session_get_status(handle.RawHandle, ref status);
        if (result != 0) throw new InvalidOperationException(GetLastError(
            LocalizationService.Get("ReadCaptureStatusFailed")));
        return status;
    }

    public long GetDeviceSessionLatestFrameTimestamp(NativeSessionHandle? handle)
    {
        if (handle is null || handle.IsInvalid) return 0;
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return im_session_get_latest_video_timestamp((ulong)handle.DangerousGetHandle(),
                out var timestamp) == 0 ? timestamp : 0;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or
                                      DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-session-frame-timestamp", "native",
                "session_frame_timestamp_unavailable", error);
            return 0;
        }
        finally { if (added) handle.DangerousRelease(); }
    }

    internal (uint Width, uint Height, int? Turns)? GetDeviceFrameGeometry(NativeSessionHandle handle)
    {
        var id = handle.RawHandle;
        if (id == 0) return null;
        try
        {
            return im_session_try_get_latest_video_geometry(id, out var w, out var h, out var turns) == (int)NativeResult.Ok
                ? (w, h, turns >= 0 ? turns : null) : null;
        }
        catch (EntryPointNotFoundException)
        {
            // Compatibility with the previous native library.
            return GetDeviceFrameSize(handle) is { } size
                ? (size.Width, size.Height, GetFrameOrientation(id)) : null;
        }
    }

    internal (uint Width, uint Height)? GetDeviceFrameSize(NativeSessionHandle handle)
    {
        var id = handle.RawHandle;
        return id != 0 && im_session_try_get_latest_video_size(id, out var width, out var height) == (int)NativeResult.Ok
            ? (width, height) : null;
    }

    public bool TryGetDeviceVideoOutputStatus(NativeSessionHandle? handle,
        out NativeVideoOutputStatus status)
    {
        status = new NativeVideoOutputStatus
        {
            StructSize = (uint)Marshal.SizeOf<NativeVideoOutputStatus>(),
        };
        if (handle is null || handle.IsInvalid) return false;
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            // Decoder state belongs to the capture session, not to whichever
            // HWND currently owns its preview. Passing no HWND deliberately
            // avoids treating a detached, hidden, or transitioning preview as
            // an unavailable decoder and leaving the UI at "detecting".
            return im_session_get_video_output_status((ulong)handle.DangerousGetHandle(), 0, ref status) == 0;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or
                                      DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-video-output-status", "native",
                "video_output_status_unavailable", error);
            return false;
        }
        finally { if (added) handle.DangerousRelease(); }
    }

    internal static (double Fps, uint Mode, uint Target) PreviewRate(ulong handle, nint window)
    {
        if (handle == 0 || window == 0) return (-1, 0, 0);
        try
        {
            var fps = im_session_preview_rate(handle, window, out var mode, out var target);
            return (fps, mode, target);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            return (-1, 0, 0);
        }
    }

    internal static uint GetPreviewAdapterCapabilities(uint key)
    {
        try { return im_get_preview_adapter_capabilities(key); }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            DiagnosticLogger.ExceptionOnce("native-preview-capabilities", "native", "preview_capabilities_unavailable", error);
            return 0;
        }
    }

    internal static IReadOnlyList<(uint Key, string Name)> GetPreviewAdapters()
    {
        var adapters = new List<(uint, string)>();
        try
        {
            var name = new System.Text.StringBuilder(128);
            for (uint index = 0; index < 32; index++)
            {
                if (im_get_preview_adapter(index, out var key, name, 128) != 0) break;
                adapters.Add((key, name.ToString()));
            }
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            DiagnosticLogger.ExceptionOnce("native-preview-adapters", "native", "preview_adapters_unavailable", error);
        }
        return adapters;
    }

    public (bool Success, string Message) SetDeviceInterpolation(NativeSessionHandle handle, PreviewInterpolationOptions options)
    {
        try
        {
            if (!handle.IsClosed && !handle.IsInvalid && im_session_set_interpolation_ex(
                handle.RawHandle, options.Fps, options.Mode, options.Adapter, options.Multiplier) == 0)
                return (true, string.Empty);
            return (false, LocalizationService.Get("VideoPreferencesUpdateFailed"));
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            return (false, LocalizationService.Get("VideoPreferencesUnsupported"));
        }
    }

    public (bool Success, string Message) SetDeviceVideoPreferences(NativeSessionHandle handle,
        uint width, uint height, uint fps)
    {
        if (handle is null || handle.IsInvalid)
            return (false, LocalizationService.Get("VideoPreferencesUpdateFailed"));
        var result = im_session_set_video_preferences(handle.RawHandle, width, height, fps);
        return result == 0 ? (true, LocalizationService.Get("VideoPreferencesApplied"))
            : (false, GetLastError(LocalizationService.Get("VideoPreferencesUpdateFailed")));
    }

    public (bool Success, string Message) SetDevicePipelinePreferences(NativeSessionHandle handle,
        uint decoderPreference, uint colorOutputPreference)
    {
        if (handle is null || handle.IsInvalid) return (false, LocalizationService.Get("VideoPreferencesUpdateFailed"));
        try
        {
            var result = im_session_set_pipeline_preferences(handle.RawHandle,
                Math.Min(decoderPreference, 2U), Math.Min(colorOutputPreference, 2U));
            return result == 0
                ? (true, LocalizationService.Get("VideoPreferencesApplied"))
                : (false, GetLastError(LocalizationService.Get("VideoPreferencesUpdateFailed")));
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-pipeline-preferences", "native",
                "pipeline_preferences_unavailable", error);
            return (false, error.Message);
        }
    }

    public (bool Success, string Message) SetDeviceImageAdjustments(NativeSessionHandle handle,
        double brightness, double contrast, double saturation, double gamma)
    {
        if (handle is null || handle.IsInvalid)
            return (false, LocalizationService.Get("VideoPreferencesUpdateFailed"));
        try
        {
            var result = im_session_set_image_adjustments(handle.RawHandle,
                Math.Clamp((float)brightness / 100.0f, -1.0f, 1.0f),
                Math.Clamp((float)contrast / 100.0f, 0.0f, 2.0f),
                Math.Clamp((float)saturation / 100.0f, 0.0f, 2.0f),
                Math.Clamp((float)gamma / 100.0f, 0.5f, 2.0f));
            return result == 0
                ? (true, LocalizationService.Get("ImageAdjustmentsApplied"))
                : (false, GetLastError(LocalizationService.Get(
                    "ImageAdjustmentsUpdateFailed")));
        }
        catch (Exception error) when (error is EntryPointNotFoundException or
                                      DllNotFoundException)
        {
            DiagnosticLogger.ExceptionOnce("native-image-adjustments", "native",
                "image_adjustments_unavailable", error);
            return (false, error.Message);
        }
    }

    public void SetDeviceAudioEnabled(NativeSessionHandle handle, bool enabled)
    {
        if (handle is null || handle.IsInvalid) return;
        if (im_session_set_audio_enabled(handle.RawHandle, enabled ? 1 : 0) != 0)
            throw new InvalidOperationException(GetLastError(LocalizationService.Get("AudioStateUpdateFailed")));
    }

    public void SetDeviceAudioVolume(NativeSessionHandle handle, double volume)
    {
        if (handle is null || handle.IsInvalid) return;
        if (im_session_set_audio_volume(handle.RawHandle, Math.Clamp((float)volume, 0, 1)) != 0)
            throw new InvalidOperationException(GetLastError(LocalizationService.Get("AudioVolumeUpdateFailed")));
    }

    internal static bool SetDeviceCornerProfile(NativeSessionHandle handle, double radius, double exponent) =>
        handle is not null && !handle.IsInvalid && im_session_set_corner_profile(handle.RawHandle,
            Math.Clamp((float)radius, 0, 0.5f), Math.Clamp((float)exponent, 1.5f, 8)) == 0;

    internal static bool SetDeviceCornerProfile(ulong handle, double radius, double exponent) =>
        handle != 0 && im_session_set_corner_profile(handle,
            Math.Clamp((float)radius, 0, 0.5f), Math.Clamp((float)exponent, 1.5f, 8)) == 0;

    public void StopCapture() => im_stop_capture();

    public (bool Success, string Message) SetAudioEnabled(bool enabled)
    {
        try
        {
            var result = im_set_audio_enabled(enabled ? 1 : 0);
            return result == 0
                ? (true, LocalizationService.Get(enabled ? "AudioPlaybackEnabled" : "AudioPlaybackMuted"))
                : (false, GetLastError(LocalizationService.Get("AudioStateUpdateFailed")));
        }
        catch (EntryPointNotFoundException error)
        {
            DiagnosticLogger.ExceptionOnce("native-audio-toggle", "native",
                "audio_toggle_entrypoint_missing", error);
            return (false, LocalizationService.Get("AudioToggleUnsupported"));
        }
    }

    public (bool Success, string Message) SetAudioVolume(double volume)
    {
        try
        {
            var normalized = Math.Clamp((float)volume, 0.0f, 1.0f);
            var result = im_set_audio_volume(normalized);
            return result == 0
                ? (true, LocalizationService.Format("AudioVolumeFormat", normalized * 100))
                : (false, GetLastError(LocalizationService.Get("AudioVolumeUpdateFailed")));
        }
        catch (EntryPointNotFoundException error)
        {
            DiagnosticLogger.ExceptionOnce("native-audio-volume", "native",
                "audio_volume_entrypoint_missing", error);
            return (false, LocalizationService.Get("AudioVolumeUnsupported"));
        }
    }

    public (bool Success, string Message) SetVideoPreferences(uint width, uint height, uint maxFps)
    {
        try
        {
            var result = im_set_video_preferences(width, height, maxFps);
            return result == 0
                ? (true, LocalizationService.Get("VideoPreferencesApplied"))
                : (false, GetLastError(LocalizationService.Get("VideoPreferencesUpdateFailed")));
        }
        catch (EntryPointNotFoundException error)
        {
            DiagnosticLogger.ExceptionOnce("native-video-preferences", "native",
                "video_preferences_entrypoint_missing", error);
            return (false, LocalizationService.Get("VideoPreferencesUnsupported"));
        }
    }

    public NativeCaptureStatus GetCaptureStatus()
    {
        var status = new NativeCaptureStatus
        {
            StructSize = (uint)Marshal.SizeOf<NativeCaptureStatus>(),
            Message = string.Empty,
        };
        var result = im_get_capture_status(ref status);
        if (result != 0) throw new InvalidOperationException(GetLastError(
            LocalizationService.Get("ReadCaptureStatusFailed")));
        return status;
    }

    public VideoFrame? GetLatestVideoFrame()
    {
        var info = new NativeVideoFrameInfo { StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>() };
        uint size = (uint)(_frameBuffer?.Length ?? 0);
        var handle = unchecked((ulong)Interlocked.Read(ref _selectedPreviewSession));
        var result = handle != 0
            ? im_session_copy_latest_video_frame(handle, ref info, _frameBuffer, ref size, 0, 0)
            : im_copy_latest_video_frame(ref info, _frameBuffer, ref size);
        if (result == (int)NativeResult.BufferTooSmall)
        {
            _frameBuffer = new byte[size];
            info.StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>();
            result = handle != 0
                ? im_session_copy_latest_video_frame(handle, ref info, _frameBuffer, ref size, 0, 0)
                : im_copy_latest_video_frame(ref info, _frameBuffer, ref size);
        }
        if (result != 0 || _frameBuffer is null) return null;
        return new VideoFrame(info.Width, info.Height, info.Stride, info.Timestamp100Ns, _frameBuffer);
    }

    internal static int? GetFrameOrientation(ulong handle)
    {
        if (handle == 0) return null;
        // The size query returns the frame metadata before pixel conversion.
        var info = new NativeVideoFrameInfo { StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>() };
        uint size = 0;
        try
        {
            var result = im_session_copy_latest_video_frame_with_orientation(handle, ref info,
                null, ref size, 0, 0, out var turns);
            return result == (int)NativeResult.BufferTooSmall && turns is >= 0 and <= 3 &&
                info.Width != info.Height && ((turns & 1) != 0) == (info.Width > info.Height) ? turns : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    internal VideoFrame? GetDeviceOutputFrame(NativeSessionHandle? handle, uint width, uint height,
        bool owned = false, bool includeOrientation = false)
    {
        // API encoders retain their own frame; UI output keeps its reusable buffer.
        var buffer = owned ? null : _outputFrameBuffer;
        if (handle is null || handle.IsInvalid) return null;
        bool added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var info = new NativeVideoFrameInfo
            {
                StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>(),
            };
            uint size = (uint)(buffer?.Length ?? 0);
            var orientation = -1;
            int CopyFrame()
            {
                if (includeOrientation)
                {
                    try
                    {
                        return im_session_copy_latest_video_frame_with_orientation(handle.RawHandle, ref info,
                            buffer, ref size, width, height, out orientation);
                    }
                    catch (EntryPointNotFoundException) { includeOrientation = false; }
                }
                return im_session_copy_latest_video_frame(handle.RawHandle, ref info,
                    buffer, ref size, width, height);
            }
            var result = CopyFrame();
            if (result == (int)NativeResult.BufferTooSmall)
            {
                buffer = new byte[size];
                info.StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>();
                result = CopyFrame();
            }
            if (!owned) _outputFrameBuffer = buffer;
            if (result != 0 || buffer is null) return null;
            return new VideoFrame(info.Width, info.Height, info.Stride,
                info.Timestamp100Ns, buffer)
            {
                DeviceOrientationTurns = orientation is >= 0 and <= 3 ? orientation : null,
            };
        }
        finally { if (added) handle.DangerousRelease(); }
    }

    internal Nv12VideoFrame? GetDeviceOutputNv12Frame(NativeSessionHandle? handle, uint width,
        uint height) => CreateOutputReader().GetVideoFrame(handle, width, height);

    internal AudioPacket? GetDeviceOutputAudioPacket(NativeSessionHandle? handle,
        ulong afterSequence) => CreateOutputReader().GetAudioPacket(handle, afterSequence);

    // A retained reader belongs to one output. The convenience methods above
    // return owned snapshots for callers that do not retain a reader.
    internal NativeOutputReader CreateOutputReader() => new(
        im_session_copy_latest_video_frame_nv12, im_session_copy_next_audio_packet,
        im_session_copy_latest_video_frame_nv12_timed);

    private static string GetLastError(string fallback)
    {
        var pointer = im_last_error();
        return pointer == 0 ? fallback : Marshal.PtrToStringUni(pointer) ?? fallback;
    }

    public void Dispose()
    {
        if (!_initialized) return;
        im_shutdown();
        _initialized = false;
    }
}

// One video producer and one audio producer per reader. Video bytes may be
// reused by the next video read on this reader; copy them into the output's
// FrameLatch before that next read. Other readers never touch these buffers.
internal sealed class NativeOutputReader(NativeOutputReader.CopyVideo copyVideo,
    NativeOutputReader.CopyAudio copyAudio, NativeOutputReader.CopyTimedVideo? copyTimedVideo = null)
{
    internal delegate int CopyVideo(ulong handle, ref NativeVideoFrameInfo info,
        byte[]? buffer, ref uint size, uint width, uint height);
    internal delegate int CopyTimedVideo(ulong handle, ref NativeVideoFrameInfo info,
        byte[]? buffer, ref uint size, uint width, uint height, out long contentNs);
    internal delegate int CopyAudio(ulong handle, ulong afterSequence,
        ref NativeAudioPacketInfo info, byte[]? buffer, ref uint size);
    private byte[]? _videoBuffer;
    private byte[]? _audioBuffer;

    internal Nv12VideoFrame? GetVideoFrame(NativeSessionHandle? handle, uint width, uint height,
        bool includeContentTime = false)
    {
        if (handle is null || handle.IsClosed || handle.IsInvalid ||
            (includeContentTime && copyTimedVideo is null)) return null;
        bool added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var info = new NativeVideoFrameInfo
            {
                StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>(),
            };
            uint size = (uint)(_videoBuffer?.Length ?? 0);
            long contentNs = 0;
            int Copy()
            {
                return includeContentTime
                    ? copyTimedVideo!(handle.RawHandle, ref info, _videoBuffer, ref size, width, height, out contentNs)
                    : copyVideo(handle.RawHandle, ref info, _videoBuffer, ref size, width, height);
            }
            var result = Copy();
            if (result == (int)NativeResult.BufferTooSmall)
            {
                _videoBuffer = new byte[size];
                info.StructSize = (uint)Marshal.SizeOf<NativeVideoFrameInfo>();
                result = Copy();
            }
            if (result != 0 || _videoBuffer is null || info.PixelFormat != 2) return null;
            return new Nv12VideoFrame(info.Width, info.Height, info.Stride,
                info.Timestamp100Ns, _videoBuffer) { ContentTimeNs = contentNs };
        }
        finally { if (added) handle.DangerousRelease(); }
    }

    internal AudioPacket? GetAudioPacket(NativeSessionHandle? handle, ulong afterSequence)
    {
        if (handle is null || handle.IsClosed || handle.IsInvalid) return null;
        bool added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var info = new NativeAudioPacketInfo
            {
                StructSize = (uint)Marshal.SizeOf<NativeAudioPacketInfo>(),
            };
            uint size = (uint)(_audioBuffer?.Length ?? 0);
            var result = copyAudio(handle.RawHandle, afterSequence, ref info, _audioBuffer, ref size);
            if (result == (int)NativeResult.BufferTooSmall)
            {
                _audioBuffer = new byte[size];
                info.StructSize = (uint)Marshal.SizeOf<NativeAudioPacketInfo>();
                result = copyAudio(handle.RawHandle, afterSequence, ref info, _audioBuffer, ref size);
            }
            if (result != 0 || _audioBuffer is null || size == 0) return null;
            return new AudioPacket(info.Sequence, info.SampleRate, info.Channels,
                info.BitsPerSample, _audioBuffer.AsSpan(0, checked((int)size)).ToArray());
        }
        finally { if (added) handle.DangerousRelease(); }
    }
}
