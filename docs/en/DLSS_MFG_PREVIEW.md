# DLSS multi-frame generation preview

DLSS uses the decoded source dimensions for inference. Generated preview frames use a static-edge correction to reduce flicker. Components with multi-frame support offer manual targets from 2× to 6×. Older DLSS components and FSR support up to 2×. The device, display and GPU load limit the actual rate.

## Refresh matching and recovery on `main`

**Match display refresh rate** chooses a whole multiplier for the current display. When the input rate approaches or reaches the display refresh rate, Mirract can show the original frames directly. An active **90 FPS streaming with DLSS frames** session keeps a minimum 2× generation target even on a lower-refresh display.

If a new source frame arrives before the preview has shown all intermediate frames, Mirract can skip the remaining ones. Early arrival alone leaves the multiplier ceiling and recovery progress unchanged. Repeated GPU or presentation delays can lower the ceiling. Once the load subsides, the scheduler raises it one step at a time. The [preview scheduler](../../src/Core/src/Renderer/FrameInterpolation.h) defines the thresholds.

For optional third-party ZIP import and recovery after an interrupted initialization, see [GPU frame interpolation](USER_GUIDE.md#gpu-frame-interpolation).

## Optional preview recording

In **Recording and streaming → Recording**, enable **Follow the DLSS preview** for the selected mirrored device. Keep an SDR DLSS preview of that device visible. This mode saves the frames the preview renderer successfully submitted, including their original timing. It does not use a fixed frame rate or measure what the monitor scanned out. Size and bitrate still apply. If the encoder cannot keep up, recording stops with an error rather than silently dropping frames. A nonempty unfinished file is retained.

When the source stays still, the visible preview redraws once a second during recording. The last frame stays on screen until the recording stops, including in video-only files.

The option is off by default. Ordinary recording, streaming and the virtual camera use decoded source frames. The separate [90 FPS streaming option](USER_GUIDE.md#recording-streaming-and-obs) can use time-matched frames from the same device’s DLSS preview. Missing frames fall back to decoded originals or the previous picture. Enabling one option leaves the other unchanged.

## Offline experimental components

The default build continues to use the published component manifest. For local MFG testing, build the matching native Core and use the explicit managed opt-in:

~~~powershell
dotnet build ./src/App/iPhoneMirror.App.csproj -c Release -p:MirractMfgPreview=true
~~~

That build uses the separate `Mirract-MFG` settings directory and reads the pinned [offline manifest](../../config/frame-components.mfg1.json). It does not download an MFG archive. The archive is separately supplied and is not part of this source change. If you already have an authorized copy, verify the archive's SHA-256 against the manifest, place it beside the executable, then choose **Install local interpolation components**. The app checks the archive and each file before loading the components into its local cache.

## Validation

Run the DLSS schedule, preview recording, and DLSS regression CTest targets. With verified offline components on supported hardware, the opt-in `iPhoneMirror.DlssMultiFrame.Smoke` and `iPhoneMirror.DlssLatency.Bench` targets accept the component directory as their first argument. Check source and inference dimensions and compare original/generated submission counts over complete windows. The original-frame-age metric measures from receipt of a decoded frame to preview submission; it excludes transport and display scanout.
