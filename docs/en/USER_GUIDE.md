# Mirract user guide

[Documentation](README.md) · [简体中文使用指南](../USER_GUIDE.md)

This guide covers Mirract 1.8.5 and the 1.8.6-pre3 preview. Items marked `main` refer to later source builds. Check the [release notes](RELEASE_NOTES.md) for your package.

[USB setup](#usb-mirroring) · [AirPlay](#wireless-airplay) · [Control](#reverse-control) · [Workflows](#create-your-first-workflow) · [Screenshots](#screenshots-and-screen-text) · [File transfer](#choose-a-file-transfer-method) · [Troubleshooting](#troubleshooting)

## Install, update, and uninstall

Download Setup or the portable ZIP for Windows 10 or 11 x64. Run Setup, or extract the entire ZIP and run `iPhoneMirror.exe`. Official packages include the .NET runtime and Driver Manager. Windows may show SmartScreen. The release's `SHA256SUMS.txt` lists the expected hashes. [Download](../../README.en.md#download)

The Setup wizard, Start menu shortcut, and Windows installed-app listing display **Mirract**. The app itself displays **Mirract**. Upgrades reuse the existing install location. Settings and logs remain under `%LOCALAPPDATA%\iPhoneMirror`.

Check for updates under **About**. Mirract shows translated notes when available. The Spanish interface currently shows English release notes. Older releases may show the original text. **Update settings** controls the update channel, startup checks, automatic downloading, and download route. To uninstall Setup, use **Windows Settings → Apps**. The uninstaller asks whether to remove settings and cached downloads. Use Driver Manager to remove capture drivers.

Updating from iPhoneMirror to Mirract requires a higher release version. Installed copies use Setup and portable copies use ZIP. After updating a portable copy, launch Mirract as a regular user. If the old updater left obsolete bridge files, Mirract verifies the new files before moving the leftovers into `tools/bridge-upgrade-backup-*`. Settings and device profiles carry over. If the installation folder is read-only, extract the full ZIP to a new writable folder and launch it there.

## First launch and setup

On first launch, choose **USB mirroring**, **AirPlay mirroring**, or **Mirror + control** to go straight from the free-software notice to connection setup. Choose **Full setup** to select a language, application mode, and appearance. The notice enables Continue after three seconds. You can skip the [support page](DONATE.md) in full setup. The Chinese interfaces show WeChat Pay and Alipay side by side. English, Japanese and Spanish show PayPal first.

Choose a language in full setup or under **Settings → App**. Mirract and Driver Manager support English, 简体中文, 繁體中文（香港）, 繁體中文（台灣）, 日本語 and Español. You can also follow the system language.

**Hide interface descriptions** under **Settings → App** immediately hides inline help in both settings windows, including control mode, device scope and keyboard capability descriptions. Output and Driver Manager also use this preference. Controls, connection status, reconnect prompts, camera warnings and errors stay visible. Click **!** next to **Wired and wireless input** to see the full comparison at any time.

Follow the driver and device-binding prompts. Connect and unlock the phone and accept **Trust This Computer** when prompted. Bind the USB, AirPlay, and Bluetooth identities you intend to use to one profile for that device. Configure reverse control if needed, then save display preferences.

After saving your settings, you can install NekoDrop from the official downloads page and select **Detect installation**. Select the checkbox and choose **Next** to use NekoDrop for files dropped on previews. Detection alone and **Skip** preserve your existing preference.

Start mirroring or control after the wizard finishes.

To finish a skipped step, reopen initial setup from **Settings → App**. The wizard saves progress and reuses device profiles. Stop any active mirroring or control session before reconfiguring the full wizard.

## Install and manage USB drivers

Open **Drivers** in the sidebar and select the connected phone in Driver Manager. Use one-click installation or repair and follow the Apple USB support and reconnect prompts. Driver Manager checks the Apple driver and Apple Mobile Device Service separately. Keep the Apple parent driver during normal installation. Use Driver Manager's confirmed per-device parent-driver tools if it needs repair. [Driver dependencies](../DRIVER_DEPENDENCIES.md)

## USB mirroring

1. Connect a data-capable cable, unlock the phone, and trust the PC.
2. Open **Sources**, select the device, and click **Start mirroring**. Refresh the list if needed.
3. Click **Stop mirroring** before unplugging. This also stops wired control for that device.

While the button says **Stopping mirroring…**, wait for the connection to recover and **Start mirroring** to become available. For error `-2105` at **Video stream setup**, unlock the device, keep its screen on and retry. Reconnect the cable if the picture is still missing.

**Settings → Projection** offers two USB modes, saved per device. Stop capture before switching.

| Mode | When to use it |
| --- | --- |
| **AirPlay mode (recommended)** | Default USB mode. Keeps the real status bar and follows rotation. Some video apps can use external playback. |
| **Demo mode (compatibility)** | Try when the recommended mode fails. The status bar shows Apple demo values. Video-app external playback is unavailable. |

A previously saved fixed-size C mode migrates to AirPlay mode. This setting still uses the USB cable. The encoded resolution depends on the device and may differ from the requested size.

Click the version on **About** five times to enable advanced mode. With a USB device in AirPlay mode selected, open **Settings → Projection → Advanced settings** to adjust the requested size. Device refreshes preserve your current settings page and scroll position.

### USB automatic actions and device status

Enable **Mirror when connected** under **Settings → Projection → USB automatic actions** to start mirroring the selected device when its USB connection is ready and retry after an interruption. If you stop mirroring manually, reconnect the device or turn this setting off and on to rearm it.

When you connect another iPhone or iPad during mirroring, the device list updates automatically. Unlock and trust the new device if prompted. The current session stays active.

Under **Settings → Projection → USB automatic actions**, turn on **Open a separate window when mirroring starts** for OBS Window Capture. It opens on the next USB video session. Closing it keeps it closed for that session. Active Bluetooth control takes priority.

To send the video to conferencing apps, [install the virtual camera](#recording-streaming-and-obs) and enable **Start the virtual camera when mirroring starts** before your next USB session.

**Monitor USB battery level and temperature** is on by default. Select a trusted USB device to see its readings in the status bar or under **Settings → App → Device status**. Use **Refresh** to read again. Turning monitoring off stops the one-minute checks. Alerts appear at 20% and 10% while the device is not charging and at 40 °C and 45 °C if the device reports its battery temperature.

## Wireless AirPlay

1. Connect the PC and phone to the same local network.
2. Under **Settings → Projection → Wireless AirPlay**, set the receiver name, resolution and frame rate, then click **Apply**. The original receiver supports screen mirroring, music, and supported video-app casting. UxPlay is an optional mirroring receiver.
3. Open **Control Center → Screen Mirroring** and select the configured receiver. Its default name is `Mirract AirPlay`.
4. To stop one device, choose **Control Center → Screen Mirroring → Stop Mirroring** on that device. Stopping from the PC restarts the shared receiver. When multiple devices are mirroring, Mirract asks before disconnecting them all. Choose **Cancel** to keep them connected.

Choose 30 or 60 fps independently for Original, 1080p, 720p or 540p. The default is 1080p at 60 fps. On an unstable network, try 30 fps before lowering resolution. AirPlay advertises these settings to the phone. Actual quality depends on the phone and network. Applying changes restarts the receiver, so reconnect from Control Center.

With the original wireless AirPlay receiver, try the volume buttons on your iPhone or iPad. If the device sends volume changes, Mirract applies them to that device’s playback along with the PC preview volume. Check both levels if the sound is quiet.

The original receiver uses RAOP port 5001 by default. If it is busy, choose an available port from 1 to 65535, excluding 5011, 7001, 7011, 7100 and 8090. When you click **Apply**, Mirract waits for the receiver to be ready before saving changes.

Setup run as administrator configures a local-subnet firewall rule. The portable build may need a firewall rule for `iPhoneMirror.WirelessHost.exe`. The receiver uses negotiated TCP and UDP media ports.

### Paired wireless devices

A device can appear as **Paired · Wireless online** before mirroring starts. With USB disconnected, select the device card and click **Start mirroring** to start experimental CoreDevice mirroring. It requires iOS or iPadOS 27 or later, an existing pairing and device binding, Developer Mode and a matching developer image. A wired connection takes priority when USB is attached. When the picture appears, Mirract requests the device’s system audio. Play something on the device to hear it in Windows. Preview volume and mute affect local listening. Recording and streaming can use the source audio even while the preview is muted. If the device declines audio, the picture continues.

On `main`, CoreDevice mirroring and wireless control share a connection. The main window, independent window and shortcuts cannot toggle wireless control separately for that device. Choose **Stop mirroring** to end the shared session. You can still control other devices independently.

### AirPlay music

Select the original wireless receiver from the music app’s AirPlay audio picker on the iPhone. The music card shows the title, artist and artwork supplied by the sender. When the sender offers remote control, use Previous, Play/Pause or Next on the card to control playback on the phone.

## Reverse control

Click **Start control** on the toolbar or the independent preview menu. Click **Stop control** to keep mirroring without forwarding input. The button shows the active method. Existing toolbar layouts keep one control button at the first previous position.

Under **Settings → Control**, the wired and wireless input picker determines touch capabilities. **Default connection** selects the first method. The default order is USB → Wi-Fi → Bluetooth. Use **Swap backups** to swap the last two. **Match mirroring** starts with the mirroring transport.

- **Switch if connection fails** tries available methods bound to the same device. If an established connection drops, Mirract first tries to restore it, then tries unused backups in order. Bluetooth waits up to 30 seconds for the phone to connect or reconnect when a backup is available. Cancelling, changing the device binding or needing authorization stops the sequence.
- **Connect when mirroring** is off by default. Existing preferences are preserved. Automatic control waits for usable video, including when an audio-only or protected stream switches to video. USB and AirPlay mirrors of one phone share a single control connection.
- Turning off automatic connection cancels pending automatic starts. Established connections and manual starts continue. After a manual stop, changing the default connection will not restart control for the current session. Click **Start control** to resume.
- Turn off **Confirm before connecting** to skip routine startup confirmations. **Hide progress and success notices** leaves pairing, permission requests and final errors visible.

### Multi-finger mouse gestures

With a multi-touch USB or Wi-Fi connection, hold **Shift** and left-click or drag in the main or independent preview. Release the mouse button to lift both fingers. Under **Settings → Control → Keyboard and shortcuts → Configure shortcuts → Multi-finger mouse gestures**, choose Shift, Ctrl or Ctrl + Shift with left click for two or three fingers. Three fingers start unassigned. To swap bindings, clear the first one before assigning the other, then save. Single-touch and Bluetooth connections do not support these gestures.

### Background clicks in independent windows

Start USB or Wi-Fi control and confirm you can tap the independent preview. In **Settings → Control → Preview window controls**, enable **Allow background clicks and touch in independent windows** and confirm the warning. The setting is off by default and applies to all independent windows.

Target the window directly with left-button down, move and up messages or native touch. Tools that simulate global clicks may still move the system cursor or change focus. Keyboard shortcuts retain their normal focus rules. Hiding, minimizing or enabling click-through pauses background input. Turning off the setting releases background contacts. Contacts also expire after 10 seconds without a new message. The main preview and Bluetooth control stay foreground-only.

| Method | Requirements |
| --- | --- |
| USB touch | iOS or iPadOS 17.4 or later, trusted cable connection, Developer Mode, a matching developer disk image (DDI), and a working HID service |
| Wi-Fi touch | The same software and service requirements, existing pairing, and a reachable local network. Initial setup may require USB. |
| Bluetooth | A Windows adapter and driver with BLE Peripheral support and HID pairing. Enable AssistiveTouch on iPhone. You can skip this step when pairing an iPad. |

### USB and Wi-Fi touch control

Choose USB or Wi-Fi under **Default connection** and click **Start control**. Follow the status-window prompts and wait for the ready state. The first DDI preparation can take minutes. Universal HID supports the mouse, keyboard, key mapping, and up to five concurrent touch contacts. On supported devices, reverse-control settings can show or hide the phone's keyboard.

**PC input method (`main`).** For local composition, enable **Settings → Control → Keyboard and shortcuts → Use the PC input method** (off by default). With wired or wireless Universal HID that supports paste, click a text field on the device and choose a candidate on the PC. Only committed text is pasted. This may replace the device clipboard. Avoid typing passwords.

**Temporary switching (`main`).** Under **Configure shortcuts → More settings shortcuts → Add setting shortcut**, choose **Toggle PC input method**, press a keyboard shortcut or mouse side button in the capture field and save. This works in the main and independent previews without changing the saved preference. With key mapping active, press once to pause mapping, release mouse look and type on the PC. Press again in the same window to restore mapping and the previous camera lock. Leaving that window ends temporary typing. Press `F2` to lock the camera again after returning.

Mirract shows the preparation prompt up to three times per device across manual wired and wireless starts. The count survives restarts. Cancelling stops that attempt and counts as one display. Automatic connections and recovery skip the prompt without using a turn. Binding, trust and Developer Mode checks still apply after the third prompt.

On iOS or iPadOS 27 and later, select a bound device and open **Settings → Control → Wired and wireless input**. **Automatic** is the default. Click **!** next to the heading to compare camera behavior, auto-lock, gestures, keyboard, clipboard and fallback behavior. The table highlights your selection without switching modes. Mirract saves one preference per device across USB and Wi-Fi. Select **Reconnect control** to apply it during an active session or wait until the next start. Automatic recovery retains the current session's choice.

| Input | When to use it | Camera impact |
| --- | --- | --- |
| Automatic | Tries Direct multi-touch first and falls back to Single touch if unavailable. Features depend on the active mode. | No extra screen stream |
| Direct multi-touch | Uses Universal HID for multi-touch, cross-device copy and paste, and on-screen keyboard visibility where supported. No fallback. | No extra screen stream |
| Single touch | Uses Indigo for one finger, edge gestures, system buttons and physical keys. Cross-device clipboard shortcuts and keyboard visibility controls are unavailable. | No extra screen stream |
| Screen stream | Uses pre7 CoreDevice screen authorization. Try it for [auto-lock](https://github.com/RayrenSX/iPhoneMirror/issues/118) or [Pinyin selection](https://github.com/RayrenSX/iPhoneMirror/issues/119) issues. | The [phone viewfinder may go black](https://github.com/RayrenSX/iPhoneMirror/issues/110) |

The highlighted button shows your preference. The text below shows the active mode. If Indigo is active, select **Direct multi-touch** and reconnect to retry direct HID. Choose **Automatic** again if unavailable. Single touch still supports manual clipboard transfers and automatic text sync.

Control does not change the system auto-lock timer. Some users report that screen authorization keeps the phone awake. Behavior varies by device and OS. CoreDevice mirroring uses its own screen stream. Set the hardware keyboard layout on the phone to match your keyboard.

Right-click a device in the main list and choose **Rename device** to set its display name. Renaming it in the device binder updates the same name. Devices without a custom name display the name they report.

### Bluetooth control

On iPhone, enable **Settings → Accessibility → Touch → AssistiveTouch**. You can skip this step when pairing an iPad. Select the device profile in Device Binder, start Bluetooth pairing and choose the PC on the phone. If no Windows prompt appears, press Win+N and open the Add a device notification. Compare the codes on both screens, confirm the pairing, then bind the matching client in Mirract. Choose Bluetooth under **Default connection**, start mirroring and click **Start control**. In relative mouse mode, pause with the configured release shortcut, usually `F9`. Absolute mouse positioning is experimental. Bluetooth provides pointer and keyboard input. Touch key mapping and real multi-touch require USB or Wi-Fi control.

If the phone appears in the list but you cannot select it, keep the pairing window open. The list updates when the phone subscribes to the PC’s HID service. You can also select **Refresh devices**. Check the device ID and connection time before confirming. Other Bluetooth accessories connected only to Windows stay unavailable. If a bound phone disconnects, Mirract waits for the same device to reconnect.

### Keyboard mapping

Open **Settings → Control → Manage keyboard mappings**. The profile library opens in the right sidebar. Choose **New profile** to start editing immediately. Click the generated name to rename it. You can also import JSON or edit an existing profile.

The editor leaves the preview in place. Without a mirror, the preview becomes a practice canvas. Practice edits the current profile, so make a copy first to keep the original.

1. Click an empty spot in the preview or drag a swipe path. The position is saved automatically. Leave the key field blank to show a label without sending touches.
2. Click the label in a row marked **Unbound** and press a key to bind it. Esc cancels recording. Click an existing key to rebind it or its action name to change the gesture.
3. Hover over the key field and click × or choose **… → Clear key** to keep the label, style and gesture without a binding. Use **…** to change the style, disable the binding or delete the point. Drag to move it in the preview. Ctrl+Z undoes a move.
4. Use the arrow beside **Add key** to choose a double tap, long press or hold before placing a key. Long press uses a fixed duration. Hold lasts until key release. Choose **Advanced…** for custom timing or a directional swipe.
5. Turn on keyboard mapping and click **Done**. With USB or wireless touch control ready, click the preview to use your keys. Mapping is off by default.

#### Key profiles

Click the back arrow to return to the library. Press Ctrl+F to search by name, key or marker label. Ctrl+N creates a profile. Esc clears the search and then closes the library. Use **…** to save a copy, rename, export or delete.

Each profile includes touch actions, WASD and mouse look settings, and marker styles. Switching pauses input until you enable mapping again. **Switch** keeps the library open. **Edit** selects the profile and opens the editor. JSON imports append profiles without changing an existing selection or local editor shortcuts. Importing into an empty library selects the first profile with mapping off.

#### Key markers

Double-click a key in the preview to choose a circle, rectangle or joystick. Clearing a key restores its custom label or, if unnamed, the last key name. Unbound swipe arrows remain visible after editing. Switching WASD off and back on preserves the joystick and mouse look styles. Scroll to resize, use W/A/S/D to adjust position and Q/E to adjust opacity. Ctrl+C and Ctrl+V paste a copy without an action. Open **WASD, mouse and display** at the bottom of the editor. You can change shortcuts, label visibility, opacity, WASD and mouse look here.

The independent mirror menu and optional preview toolbar action open the same editor. With multiple mirrors, check which preview is selected. Finish editing to restore normal mouse input.

Profiles save with Mirract settings. Existing marker layouts are read on first use and the original file is preserved. Key profiles and automation workflows are stored separately.

### Key mapping

Mappings pause while editing, entering text, or switching devices. Mappings, the mouse, and the touchscreen share five touch contacts. Suppressing a mapped key's normal Windows action is optional.

### Gestures and workflows

Select a device and start mirroring. These options are off by default or start on demand.

| Settings | How to use |
|---|---|
| Wireless AirPlay · Click to wake | Always enabled when reverse control is available. When the phone sleeps and AirPlay explicitly pauses, click once to send a side-button press. A lit phone may lock. Ordinary video stalls do not trigger wake. |
| Control → Mouse and wheel → Ctrl + wheel | Point at a photo, map or page that supports zoom and hold Ctrl while scrolling. Requires Universal HID, including direct wireless HID. |
| Control → Clipboard | Check the device and connection above the buttons, copy text on the source and choose a direction. The buttons update the destination clipboard without pasting, even with automatic sync off. When image transfer is enabled, PNG and JPEG take priority. In shortcut settings, bind separate shortcuts for automatic text sync and two-way image copying. Each toggles a preference for all devices. Universal HID also supports Ctrl+C and Ctrl+V. When sending to the device, Mirract converts PNG images over 1,020 KiB to JPEG with a white background and scales them down if needed. Use file transfer to keep the original. |
| Control → Keyboard mapping | Turning off key mapping pauses all bindings and keeps your configuration. Review which keys will resume before enabling it again. Choose Leave WASD off to resume ordinary keys while retaining joystick and camera settings. Open **WASD, mouse and display** at the bottom of the editor and enable WASD and mouse look. Pick both centers directly in the preview. Adjust radius, sensitivity and vertical inversion. Focus the preview, use WASD to move, F2 to toggle mouse look and Esc to release. Moving and looking together requires multitouch. Both mouse buttons start unbound. Pick a tap target for either button in the preview. Each press sends one tap only while the preview has focus and mouse look is locked. Clear either binding individually or reset game settings to clear both. |
| Control → Bluetooth mouse mode | Choose Hide PC cursor, Visual positioning or Absolute positioning. Stop Bluetooth control before switching to or from absolute mode. You may need to pair again. When binding for the first time, select the device explicitly. Refresh if it is missing. Devices bound to other profiles are unavailable. For visual positioning, keep the AssistiveTouch pointer visible in the video. The pointer moves briefly during initial calibration. If the mouse and video axes differ by 90° in landscape, two consecutive movements let the app correct the direction without changing the device profile. Wait for it to settle before clicking. If the pointer cannot reach the target or tracking is lost, the pending tap is cancelled. Follow the preview prompt and move the mouse to retry. If the pointer moves sideways, adjust and apply the landscape direction. Some iPads need Up. This feature is experimental. |
| Control → Simple automation | Create workflows from screen text, gestures, delays, and saved workflows. You can edit, import, and export JSON offline. |

### Manage workflows

**Simple automation** opens the workflow library. Press `Ctrl+F` to search by name, device or shortcut. **Run** plays the saved version once. **Edit** opens the preview and step editor. Use the **…** menu to save a copy, rename, export JSON or delete a workflow. A copy leaves the shortcut with the original.

Select **Workflow library** or press `Alt+Left` to return. You can resume unsaved edits even after closing and reopening the window during the same app session. Each window keeps one draft. Choose **Save** or press `Ctrl+S` before quitting the app. Imported JSON opens in the editor for review. Save it to add it to the library.

### Create your first workflow

Start with a step that waits for a label to appear. You can test recognition before sending any input to the phone.

1. Mirror the device and open a screen with a distinctive label. Go to **Settings → Control → Simple automation → Open workflows**. Choose **New workflow**, select the device and refresh the preview.
2. Choose **Add action → Wait for text**. Type a word visible on the screen, such as “Next”. Use the magnifier to test the step. Exactly one label must contain the keyword.
3. If more than one label matches, drag a smaller area in the preview or enter a longer phrase. Double-click to clear the area. If nothing matches, check the Windows OCR language and refresh the preview.
4. Select **Run workflow**. The wait step completes without tapping. Select **Stop** to interrupt a run. To tap a button, connect control, add **Find text and tap**, enter the entire label, and confirm the highlighted match.
5. Select **Save**, give the workflow a name, and choose the current device or specific devices. A shortcut runs the saved version, so save again after editing.

### Record and loop gestures

1. Connect USB or wireless touch control, open **Simple automation**, create or edit a workflow and select one device. To run independently, right-click a mirror window and choose **Simple automation**. Playback stays on that device even if a saved workflow lists other targets.
2. Choose **Record gestures**. Use the mouse or one finger on the live preview or its mirror window. Actions reach the phone immediately. Taps, double taps, long presses, swipes and waits appear on the right. Each drag becomes one swipe. Pauses shorter than 0.18 seconds are skipped.
3. Stop recording to keep the steps or discard to restore the previous list. You can edit waits, reorder or delete steps and pick new positions. A workflow holds up to 30 steps. Each gesture can last up to 10 seconds.
4. Return to the starting screen and try one run. Then set **Runs** or **Until stopped**, adjust the gap and run again. Choose **Stop** or press `Esc` in the workflow window. Independent windows can run and stop separately. Closing a mirror window stops its workflow.

The editor updates the preview during gesture playback and briefly after the run finishes or you stop it. The highlighted image stays still while you confirm a text tap. If the phone finishes loading a page later, choose **Refresh frame** to check it without running the workflow again.

Saved steps retain gesture paths and waits. When a mirror opens a workflow for another device or several devices, save it as a new workflow for this device to keep the original and its shortcut intact. Loop controls apply to manual playback in the current window. Reloading a workflow or using a shortcut defaults to one run.

### Swipes and multiple devices

Choose Add action and select Swipe under touch and keyboard controls. The default swipe moves up in 300 ms. Select the direction in the step to change it. Choose Edit path and duration to draw a custom path from the dot to the arrow tip, even offline. Click Apply to update the step and Save to keep the workflow.

Use the pointer beside a touch step to pick a point or drag a swipe path. Coordinates are percentages of each device’s screen. Picking a new position preserves the duration. Press `Esc` to cancel. Lock, restart, and shutdown require confirmation. Place restart or shutdown last.

Select targets from the device menu. The preview, OCR test and position picker use the first device you select. Each device starts its own run and reports its progress independently. A saved workflow call uses the caller’s target devices and the called workflow’s steps, recognition timeout, region and tap preference. Its shortcut and saved target selection apply when it is launched directly. A workflow cannot call itself directly or indirectly.

A device needs a compatible reverse-control connection for each action. Launching or closing an app needs Device Hub. Use the magnifier to select an installed app, or enter its bundle ID directly. Restart and shutdown require a ready USB device. Legacy text-only JSON still imports. A JSON file can reference saved workflows, so those workflows must also exist in the local library.

## Picture, sound, and preview tools

Settings are grouped under **App**, **Projection**, and **Control**. Projection resolution, frame rate, and decoder preferences save when changed. Color adjustments and receiver settings use their own save or apply buttons.

**Settings → Projection → Mirroring audio output** offers **Windows** for PC playback. Eligible USB sessions can select **Phone only**. Stop recording or streaming first when it uses the phone's audio. For wireless AirPlay, choose the audio destination on the phone.

On `main`, Mirract remembers the preview volume and mute setting across reconnects and app restarts. USB and CoreDevice share these settings when they use the same device ID. AirPlay saves them separately for each sender ID. The initial volume is 100%. Additional AirPlay senders start muted when another sender is playing.

Choose a lower **Playback buffer** to reduce latency or a higher one if sound breaks up. **Lip sync** can delay the preview briefly to align it with audio.

**USB volume buttons (`main`).** For a trusted USB device, select **Windows** under **Mirroring audio output** and turn on **Use device volume buttons (experimental)**. The switch defaults to off and is saved per device. Each step moves that device’s preview slider by 6.25 percentage points. The iPhone or iPad may show no volume indicator. Mute, Windows master volume, recordings and streams are unaffected.

While enabled, Mirract filters the live device system log for volume requests without saving the log. Switching to device audio, disabling the switch or ending USB mirroring stops observation. Some system versions omit these events. Use the PC slider if the buttons have no effect.

### GPU frame interpolation

Select a wired or wireless device, then enable **Settings → Projection → Picture settings → GPU frame interpolation**. With RIFE, enter a whole number from 1 to 1000 fps. Press Enter or leave the field to save, or press Esc to cancel the edit. Each device starts with interpolation off and a target of 120 fps. Turning it off restores the previous local frame rate limit.

**Interpolation GPU** prefers the Windows high-performance GPU by default. You can also choose an adapter. Changing GPUs recreates the preview. Using different GPUs for decoding and frame generation can add copying overhead.

| Engine | How it works |
| --- | --- |
| Auto (recommended) | Uses RIFE 4.22 Lite. |
| RIFE 4.22 Lite | Lightweight DirectML model. Start here for higher frame rates. |
| RIFE 4.26 | Full DirectML model with higher GPU load. |
| NVIDIA DLSS (experimental) | Selects an NVIDIA adapter and calls DLSS Frame Generation through NGX. Requires GPU and driver support for the selected DLSS Frame Generation mode. |
| AMD FSR (experimental) | Runs FSR 3.1 Frame Generation through FidelityFX on compatible GPUs, including non-AMD adapters. |

FSR and older DLSS components run at up to 2×. A 60 fps input targets 120 fps. The [DLSS MFG preview](DLSS_MFG_PREVIEW.md) explains the optional 2×–6× components and recording that follows the preview.

On `main`, **Match display refresh rate** picks a whole DLSS multiplier for the current display. With 60 fps input, the targets are 2× through 6× for 120, 180, 240, 300 and 360 Hz respectively, and 2× for 144 or 165 Hz. Mirract shows the originals when input already meets or nears the display refresh rate, except during [90 FPS streaming](#recording-streaming-and-obs). Manual mode keeps your chosen target. GPU support and load still limit the actual rate. Switch back to RIFE for custom rates such as 144 or 165 fps. Your previous rate is preserved. Choosing Auto for the GPU keeps your selected engine and prefers a compatible high-performance GPU. Mirract checks DLSS and FSR support through their SDKs and disables incompatible GPUs. If you switch engines and the selected GPU is incompatible, the GPU selection returns to Auto.

**Third-party multi-frame generation (`main`, experimental, off by default)**

Go to **Projection → GPU frame interpolation → Third-party multi-frame generation (experimental)** to manage compatibility. You can disable it even with no device selected or frame interpolation turned off. To import a package, open [Project downloads](https://github.com/sdli1995/dlssg_for_sm86/releases/tag/0.4.3-bugfix2) and download the release asset dlssg-release-0.4.3-bugfix2-x64.zip. Source archives and repacked files are rejected. Choose **Import local ZIP**, review the terms, then choose **Enable compatibility**. Fully exit and restart Mirract after enabling or disabling. Import alone does not enable generation. Official frame generation components are still required. Version 1.0.0 supports up to 2×. Higher rates require a multi-frame provider such as mfg1 and compatible hardware.

Third-party DLLs run inside Mirract. The author's MIT license excludes NVIDIA runtime files and derived kernels. Read THIRD_PARTY_NOTICES.txt in the archive and confirm your right to use these files. Mirract does not bundle or automatically download this package. Import stores the original archive locally. When enabled, Mirract extracts only DLSS frame generation files and third-party notices. It does not enable XeSS, Super Resolution or Ray Reconstruction modules. If module loading, the first capability query, or the first frame-generation initialization terminates unexpectedly, the next launch automatically skips the third-party module, clears the enabled state while keeping the imported ZIP, and restores native mode until you explicitly re-enable or re-import and restart.

Mirrored video lacks game depth and motion vectors. The integration uses a flat depth plane. On `main`, DLSS uses zero motion vectors and skips the external NVIDIA Optical Flow pass. Performance and image quality may vary with the GPU and mirrored content. FSR tries that component on supported NVIDIA GPUs and can use its internal optical flow if initialization fails. Fast scrolling, abrupt brightness changes and scene cuts can produce ghosting or repeated frames. The target is not a measurement of displayed frames.

In RIFE, choose **Custom** for a custom target such as 144 or 165. The 2×, 3× and 4× options track input timestamps. For example, a 30 fps source at 3× targets 90 fps. Selecting Custom restores your custom value. The preview displays original frames while the model loads. In large windows, only intermediate frames use a lower generation resolution. Original frames retain the preview resolution and take priority when the display queue is busy. The achieved preview rate can fall below the target. Hover over **Preview rate** in the bottom status bar to see the active engine. An unavailable manual selection, HDR preview surface or sustained overload restores the original frames with a warning. Legacy provider selections migrate to Auto, keeping the saved GPU and frame rate.

When you first enable GPU interpolation, select **Download interpolation components** to install both RIFE models, DLSS, FSR and their runtimes together. Original frames remain visible until installation completes. You can cancel or retry the download. Mirract verifies the archive and each file and keeps the components under `%LOCALAPPDATA%\iPhoneMirror\Components\FrameGeneration`. App updates reuse the same package, including offline. To install offline, place the matching official component ZIP beside the executable and select the same button.

Try matching the display refresh rate, such as 144 fps for a 144 Hz screen. Actual results depend on source timing, GPU load and display refresh rate. Interpolation adds latency and may cause ghosting during fast motion. Turn it off if control responsiveness takes priority.

By default, only the main and independent previews use generated frames. To include them in an output, opt into **Follow the DLSS preview** for recording or **90 FPS streaming with DLSS frames** for streaming. See [Recording, streaming, and OBS](#recording-streaming-and-obs). Device output, screenshots and virtual camera feeds stay unchanged.

The bottom status bar separates **Input rate** from **Preview rate**. The latter counts successful main-preview submissions each second, including generated frames. It excludes retries and other windows. A dash indicates no reading. A static screen can settle at zero. This measures submissions, not physical display refreshes. To add the metric to an existing custom layout, right-click the status bar and open the component library.

### Screenshots and screen text

Add missing buttons through **Settings → App → Customize top toolbar** or the toolbar context menu.

Right-click the bottom status bar or open **Settings → App → Customize bottom status bar**. Drag metrics to reorder them, select one to hide it, or open the component library to add it back. You can hide battery level and temperature independently while USB monitoring and alerts remain active. **Use icons instead of labels** keeps values and units visible. Choose **Done** to save or **Cancel** to undo the changes. If all metrics are hidden, reopen the editor from settings to restore the defaults.

- Click **Screenshot** or press `Ctrl+S` to save the current frame as PNG or JPEG. The frame excludes window borders and controls.
- Right-click **Screenshot** for **Copy screenshot** or **Quick save to last folder**. Quick save uses PNG and defaults to Windows Pictures. If the previous folder is missing, pick a new one.
- Click **Copy screen text** or press `Alt+C`, drag over the frozen frame, and press `Ctrl+C` to copy. Press `Esc` to resume video. Recognition runs on the PC using installed Windows OCR languages.

### Choose a file transfer method

Select **Settings → App → File transfer**. This setting controls drops on the main and independent previews. Dropping onto a specific device card always uses that device’s shared documents or IPA installer.

| To do this | Select | Requirements |
|---|---|---|
| Exchange text, photos, or files in a browser | [Two-way Safari transfer](#transfer-with-safari) | A shared trusted network. Works without mirroring or control. |
| Write to a specific app or install an IPA | [App documents / IPA installation](#send-files-and-install-an-ipa) | Wired or wireless control and an app that supports file sharing or an eligible IPA. |
| Use AirDrop | [AirDrop with NekoDrop](#use-airdrop) | Install NekoDrop separately and check the recipient. |

### Transfer with Safari

1. Select **Two-way Safari transfer → Transfer text and files**. Choose the PC address on the phone’s network and click **Start transfer**.
2. Open the displayed link in Safari and enter the six-digit pairing code shown on the PC.
3. To send files to the phone, choose files or drop them on the preview. Review the queue. Press `Delete` to remove selected entries. Click **Share all**, then refresh the Safari page and download the files. Text has a separate share button.
4. To send files to Windows, upload them in Safari. Select **Open received files folder** on the PC. You can copy received text manually or enable automatic copying.
5. Click **Stop transfer** or close the window when done. Sessions expire after 30 minutes. Reconnecting invalidates the old link and shared items. Files already received stay on the PC.

Each file can be up to 512 MiB. A session allows up to 100 files and 2 GiB across both directions. HTTP is unencrypted. Use a trusted network. If the page fails to load, check for guest Wi-Fi isolation. After changing networks, stop the session and click **Refresh networks** to choose a new address.

### Send files and install an IPA

Use **Send files** or drop files into the preview to select an app that supports file sharing. Shared documents require the target device's ready USB or Wi-Fi control connection. When you drop an IPA, choose **Transfer** or **Install**. For installation, check the target device and package, select an existing valid signature or a supported signing method, and confirm. Signing options include an Apple account, a P12/PFX file, or a certificate and private key with provisioning profiles.

### Use AirDrop

Install NekoDrop 2.8.0 or later on Windows, then choose **AirDrop with NekoDrop** under **Settings → App → File transfer**. The app finds installed copies automatically. Use **Choose executable** to select nekodrop.exe manually. [Official NekoDrop releases](https://github.com/zheznanohana/nekodrop/releases)

Right-click a device in the source list and open **AirDrop** to send files, receive files, or view transfer history. Check the recipient in NekoDrop. If you configured a default recipient there, NekoDrop may send directly to it. On iPhone, use the built-in AirDrop feature.

When control is ready, you can still choose to install dropped IPA files with NekoDrop enabled. Mirract cannot specify a NekoDrop recipient. Verify the default device before handing over files. Switching back to app documents hides AirDrop in the device menu and preserves the executable path.

## Independent windows and full screen

Maximizing the main window uses the current monitor’s work area and keeps the Windows taskbar visible. Full-screen preview fills the entire display. Exiting full screen restores the previous window state.

Choose **Preview window** to move the selected device's picture into a separate window. The same button changes to **Back to main window**. Click it again or use the button in the main preview area to bring the picture back while mirroring continues. `Ctrl+Shift+P` also switches between the two windows.

With reverse control off and the window unlocked, drag the picture to move the window or drag an edge to resize it. With reverse control on, hold `Alt` and drag the picture. This also moves a locked window without resizing or unlocking it. Wired and wireless control still send gestures at the top of the picture to the phone.

Choose **Window → Lock window** to keep the window size unchanged when the device rotates. With automatic placement or the last layout, unlocking resizes the window to match the current orientation. The `main` build fixes a loss of wired and wireless touch input after unlocking.

The context menu includes rotation, mute, topmost, position locking, borders, opacity, and reverse control. `F11` or `Alt+Enter` toggles full screen. `Esc` exits.

**Settings → Projection → Independent window startup layout** lets you restore the last per-device layout, place windows automatically, save the current layout as a preset, or enter a custom position and size. The selection applies when the window next opens.

The last layout remembers the position, size, lock state and corner choice when the window closes. In a custom layout, enter or clear X and Y together, and width and height together. Coordinates accept both `-1920` and `−1920`. Press Enter or leave a pair to validate it. Switching away and back after a validation error restores the saved values.

To save square corners, right-click the independent preview and choose **Image → Remove rounded corners**. If the command is unavailable, leave full screen, restore the window to normal size and hide the device frame. Select **Use saved preset**, then click **Save current window as preset**. This saves the window position, size and corner choice for that device. Older presets keep rounded corners until you save them again. Temporary changes leave the saved preset intact.

At opacity below 80%, click-through is available under **Window → Style**. Restore interaction with `Ctrl+Alt+Shift+P` or the tray menu. Use **Reverse control → Shortcut settings** to configure window actions and choose which Windows hotkeys to pass through or block.

### Click device frame buttons

On iPad and both iPhone Duo displays, the volume buttons follow the preview orientation. The upper or right button raises the volume and the lower or left button lowers it. Mirract does not read the device's fixed-position volume preference. Other iPhones keep their original button assignments.

Enable the device frame under **Settings → App** for the main preview or independent windows. **Settings → Control → Click device frame buttons** is on by default. With control connected, hover over a button on the active frame. When the hand and action name appear, click once to change the volume, mute or lock the device. Availability depends on the frame and control connection. The hint appears outside the frame when there is room on the current display. Near a screen edge or the taskbar, it moves inside and the hand turns toward the button. The left edge accepts clicks slightly outside the button. Hovering sends no input. Dragging a resizable edge still resizes the window.

### Show the iPad Dock

In **Settings → Control → Configure shortcuts → System navigation**, assign a shortcut to **Show Dock (iPad)** and save it. With wired or wireless control active, open an app on the iPad, focus its preview and press the shortcut. Mirract swipes up a short distance from the bottom center and pauses to reveal the Dock. After rotating the iPad, wait for the preview orientation to settle. In 1.8.6-pre3 the shortcut is ignored on all iPhones, including Duo.

### Go back with the right mouse button

1. Open **Settings → Control**. Under **Keyboard and shortcuts**, select **Configure shortcuts** and find **System navigation**.
2. Right-click is assigned to **Go to Home Screen** by default. Click its shortcut field and press `Delete` to clear it, or assign it another shortcut.
3. Right-click the shortcut field for **Go back (USB or Wi-Fi)**, then select **Save**.

With wired or wireless control active, right-click inside the focused main or independent preview. When Mirract recognizes a Back chevron near the top left, it taps the button. This also checks the detail pane in iPad split views. When the button cannot be identified, Mirract swipes right from the screen’s left edge. Apps that support swipe-back can use this gesture to return to the previous page.

In the main preview, unassigned right and middle mouse buttons no longer send taps to a device under wired or wireless touch control. Use the left button to tap.

## Recording, streaming, and OBS

Set **Device audio offset (ms)** separately for recording and streaming before starting each output. The range is −1000 to 1000 and the default is 0. If sound is 150 ms early, enter `150` to add silence at the start. If sound is 100 ms late, enter `-100` to trim the first 100 ms. Check a short clip before going live. The microphone and local playback stay unchanged. Unsaved offsets last until you exit or reload saved recording settings for that source. A fixed offset cannot fully correct drift.

Click **Save recording settings** to remember the resolution, frame rate, bitrate, whether to follow the DLSS preview, and device audio offset for the current device. These settings apply when you reopen the recording tab, restart Mirract or use the recording shortcut. Select the microphone separately. **Restore defaults** clears the saved settings for this device and restores the preview size, fixed 30 fps, 6000 kbps and zero offset.

To include generated frames, select **Follow the DLSS preview** and keep the same device’s SDR DLSS preview visible. The recording uses the timing of successfully submitted frames. If the encoder falls behind, recording stops with an error. In this mode, **Stop mirroring** waits for recording to finish before releasing the preview. An unexpected disconnect can still leave a partial file.

If USB video keeps updating but audio packets stop for about four seconds, Projection settings show a warning until audio resumes. When a game uses the phone microphone, try the experimental Bluetooth audio input for OBS. The app leaves the audio route unchanged unless you switch it.

To check the fix for [USB video freezing when the microphone switches on](https://github.com/RayrenSX/iPhoneMirror/issues/108), keep **Mirroring audio output** set to **Windows**. Toggle the microphone in the phone app and check both motion in the preview and the audio meter in OBS. If only the sound drops out, you can send it over Bluetooth while keeping video on USB.

1. Pair the iPhone with the PC in Windows Bluetooth settings. Connect it over USB, select it and set **Mirroring audio output** to **Phone only**. Mirroring does not need to be running.
2. Open **Settings → Projection → Bluetooth audio to OBS (experimental)**. Enable it, approve the Windows prompt and choose the PC as the audio output in iPhone Control Center.
3. Copy the address shown in Mirract. In OBS, add a **Media Source**, clear **Local File**, paste the address and set **Input Format** to `nut`. Use **Window Capture** for video. Turn off Bluetooth audio forwarding or select another device to end the feed.

- **MP4 recording.** Stop recording to finalize and save the file. If you cancel the save dialog, the app retains the completed recording for later. When saving to another drive, a player may keep the temporary copy open. If Mirract shows both paths, check the saved video, close the player and remove the temporary copy when you no longer need it.
- **Streaming.** Choose RTMP, SRT, or WebRTC/WHIP and enter the destination. Streaming defaults to original decoded frames at a selectable 10–60 FPS (30 FPS by default). To opt in, select **90 FPS streaming with DLSS frames** before starting. Suitable frames from the same device’s active DLSS preview fill the 90 FPS timeline; missing frames use time-matched originals, or hold the previous frame until newer content is available. Reopening settings while live shows the active streaming mode. Resolution and bitrate remain adjustable. Turning the option off restores your chosen original-frame rate. On `main`, with DLSS automatic display matching, the active 90 FPS stream temporarily keeps a minimum 2× generation target even on a low-refresh local display. A 90 FPS timeline does not guarantee 90 distinct frames or that a service accepts this rate. Recording and virtual camera keep their own settings. An optional microphone can be mixed into eligible device audio on the streaming tab.
- **OBS.** Add **Window Capture** and select the independent window named `Mirract — <device name>`. Older published builds use the `iPhoneMirror` prefix. Prefer Windows Graphics Capture. On a multi-GPU PC, run Mirract and OBS on the same GPU. Add application audio capture for `iPhoneMirror.exe` if needed.
- **Virtual camera.** Requires Windows 11 and administrator permission for the first installation. Select **Mirract Virtual Camera** in the receiving app. Capture audio separately.
- Enable **Start the virtual camera when mirroring starts** under **Settings → Projection → USB automatic actions** to start an already installed camera at the source aspect ratio and 30 fps on the next USB session. This is off by default. A manual stop lasts for the session. Recording and streaming take precedence.
- To customize the waiting screen, save a PNG as `%LOCALAPPDATA%\iPhoneMirror\virtual-camera.png` and restart the camera. Use at most 16 MiB, 8192 pixels per side and 16777216 pixels total. The image fits without stretching. Missing or unreadable files use the built-in screen.
- If an active mirror loses its video for about 1.5 seconds, the virtual camera shows a waiting screen. Live video resumes when the same source recovers. Stopping mirroring or the virtual camera ends the output.

Mirror each device, then use **Mirroring device** in the output window to start one recording and one stream per device. Use a separate destination or stream key for each stream. **Stop this device’s output** stops both outputs on the selected device. Other devices continue. Suggested MP4 filenames include the device name and start time. Use **Save recovered recording…** for finished recordings after disconnecting or restarting. The virtual camera is mutually exclusive with those built-in outputs. **Phone only** prevents recording or streaming the source audio on the PC.

## Device management

Open **Device Management** in the sidebar. **Apps** lists apps and supports permitted actions such as opening or uninstalling. In **Files**, press `F5` to refresh the folder and the list of apps sharing documents. Media and crash reports remain available if app discovery fails. If an app stops sharing documents, a refresh returns you to the media root and displays a notice.

Use the file's **…** menu to save a copy to your PC. You can follow progress or cancel the download. An existing file is replaced only after you confirm and the transfer finishes. You can download individual videos larger than 1 GiB. The 1 GiB total limit still applies to bulk crash report exports. You can import files into writable folders and delete writable files after confirming. Read-only files and folders cannot be deleted from this menu.

**Map to Explorer** exposes an optional Windows drive with accessible media, crash logs, and app data or shared Documents. The drive can appear before all folders have been discovered. Read-only permissions carry over from the phone. Windows WebClient settings limit transfer sizes. Device or control disconnect and application exit remove the mapping.

On `main`, each mapped file or folder name can use up to 255 UTF-8 bytes. Explorer keeps unique Windows-compatible names intact and shows aliases for conflicting or unsupported names. If a recursive deletion is interrupted, refresh the folder to check which items remain before retrying.

For system logs, profile management, and other advanced actions, click the version on **About** five times and choose **Developer tools → Device tools**.

Open the **Info** tab to see whether StandBy or the Lock Screen is visible. The tab refreshes screen status while visible and connected. A failed device information request leaves screen status available. Use **Refresh** to retry loading device details. Temporary screen status failures are retried automatically. Support depends on the device and its developer disk image. Lock Screen visibility does not establish authentication.

If you have multiple copies of Mirract, hover over the version in **About** to see the executable path and modification time. When launching a second copy, compare the two paths. Choose **Keep running copy** to preserve active mirroring. Save your recording before switching.

Check the running copy for any save prompts. A timeout leaves that copy running. Choose **Keep waiting** or **Cancel switch**. Cancelling closes the new window and cannot recall an exit request already sent. Use **Force close** only if the original copy is unresponsive and you can discard unsaved changes. This requires a second confirmation.

## Local automation API

Subscribe to [capture session events](../api/README.md#capture-session-events) to receive start and stop notifications with read-only access.

Enable **Developer tools → Automation API**, apply the selected port, and copy the key. The API is off by default and listens on IPv4 loopback. Select a device by its returned ID. Automation input requires an exclusive control lease. Release it on completion or use **Reclaim device control** in the app. [HTTP API](../api/README.md) · [Python SDK and MCP](../../sdk/python/README.md)

## Troubleshooting

| Symptom | Checks |
| --- | --- |
| USB device is listed but video stays black | Unlock and trust the phone, check Driver Manager and the cable, and try the other USB mode after stopping capture. Protected video may remain black while the Home Screen works. |
| QuickTime USB activation takes a few seconds | Wait without clicking Start again. After five quick lookups, Mirract tries to refresh the same UsbDk or libusb1 backend and makes up to four more attempts. It verifies the serial number before activation, opening the video interface and restoring normal USB mode, even if the phone changes ports. A device already in QuickTime mode skips activation. Stop mirroring cancels the wait. |
| The log shows `libusb0` | After the configuration switch, Mirract checks the serial number before claiming the video interface. If the serial on the original port is temporarily unreadable, it retries up to twice on the same handle. It stops if the device cannot be verified. After cancelling startup, wait for USB connectivity to return. Windows may request administrator approval to reconnect the original device. After Windows accepts a reconnect, Mirract may retry once if the original device is in normal USB mode, its Windows interfaces are ready and two consecutive Apple device lists omit it. Declining approval stops the retry. |
| USB lookup timed out | The lookup window lasts five seconds. The USB driver may return later, in which case Mirract discards the late result. Unlock the device, connect it directly to the PC and retry once it reappears. Successful lookups log `lookup_attempts` and `prior_failures` in `usb_activation requested` or `usb_activation already_active`. |
| QuickTime USB activation fails with `-2101` | If busy, stop reverse control and close other apps using the device. If the serial number cannot be read, unlock and reconnect the device. If missing, connect it directly to the PC and wait for it to reappear. For a mismatch, check the port and select the correct device. If the device cannot be opened, check access permissions and USB drivers. |
| USB activation still fails | Share the redacted `capture.log` lines from `usb_backend_attempt` through `capture_run exception`. In `usb_activation_lookup`, `reason` describes the last lookup and `results` lists each failure and return code in order. Omit the device serial number. |
| Landscape video appears sideways after restarting USB mirroring | Reset manual window rotation. Stop and restart mirroring while holding the device in landscape, then turn it upright. Report the model, OS, USB mode, window type and whether the window shape or the picture itself is wrong. Include redacted `usb_geometry` lines from both sessions. |
| AirPlay receiver is missing | Look for the configured name, which defaults to `Mirract AirPlay`. Use the same local network, avoid isolated guest Wi-Fi, apply receiver changes, and check the firewall. |
| AirPlay connects and then stalls | Check the firewall for negotiated media ports, lower the receiver resolution to 720p or 540p, or try UxPlay. |
| Wireless component reports Bad Image or 0xc0e90002 | Verify hashes. For ZIP, unblock the archive and extract it fully. On managed PCs, check execution policy with the administrator. |
| Sound is missing or breaking up | Check the Windows mixer and default device, then the USB output setting or AirPlay audio route. Increase buffering if needed. |
| USB or Wi-Fi control sends no input | Check trust, Developer Mode, pairing, the DDI/HID status, and the selected device. |
| [iPad mini USB video is 90° off](https://github.com/RayrenSX/iPhoneMirror/issues/109) | Reset manual rotation in the independent window. In USB AirPlay mode, rotate the Home Screen from portrait to landscape and back, pausing five seconds each time. Check the status bar and Dock. If the image stays sideways, include the model and a redacted capture log covering those turns. |
| [Ñ or punctuation produces the wrong character](https://github.com/RayrenSX/iPhoneMirror/issues/114) | USB and Wi-Fi control forward physical key positions. Match the Windows layout and the iPhone hardware keyboard layout to your physical keyboard. With Spanish (Latin America), test the key to the right of L with and without Shift. |
| [The iPhone camera viewfinder goes black during Wi-Fi control](https://github.com/RayrenSX/iPhoneMirror/issues/110) | Select **Automatic** or **Direct multi-touch** and reconnect control. Use AirPlay for mirroring. Compare the viewfinder on the phone with wireless control on and off. Report whether the phone, the PC preview, or both go black. |
| Bluetooth will not pair | Check BLE Peripheral support, the device binding and, on iPhone, AssistiveTouch. If prompted, remove the stale pairing on the phone before pairing again. |
| Independent window is click-through | Restore interaction with `Ctrl+Alt+Shift+P` or the tray menu. |
| OBS shows black | Confirm the independent window has video, then try Windows Graphics Capture and the same GPU for both apps. |
| Explorer files are missing or cannot be written | Wait for discovery, confirm that the app exposes the folder, and check permissions and the Windows WebClient transfer limit. |

In **About → Diagnostics**, copy the relevant logs and the full version. Include the Windows and iOS versions, device model, connection method, reproduction steps, and time of failure. Redact personal information, API keys, and pairing records. [Support and reporting](../../SUPPORT.md)
