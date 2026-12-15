# Mirract release notes

[Documentation](README.md) · [简体中文发布说明](../zh-CN/RELEASE_NOTES.md)

[Optional GPU interpolation package 1.0.0-test1](../releases/frames-v1.0.0-test1.md) is available for compatible test builds. The application release is unchanged.

## [1.8.6-pre1 preview](../releases/v1.8.6-pre1.md)

[Windows x64 downloads and checksums](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre1) · [Click device frame buttons](USER_GUIDE.md#click-device-frame-buttons) · [Show the iPad Dock](USER_GUIDE.md#show-the-ipad-dock)

### Notes

**Mirract 1.8.6-pre1** is a Windows x64 preview. Keep 1.8.5 if you prefer the stable channel. For a portable installation, extract the entire ZIP into a separate folder.

### Added

- Click the volume, mute or lock buttons on a supported device frame while control is active. Hover to check the action before clicking.
- Choose a wired and wireless input mode per bound device on iOS or iPadOS 27 and later. Compare the four modes in Control settings. Reconnect control to apply a change during a session.
- Choose which statistics to display in the bottom status bar.

### Changed

- Manual wired and wireless starts share a limit of three preparation prompts per device. Cancelling counts as one display. The count survives restarts. Device trust and permission checks still apply.

### Fixed

- On iPad and both iPhone Duo displays, the upper or right frame button raises the volume after rotation. Other iPhones keep their original assignments.
- The Dock shortcut now uses a short swipe from the bottom of the iPad display during wired or wireless control. iPhone ignores the shortcut, including Duo.
- Fixed extra borders around the input mode selector, improved display tracking during rotation and folding, and restored the previous receiver settings when applying a wireless change fails.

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
