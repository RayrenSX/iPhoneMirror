using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Models;

internal enum UsbProjectionMode : uint
{
    Demo = 0,
    AirPlay = 1,
}

internal enum DecoderPreference : uint
{
    Auto = 0,
    HardwarePreferred = 1,
    SoftwareCompatible = 2,
}

internal enum ProjectionAudioBuffer : uint { Default, Low, Normal, High }

// Only methods still unused by this mirror can take over a failed connection.
internal sealed record ControlRecoveryPlan(ReverseControlMode Active, ControlDeviceBinding Binding,
    (ReverseControlMode Mode, ControlDeviceBinding Binding)[] Remaining);

internal sealed class DeviceCaptureState
{
    internal bool MirrorPaused;
    internal ulong? PausedHandle;
    internal required string Udid { get; init; }
    internal NativeSessionHandle? Handle { get; set; }
    internal IAsyncDisposable? ExternalCapture { get; set; }
    internal bool IsStarting { get; set; }
    internal bool IsStopping { get; set; }
    internal NativeSessionHandle? AutoCameraAttemptedSession { get; set; }
    internal bool AutoControlAttempted { get; set; }
    internal bool ControlStoppedByUser { get; set; }
    internal ControlRecoveryPlan? ControlRecovery { get; set; }
    internal long ControlRequestVersion { get; set; }
    internal bool AutoControlStreaming { get; set; }
    internal bool HasMirroringVideo { get; set; }
    internal bool HasAudioBeforeFirstFrame { get; set; }
    internal bool IsMirroring { get; set; }
    internal uint RenderWidth { get; set; }
    internal uint RenderHeight { get; set; }
    internal int FrameRate { get; set; } = 60;
    internal bool InterpolationEnabled { get; set; }
    internal int InterpolationFps { get; set; } = 120;
    internal int InterpolationMultiplier { get; set; }
    internal int DlssMultiplier { get; set; } = 2;
    internal int InterpolationMode { get; set; }
    internal uint InterpolationAdapter { get; set; }
    internal PreviewInterpolationOptions PreviewInterpolation => InterpolationEnabled
        ? new((uint)InterpolationFps, (uint)InterpolationMode, InterpolationAdapter,
            InterpolationMode switch { 11 => (uint)DlssMultiplier, 12 => 2U, _ => (uint)InterpolationMultiplier }) : default;
    internal bool PlayAudio { get; set; } = true;
    // Automatic muting of a secondary preview must not become a user preference.
    internal bool? PreferredPlayAudio { get; set; }
    internal bool AudioOnDevice { get; set; }
    internal bool SyncAudioPreview { get; set; }
    internal bool UsbVolumeButtons { get; set; }
    internal ProjectionAudioBuffer AudioBuffer { get; set; }
    internal double Volume { get; set; } = 100;
    internal uint AdvancedUsbWidth { get; set; }
    internal uint AdvancedUsbHeight { get; set; }
    internal UsbProjectionMode UsbProjectionMode { get; set; } = UsbProjectionMode.AirPlay;
    internal DecoderPreference DecoderPreference { get; set; } = DecoderPreference.Auto;
    internal double Brightness { get; set; }
    internal double Contrast { get; set; } = 100;
    internal double Saturation { get; set; } = 100;
    internal double Gamma { get; set; } = 100;
    internal uint AppliedRenderWidth { get; private set; }
    internal uint AppliedRenderHeight { get; private set; }
    internal int AppliedFrameRate { get; private set; } = 60;
    internal DecoderPreference AppliedDecoderPreference { get; private set; } =
        DecoderPreference.Auto;
    internal double AppliedBrightness { get; private set; }
    internal double AppliedContrast { get; private set; } = 100;
    internal double AppliedSaturation { get; private set; } = 100;
    internal double AppliedGamma { get; private set; } = 100;
    internal bool HasAppliedVideoSettings { get; private set; }
    internal bool HasSession => Handle is not null && !Handle.IsClosed && !Handle.IsInvalid;
    internal bool ErrorShown { get; set; }
    internal bool IsUsbWriteTimeoutRetry { get; set; }
    private (uint Width, uint Height) _sourceGeometry;
    // A fold or rotation can return to the original dimensions while a
    // shortcut is queued. Comparing only the final size misses that change.
    internal long SourceGeometryRevision { get; private set; }
    internal (uint Width, uint Height) LastDuoPanelGeometry { get; private set; }
    internal (uint Width, uint Height) SourceGeometry
    {
        get => _sourceGeometry;
        set
        {
            if (_sourceGeometry == value) return;
            _sourceGeometry = value;
            ++SourceGeometryRevision;
            if (value.Width == 0 || value.Height == 0) return;
            // Match the bridge's two disjoint aspect bands. A movie canvas
            // still drives the preview but must not replace the last panel.
            var aspect = Math.Min(value.Width, value.Height) / (double)Math.Max(value.Width, value.Height);
            if (Math.Abs(aspect - 1398d / 2034) <= .0055 || Math.Abs(aspect - 1878d / 2670) <= .0055)
                LastDuoPanelGeometry = value;
        }
    }
    internal bool VideoProtected { get; private set; }
    internal bool HasUsbOrientationWarning { get; set; }
    internal bool ProtectedAudioActive { get; private set; }
    internal uint ProtectedAudioSampleRate { get; private set; }
    internal uint ProtectedAudioChannels { get; private set; }

