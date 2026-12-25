# DLSS multi-frame generation preview

DLSS uses the decoded source dimensions for inference. Generated preview frames use a static-edge correction to reduce flicker. **Match display refresh rate** selects a whole multiplier and bypasses generation to present source frames directly when the input already meets or nears the display refresh rate; manual ratios go from 2× to 6×. The device, display and GPU load limit the actual rate. Older DLSS components without multi-frame support use at most 2×. FSR remains 2×.

## Optional preview recording

In **Recording and streaming → Recording**, enable **Follow the DLSS preview** for the selected mirrored device. Keep an SDR DLSS preview of that device visible. This mode saves the frames the preview renderer successfully submitted, including their original timing. It does not use a fixed frame rate or measure what the monitor scanned out. Size and bitrate still apply. If the encoder cannot keep up, recording stops with an error rather than silently dropping frames. A nonempty unfinished file is retained.

When the source stays still, the visible preview redraws once a second during recording. The last frame stays on screen until the recording stops, including in video-only files.

The option is off by default. Ordinary recording, streaming and the virtual camera continue to use decoded source frames and keep their existing frame-rate settings.

## Offline experimental components

The default build continues to use the published component manifest. For local MFG testing, build the matching native Core and use the explicit managed opt-in:

~~~powershell
dotnet build ./src/App/iPhoneMirror.App.csproj -c Release -p:MirractMfgPreview=true
~~~

That build uses the separate `Mirract-MFG` settings directory and reads the pinned [offline manifest](../../config/frame-components.mfg1.json). It does not download an MFG archive. The archive is separately supplied and is not part of this source change. If you already have an authorized copy, verify the archive's SHA-256 against the manifest, place it beside the executable, then choose **Install local interpolation components**. The app checks the archive and each file before loading the components into its local cache.

## Validation

Run the DLSS schedule, preview recording, and DLSS regression CTest targets. With verified offline components on supported hardware, the opt-in `iPhoneMirror.DlssMultiFrame.Smoke` and `iPhoneMirror.DlssLatency.Bench` targets accept the component directory as their first argument. Check source and inference dimensions and compare original/generated submission counts over complete windows. The original-frame-age metric measures from receipt of a decoded frame to preview submission; it excludes transport and display scanout.
