# Mirract release notes

[Documentation](README.md) · [简体中文发布说明](../zh-CN/RELEASE_NOTES.md)

## [1.8.6-pre4 preview](../releases/v1.8.6-pre4.md)

[Windows x64 downloads and checksums](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre4)

### Notes

**Mirract 1.8.6-pre4** is a Windows x64 preview. The stable channel stays on 1.8.5.

### Added

- Start and stop control with one button. In Settings → Control, choose the default connection and backup order. If a link drops, Mirract tries to restore it before trying the remaining bound methods. Bluetooth does not support touch mappings.
- Create a keyboard profile in the sidebar. Click the preview to place a guide, assign a key to enable a gesture, or clear the key to keep the guide. Mouse look now supports separate left and right button taps.
- Use the PC input method with compatible USB and Wi-Fi connections. Search the workflow app picker, including Files. Preview volume and mute are saved per device.
- Expanded the local automation API, Python SDK and MCP tools. Updated experimental DLSS display matching and added optional third-party proxy import, off by default.

### Fixed

- Automatic control waits for usable video and available resources. A manual stop lasts for the current mirror. Turning off automatic connection cancels pending starts and keeps established connections.
- Updated the developer image to 27C47 for iOS 17.6 USB touch. Improved USB recovery, audio-only AirPlay playback, independent windows, location entry and localized text.

[1.8.6-pre3](../releases/v1.8.6-pre3.md) · [1.8.6-pre2](../releases/v1.8.6-pre2.md) · [1.8.6-pre1](../releases/v1.8.6-pre1.md)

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
