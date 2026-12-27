# Mirract Python SDK and stdio MCP

[简体中文 SDK 与 MCP 说明](../../docs/zh-CN/SDK.md)

The examples use the local Mirract Automation API. The [extended automation examples](#extended-automation) target `main`. Check `/api/v1/openapi.json` on your running app before using them with a release build. The SDK requires Python 3.10+ and has no external base dependencies. The stdio server uses the official `mcp` Python package. [Automation API reference](../../docs/api/README.md)

```powershell
python -m pip install -e ./sdk/python
# Include the MCP server:
python -m pip install -e './sdk/python[mcp]'
$env:IPHONEMIRROR_API_KEY = '<copy from Developer tools>'
$env:IPHONEMIRROR_API_URL = 'http://127.0.0.1:17890'
```

Enable Automation API in Developer tools and choose a device from its returned
list. USB/wireless touch control requires iOS/iPadOS 17.4+, unlock/trust,
Developer Mode, a matching DDI, device binding and successful service validation.
First-time DDI preparation can take minutes; the OS version alone is insufficient.

```python
from iphonemirror import Client

client = Client(timeout=420)  # first-time device preparation can mount/download DDI
print(client.devices())
phone = client.device('EXPLICIT_OPAQUE_ID_FROM_DEVICES')
phone.prepare()
phone.open_window()
print(phone.apps())
with phone:                       # acquire; release in finally, including on errors
    image = phone.screenshot()
    with open('phone.png', 'wb') as output:
        output.write(image.png)
    phone.tap_fraction(.5, .5)     # fractions of current screenshot; 1 maps to last pixel
    phone.launch_app('com.apple.Preferences')
```

Input uses the API's exclusive lease and geometry version. Renewals preserve the
same token. After expiry or revocation, call `phone.acquire()` on the same device
to request a new lease. Automatic renewal requires the existing token. No input or app
launch is retried after a timeout; its effect may already have occurred. Refresh
the screenshot and reacquire after a geometry change. There is no implicit first
device selection. URLs, proxies and redirects cannot send the API credential off
the local host.

Use `client.acquire_controls(device_ids, seconds=60)` to acquire several devices
in parallel. Each ID maps to a leased `Device` or its `MirrorError`. Call
`release()` on every returned device when its work finishes.
Use `result = phone.wait_for_text("Verify", timeout=10)` or the MCP tool
`wait_for_text(device_id, text, timeout=10)` with `screen.capture`. Check
`result["matched"]` before using the normalized center (`x`, `y`) and
`geometryVersion`. Only a unique match succeeds. A timeout returns the last
result and a change in geometry raises an error. Neither operation sends input.

Call `phone.screenshot_png()` for a single-request PNG when you only need the image.
Call `client.screenshots(device_ids)` to take screenshots of several active
sources concurrently. Each result is a `Screenshot` with geometry or a
`MirrorError`. The current API returns the PNG and its geometry in one request.
When clicking coordinates from that PNG, pass
`phone.tap(x, y, geometry_version=shot.geometry["version"])` to reject stale geometry.

Run `iphonemirror-mcp` or `python -m iphonemirror.mcp_server` as a **stdio** server
in your MCP client, passing those environment variables. Tools include explicit
device selection, acquire/release, PNG screenshot with geometry, tap/swipe,
keyboard/text, apps/launch and device management. MCP keeps the
same leases and validation as SDK calls. Release control before stopping or
changing capture. Use `Client(timeout=420)` for manual first-time preparation;
prepare the device in the desktop UI before starting automated MCP sessions.

Neither SDK nor MCP starts a network listener or connects directly to the phone.

The development MCP server registers 85 tools across device selection, capture, input, and device management. Device Hub methods in the SDK include
device_info, standby_state, capabilities, tunnel_info, list_apps (with include flags), app_icon,
processes, terminate, install_app, uninstall_app, profiles, install_profile,
remove_profile, settings, get_setting, set_setting, set_location, clear_location,
press_button, device_action, list_dir, read_file, download, export_crashes,
start_logs, poll_logs and stop_logs.
Use prepare(enable_control=True) and open_window() for explicit setup.

On a prepared CoreDevice connection, `phone.standby_state()` returns
`standByVisible` and `lockScreenVisible` when supported. Read again to get the
latest state. The bridge unsubscribes after 15 seconds without a read.
Neither visibility flag establishes that the user has authenticated.

Mutations require an explicitly acquired lease, for example:

    with phone:
        phone.set_setting('appearance', 'dark')
        phone.set_location(31.2, 121.5)
        phone.clear_location()
        phone.press_button('home')
        phone.install_app('MySignedApp.ipa')
        phone.install_profile('Development.mobileprovision')

The SDK streams uploads and renews the same lease token during long management
operations. Installation, removal and power operations are sent once, never retried.
Local SDK/MCP file paths choose client-side files; public HTTP actions never accept
an arbitrary server-side path. The shared action catalog is available through
client.actions(); phone.hub(operation, **arguments) invokes public actions.

phone.list_dir(path='', root='media') pages through files. phone.read_file reads
one bounded base64 chunk. phone.download('DCIM/file.mov', 'new-file.mov') downloads
to a new local file, detecting source changes. The default download limit is 1 GiB.
Pass `max_bytes` to set a different limit for a single file. Interrupting a download
with Ctrl+C removes the incomplete file so you can retry the same path.
phone.export_crashes('new-directory')
exports up to 5000 files / 1 GiB. Existing destinations are not silently replaced.
phone.start_logs() returns streamId; pass it to phone.poll_logs(stream_id, cursor)
and finish with phone.stop_logs(stream_id). Poll within 60 seconds to retain the
subscription; dropped messages are reported.

See [device-management capabilities and limits](../../docs/en/USER_GUIDE.md#device-management).
Offline protocol tests do not establish successful installation, removal, power
or location changes on a real phone; verify those actions separately on the intended device.

The experimental CoreDevice mirroring entry is available in the desktop app. The SDK and MCP continue to use the existing USB/AirPlay capture and recording APIs.

## Extended automation

Use the SDK and the bundled bridge from the same build. Check the running server's `/api/v1/openapi.json` for availability. The following example uses the selected `phone` from above. It reads the current screen, then performs a two-finger gesture if supported.

```python
state = phone.snapshot(include_image=False)
print(state["ocr"]["text"])
g = state["geometry"]
if state["device"]["capabilities"]["touchBatch"]:
    with phone:
        phone.pinch(g["width"]/2, g["height"]/2, min(g["width"], g["height"])/8,
                    scale=1.5, geometry_version=g["version"])
```

New coordinate-based methods use **capture pixels**. Existing MCP `tap` and `swipe` still use fractions. `long_press`, `double_tap`, `scroll`, `swipe_back`, `pinch`, `rotate` and `touch_path` accept durations in seconds where applicable. Use `touch_down`, `touch_move`, `touch_up` or `touch_batch` to track up to five fingers. A batch returns `touchIds` in action order.

Timed gestures renew the existing lease while the request is running. A failed renewal does not replay the gesture. For event subscriptions, `client.events(timeout=10)` sets a total wait of ten seconds, including heartbeats.

Use `phone.hotkey(["CMD", "C"])`, `key_down`, `key_up`, `shortcut("control_center")` and `release_all()` within a lease. MCP calls the shortcut tool `press_shortcut`. Use `close_app` or `restart_app` with a bundle ID. Read text with `read_clipboard()` or PNG bytes with `read_clipboard_image()`. Write with `write_clipboard(text)` or `write_clipboard_image(data)` inside a lease. MCP image writes take base64.

Use `ocr_full()`, `ocr_region(x, y, width, height)` and `orientation()` without a lease. `client.events()` streams capture transitions and `client.events(devices=True)` streams sampled device changes. Close the iterator after use. The MCP tool `wait_for_event` waits for one event. Call `start_capture()`, `stop_capture()`, `stop_control()`, `start_recording()` and `stop_recording()` outside a lease. Check `recording_status()` for pending desktop saves.

```python
with phone:
    phone.upload_file("local.txt", "report.txt")  # Create only
    prior = phone.stat_file("report.txt")
    phone.move_file("report.txt", "archive.txt", prior)
```

Use `shared_document_apps()`, `file_roots()`, `make_directory`, `set_file_time` and `delete_file` for other operations. For shared documents pass `root="documents", bundleId="com.example.app"` in Python, or `root="documents"` and `scope={"bundleId":"com.example.app"}` in MCP. See the [HTTP reference](../../docs/api/README.md#device-files) for permission and conflict rules.
