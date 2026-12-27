namespace IPhoneMirror.App.Models;

// Persisted subset of the existing DeviceCaptureState. Both setup and normal
// projection settings continue to edit the same runtime state.
internal sealed record DeviceVideoPreferences(uint Width, uint Height, int FrameRate, DecoderPreference Decoder)
{
    // Numeric values identify the protocol, independently of the A/B labels.
    // Keep 0=Demo and 1=AirPlay so existing users retain their chosen protocol.
    private UsbProjectionMode _usbProjectionMode = UsbProjectionMode.AirPlay;
    public UsbProjectionMode UsbProjectionMode
    {
        get => _usbProjectionMode;
        init => _usbProjectionMode = Enum.IsDefined(value) ? value : UsbProjectionMode.AirPlay;
    }
    public bool InterpolationEnabled { get; init; }
    public int InterpolationFps { get; init; } = 120;
    public int InterpolationMultiplier { get; init; }
    public int DlssMultiplier { get; init; } = 2;
    public int InterpolationMode { get; init; }
    public uint InterpolationAdapter { get; init; }
    public bool SyncAudioPreview { get; init; }
    public double PlaybackVolume { get; init; } = 100;
    public bool? PlayAudio { get; init; }
    public bool UsbVolumeButtons { get; init; }
    public ProjectionAudioBuffer AudioBuffer { get; init; }
    internal bool IsValid => Width <= 8192 && Height <= 8192 && (Width == 0) == (Height == 0) &&
        FrameRate is 24 or 30 or 60 or 120 && Enum.IsDefined(Decoder) && Enum.IsDefined(UsbProjectionMode);
    internal static DeviceVideoPreferences From(DeviceCaptureState state) =>
        new(state.RenderWidth, state.RenderHeight, state.FrameRate, state.DecoderPreference)
        {
            UsbProjectionMode = state.UsbProjectionMode, SyncAudioPreview = state.SyncAudioPreview,
            UsbVolumeButtons = state.UsbVolumeButtons,
            PlaybackVolume = state.Volume, PlayAudio = state.PreferredPlayAudio,
            AudioBuffer = state.AudioBuffer, InterpolationEnabled = state.InterpolationEnabled,
            InterpolationFps = state.InterpolationFps, InterpolationMode = state.InterpolationMode,
            InterpolationMultiplier = state.InterpolationMultiplier, InterpolationAdapter = state.InterpolationAdapter,
            DlssMultiplier = state.DlssMultiplier
        };
    internal void Apply(DeviceCaptureState state)
    {
        if (!IsValid) return;
        state.RenderWidth = Width; state.RenderHeight = Height; state.FrameRate = FrameRate; state.DecoderPreference = Decoder;
        state.UsbProjectionMode = UsbProjectionMode;
        state.InterpolationEnabled = InterpolationEnabled && InterpolationFps is >= 1 and <= 1000;
        state.InterpolationFps = InterpolationFps is >= 1 and <= 1000 ? InterpolationFps : 120;
        state.InterpolationMode = InterpolationMode is 5 or 6 or 11 or 12 ? InterpolationMode : 0;
        state.InterpolationMultiplier = InterpolationMultiplier is >= 2 and <= 4 ? InterpolationMultiplier : 0;
        state.DlssMultiplier = DlssMultiplier is 0 or (>= 2 and <= 6) ? DlssMultiplier : 2;
        state.InterpolationAdapter = InterpolationAdapter;
        state.SyncAudioPreview = SyncAudioPreview;
        state.Volume = double.IsFinite(PlaybackVolume) ? Math.Clamp(PlaybackVolume, 0, 100) : 100;
        state.PreferredPlayAudio = PlayAudio;
        state.PlayAudio = PlayAudio ?? state.PlayAudio;
        state.UsbVolumeButtons = UsbVolumeButtons;
        state.AudioBuffer = Enum.IsDefined(AudioBuffer) ? AudioBuffer : default;
    }
}
