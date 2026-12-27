# Mirract architecture

[Documentation](README.md) · [简体中文架构](../ARCHITECTURE.md)

This page describes `main`. See the [release notes](RELEASE_NOTES.md) for features in the stable and preview downloads.

| Layer | Responsibility |
| --- | --- |
| `src/App` | WPF interface, source selection, device identity, per-device sessions, automation API and output configuration |
| `src/Core` | C++ capture, QuickTime USB transport, decode, Direct3D 11 and DirectComposition preview, WASAPI playback |
| `src/WirelessHost` and `src/UxPlayHost` | Original AirPlay/DLNA or optional UxPlay receiver. Video and audio pass to the core over local IPC. |
| `tools` and the packaged Python bridge | CoreDevice preparation, USB and Wi-Fi HID control, device management, and the optional IPA signing worker |
| `src/DriverInstaller` | Separate Windows driver manager, driver readiness and confirmed elevated operations |
| `src/VirtualCamera` | Windows 11 Media Foundation virtual camera |

## Capture and preview

Normal USB capture uses the per-device filter on the QuickTime interface. USBMux remains available separately for trust and device services. Video packets feed the decode and D3D11 render queues. PCM audio feeds WASAPI and can also feed the selected output. The wireless receiver uses the same preview and output infrastructure after IPC delivery.

Each active source has a separate session. Main and independent previews attach to those sessions. Independent windows can be used for OBS Window Capture. Recording and streaming each have an optional PC microphone input, off by default. FFmpeg mixes the selected microphone with device audio for that output. This does not route the microphone back to apps on the device. The Windows 11 virtual camera publishes video only through Media Foundation.

## Device identity, control, and files

The source list merges verified identities when the app can establish that they belong to the same device. Paired wireless discovery validates an existing pairing before reporting wireless availability. Eligible devices on iOS or iPadOS 27 or later can start experimental CoreDevice mirroring through the bridge. Video and system audio share a device session identity and have independent transports, decoders and local pipes. Each session forwards available audio into the Windows playback and recording paths.

On `main`, when wireless control shares a CoreDevice connection with mirroring on the same device, the mirroring session owns that connection. Neither a preview window nor a shortcut can toggle the shared connection while mirroring starts or runs. AirPlay mirroring and standalone input use separate connections.

The app routes input to the focused preview and its active session. USB and Wi-Fi input use the bridge. Bluetooth uses Windows BLE HID. Device Management reuses an authorized device connection. Windows Explorer mapping uses local WebDAV to expose the file domains the device permits. Signing and installation are separate steps.

## Automation

The HTTP API is off by default. When enabled, it listens on `127.0.0.1` at a configurable port (default `17890`). It exposes authenticated device discovery, capture status, screenshots, and supported device actions. Input requires an exclusive lease for the selected device. The Python SDK and stdio MCP server call this API. [Automation API](../api/README.md)

[Build and test](DEVELOPMENT.md) · [User guide](USER_GUIDE.md)