    internal bool UpdateProtectionState(bool videoProtected,
        bool audioActive, uint audioSampleRate, uint audioChannels)
    {
        audioActive = videoProtected && audioActive;
        audioSampleRate = videoProtected ? audioSampleRate : 0;
        audioChannels = videoProtected ? audioChannels : 0;
        var changed = VideoProtected != videoProtected ||
            ProtectedAudioActive != audioActive ||
            ProtectedAudioSampleRate != audioSampleRate ||
            ProtectedAudioChannels != audioChannels;
        VideoProtected = videoProtected;
        ProtectedAudioActive = audioActive;
        ProtectedAudioSampleRate = audioSampleRate;
        ProtectedAudioChannels = audioChannels;
        return changed;
    }

    internal void ResetRuntimeObservations()
    {
        IsUsbWriteTimeoutRetry = false;
        ControlRequestVersion++;
        ControlStoppedByUser = false;
        ControlRecovery = null;
        AutoControlAttempted = false;
        AutoControlStreaming = false;
        HasMirroringVideo = false;
        HasAudioBeforeFirstFrame = false;
        IsMirroring = false;
        SourceGeometry = default;
        LastDuoPanelGeometry = default;
        VideoProtected = false;
        HasUsbOrientationWarning = false;
        ProtectedAudioActive = false;
        ProtectedAudioSampleRate = 0;
        ProtectedAudioChannels = 0;
    }

    // A settings window is tied to the native session that existed when it
    // opened. The state object intentionally survives reconnects, so object
    // identity alone cannot distinguish the old session from its replacement.
    // Kept as ulong because callers compare against CurrentSessionHandle (a
    // public ulong property). RawHandle extracts the native value for comparison.
    internal bool MatchesSessionHandle(ulong expectedHandle) =>
        !IsStopping && (Handle?.RawHandle ?? 0UL) == expectedHandle;

    internal bool HasPendingVideoSettings => !HasAppliedVideoSettings ||
        RenderWidth != AppliedRenderWidth || RenderHeight != AppliedRenderHeight ||
        FrameRate != AppliedFrameRate ||
        DecoderPreference != AppliedDecoderPreference ||
        Math.Abs(Brightness - AppliedBrightness) > 0.001 ||
        Math.Abs(Contrast - AppliedContrast) > 0.001 ||
        Math.Abs(Saturation - AppliedSaturation) > 0.001 ||
        Math.Abs(Gamma - AppliedGamma) > 0.001;

    internal void MarkVideoSettingsApplied(uint renderWidth, uint renderHeight,
        int frameRate, DecoderPreference decoderPreference, double brightness,
        double contrast, double saturation, double gamma)
    {
        MarkRenderSettingsApplied(renderWidth, renderHeight, frameRate);
        AppliedDecoderPreference = decoderPreference;
        MarkImageAdjustmentsApplied(brightness, contrast, saturation, gamma);
    }

    internal void MarkRenderSettingsApplied(uint renderWidth,
        uint renderHeight, int frameRate)
    {
        AppliedRenderWidth = renderWidth;
        AppliedRenderHeight = renderHeight;
        AppliedFrameRate = frameRate;
        HasAppliedVideoSettings = true;
    }

    internal void MarkImageAdjustmentsApplied(double brightness,
        double contrast, double saturation, double gamma)
    {
        AppliedBrightness = brightness;
        AppliedContrast = contrast;
        AppliedSaturation = saturation;
        AppliedGamma = gamma;
        HasAppliedVideoSettings = true;
    }

    internal void SynchronizeAppliedDecoderPreference(
        DecoderPreference decoderPreference)
    {
        AppliedDecoderPreference = decoderPreference;
    }
}
