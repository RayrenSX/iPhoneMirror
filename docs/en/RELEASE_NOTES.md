# Mirract release notes

[Documentation](README.md) · [简体中文发布说明](../zh-CN/RELEASE_NOTES.md)

## [1.8.6-pre3 preview](../releases/v1.8.6-pre3.md)

[Windows x64 downloads and checksums](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre3)

### Notes

**Mirract 1.8.6-pre3** is a Windows x64 preview. The stable channel stays on 1.8.5.

### Added

- Enable GPU interpolation in Projection settings and select **Download interpolation components**. One optional 84.31 MiB download installs RIFE 4.22 Lite, RIFE 4.26, NVIDIA DLSS and AMD FSR 3.1. Verified components stay available across app updates.
- Auto uses RIFE Lite. Choose a GPU and set a custom target or a multiplier. DLSS and FSR are experimental and run at 2× on compatible hardware. Interpolation only affects the local preview and can increase latency.
- The status bar shows input and preview frame rates separately.

### Fixed

- Preserve full-resolution detail from the real endpoint when RIFE interpolation renders scaled preview frames. Static text and other still areas no longer alternate between sharp and soft frames.

- Select the independent window button again or press Ctrl+Shift+P to return to the main preview without restarting mirroring. Drag an unlocked preview to move it. Use Alt-drag when control is active or the window is locked. The top center remains available for phone input.

[1.8.6-pre1](../releases/v1.8.6-pre1.md)

## Stable channel

- [Mirract 1.8.5 stable release](../releases/v1.8.5.md)
- [Upgrade instructions](USER_GUIDE.md#install-update-and-uninstall)
- [Windows x64 downloads and checksums](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.5)
- [Release history](../releases/README.md)

## Try the new features

- [Automatic USB mirroring and battery status](USER_GUIDE.md#usb-automatic-actions-and-device-status)
- [Two-way file transfer with Safari](USER_GUIDE.md#transfer-with-safari)
- [Text recognition and swipe workflows](USER_GUIDE.md#create-your-first-workflow)
- [Screenshots and screen text](USER_GUIDE.md#screenshots-and-screen-text)
- [WASD and mouse look](USER_GUIDE.md#gestures-and-workflows)
