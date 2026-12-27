# Mirract stream validation lab

This folder provides a loopback media server and an operational browser page
for verifying Mirract recording, RTMP, SRT, WHIP/WebRTC, WHEP playback,
and the Windows virtual camera.

The dashboard follows the browser language and the system light/dark or
high-contrast appearance. To preview a translation, append `?lang=` and one of
`en-US`, `zh-CN`, `zh-HK`, `zh-TW`, `ja-JP`, or `es-ES` to the dashboard URL.
For example, `?lang=zh-TW` selects the Taiwan translation. Protocol names, device names, and raw server errors remain
unchanged.

Prerequisites:

- Node.js 18 or later for the dashboard.
- FFmpeg for the optional synthetic-signal script.
- Optional: Docker Desktop for the preferred official `ossrs/srs:6` backend.
  When Docker is unavailable, the launcher downloads the pinned MediaMTX
  Windows runtime, verifies its SHA-256 hash, and uses it automatically.

Start the lab from PowerShell:

```powershell
.\tools\srs-lab\Start-SrsLab.ps1
```

Open the **iPhoneMirror Stream Lab** page at `http://127.0.0.1:8090`. Configure Mirract's media output with one
of the publish endpoints displayed by the page. The addresses are selected for
the active backend: SRS uses its `live/iphone-mirror` route, while MediaMTX uses
the `iphone-mirror` path. The WHEP monitor checks browser playback and the
camera picker checks `Mirract Virtual Camera` after it has been started in
the app.

For a protocol check before connecting a device:

```powershell
.\tools\srs-lab\Publish-TestSignal.ps1 -Protocol Rtmp
```

Change `Rtmp` to `Srt` or `Whip` to exercise the other ingress paths. The
synthetic test stream is stopped with Ctrl+C.

Backend selection can also be explicit:

```powershell
.\tools\srs-lab\Start-SrsLab.ps1 -Backend Srs
.\tools\srs-lab\Start-SrsLab.ps1 -Backend MediaMtx
```

To serve only the dashboard, without starting a media server:

```powershell
.\tools\srs-lab\Start-SrsLab.ps1 -DashboardOnly
```

The lab is intentionally loopback-only. MediaMTX listens on RTMP 1935, WebRTC
HTTP 1985, WebRTC UDP 8000, SRT 10080, and its status API 9997. It is not a
production streaming configuration and does not expose authentication, TLS,
or internet-facing WebRTC candidates.

### Checking 90 FPS WHIP cadence

Use Mirract's 90 FPS mode with a moving source for at least 30 seconds.
Toggle DLSS during the run. Check audio and video playback together, then
measure video cadence independently. A receiver synchronizing the two tracks
can adjust decoded timestamps around the first clock update. In a local
MediaMTX relay test this produced a 103 ms gap in the combined decode while
the video-only decode and RTP timestamps stayed continuous.

For an H.264 RTP video clock of 90 kHz, compare consecutive frame timestamps
modulo 2³². At 90 FPS the expected increment is 1,000 ticks per frame.
Count each frame once even when it spans multiple packets. Report elapsed
arrival times separately to retain evidence of delivery stalls or bursts.
When testing through an RTSP relay with FFmpeg, use a second connection with
`-allowed_media_types video` before `-i` for the independent measurement.
The default lab configuration leaves RTSP disabled.
