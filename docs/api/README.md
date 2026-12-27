# Local Automation API

This reference includes changes in the current development build. Check the OpenAPI document on your running app for the endpoints it exposes. [Stable and preview release notes](../en/RELEASE_NOTES.md)
[English documentation](../en/README.md) · [简体中文 API 说明](../zh-CN/AUTOMATION.md)

Click the version label on the About page **five times** to open **Developer tools**. In its **Automation API** section, enable the local API, choose a port (default 17890), click **Apply**, and copy the key. Closing Developer tools keeps the API running; exiting Mirract stops it. The API is disabled by default and listens only on `127.0.0.1`. The controls are no longer in the ordinary mirroring settings panel.

A port/key error leaves mirroring usable and appears in the API status. If saving settings fails, the listener stops and the UI reports the save failure.

Connect, trust and bind the device in Mirract first. Start mirroring and reverse control in the UI,
or use the explicit preparation endpoints below for an already configured device. Acquiring a control
lease only reserves an available input route; it does not install drivers, prepare DDI, change the
selected device, or start another transport. Use **Reclaim device control** to cancel API input and
return ownership to manual control. Exiting the app stops the API; closing to tray keeps it running.

- Documentation: `http://127.0.0.1:17890/api/docs` (works offline).
- OpenAPI 3.1: `http://127.0.0.1:17890/api/v1/openapi.json`.
- Examples: [Python](python-example.py), [curl / PowerShell](curl-example.md).

This repository includes a [Python SDK and stdio MCP server](../../sdk/python/README.md).
Both call this authenticated HTTP API; they do not connect directly to the phone or start another HTTP listener.

## StandBy and lock screen visibility

Send `POST /api/v1/devices/{id}/hub/standby_state` with `{}` and `device.read` permission on a prepared CoreDevice connection. The fields `standByVisible` and `lockScreenVisible` describe visible screens. Neither indicates authentication. The subscription expires after 15 seconds without a read.

## Authentication and permissions

Send `X-API-Key` on every device request. Keys are protected with Windows DPAPI for the current user; regenerating a key stops the host, revokes control and restarts with the new credential. Never put a key in a URL. Device data and errors are not cached by HTTP clients. CORS is not enabled and foreign Origin/Host values are rejected.

New configurations include `device.read`, `device.control`, `screen.capture`, `keyboard.input`, `clipboard.read`, `clipboard.write`, `files.write` and `files.delete`. Existing explicit permission lists stay unchanged. Restrict the key with `AutomationApi.Permissions`. Input requires `device.control`. Keyboard actions and shortcuts also require `keyboard.input`. Text input uses the phone pasteboard and requires `clipboard.write` too. Clipboard writes require both `clipboard.write` and `device.control`. Screenshots and clipboard reads require their respective scopes and no control lease.

Ordinary settings are saved in the existing `%LOCALAPPDATA%/iPhoneMirror/settings.json`. The key is in `automation-key.bin` as DPAPI ciphertext, not plaintext in settings. Logs use `[AutomationAPI]` and omit credentials, text and clipboard values.

## Device identity and capabilities

`GET /api/v1/devices` returns `{ "devices": [...] }`. Use the opaque `id` exactly as returned. It encodes the existing source identity; it is not the display name. USB and AirPlay sources of the same bound phone can have separate captures but share exclusive control through the existing binding profile. No new device manager or binding is created.

`GET /devices/{id}` returns details; `GET /devices/{id}/status` exposes `online`, `connection`, `capturing`, `control`, `capabilities`, and `geometry`. The `connection` field identifies the device source as `usb`, `network` (paired Wi-Fi), or `airplay`. Paths in this document that start with `/devices` are relative to `/api/v1`.

USB/wireless direct control requires iOS/iPadOS 17.4 or later, Developer Mode, a matching DDI and successful service validation. It can provide absolute touch, keys and clipboard/text when those services are ready. BLE provides the existing keyboard route through this API; the experimental absolute Bluetooth mouse in the preview UI does not extend the API touch capability. BLE does **not** promise absolute coordinate taps or arbitrary Unicode text/clipboard. A capture without reverse control can still provide screenshots. Missing metadata stays unknown. Aggregate video-app playback is not represented as a controllable phone.

Clipboard RPC requires a bridge advertising `iphoneMirror.clipboard.rpc.v1`. Older bridges remain compatible with their existing commands but report this API capability as unavailable. Ship the app and rebuilt bridge together.

## Capture session events

Send `GET /api/v1/events` with the `X-API-Key` header and `device.read` permission. No control lease is required. If your running OpenAPI document lacks this endpoint, use the device status endpoint instead.

Use the same `IPHONEMIRROR_API_KEY` environment variable as the SDK and run this command in PowerShell.

```powershell
curl.exe -N -H "X-API-Key: $env:IPHONEMIRROR_API_KEY" http://127.0.0.1:17890/api/v1/events
```

The response is a persistent `text/event-stream` (SSE). Each event has an integer ID, a name and a JSON data line. Timestamps are UTC.

| Event | Data |
|---|---|
| `capture.snapshot` | Sent first on every connection. Replace local state with `sessions`, an array of `deviceId`, `sessionId` and `startedAt` records. An empty array means no streams are active. The snapshot includes `timestamp`. |
| `capture.started` | `deviceId`, a new UUID `sessionId` and `timestamp` when the capture enters streaming. Check screenshot capability separately if the first frame is pending. |
| `capture.stopped` | The same IDs and a new `timestamp` when streaming ends, fails or the session is replaced. |

Match `deviceId` to the opaque ID from `GET /api/v1/devices`. Use `sessionId` to distinguish reconnects. Idle connections receive a comment every 15 seconds. At most eight subscriptions can run at once. Slow readers may be disconnected after 64 queued messages. Reconnect and reconcile the new snapshot by session ID. Past events are not replayed.

## Coordinates and gesture timing

`geometry.coordinateSpace` is **capturePixels**. Coordinates refer to the current native capture frame returned by the screenshot endpoint, with top-left origin, x rightwards and y downwards. Bounds are `0 <= x < width`, `0 <= y < height`. These are neither WPF preview coordinates nor iOS logical points nor a guessed device panel resolution. Preview window rotation, borders and DPI do not change this API space.

The rotation test build can remove verified black padding from a square mirroring canvas after the same session establishes a matching rectangular screen reference. The screenshot pixels and reported geometry change together; encoded canvas dimensions remain diagnostic data. Refresh geometry and reacquire control after such a change. This conservative pixel fallback is not an authoritative iOS aperture or direction source; see the [rotation investigation and test boundaries in Chinese](../diagnostics/original-quality-rotation-geometry-20261118.zh-CN.md).

The application maps capture pixels to touch coordinates using the current calibration. GET `/devices/{id}/orientation` with `device.read` returns the geometry, including `orientation` (portrait, landscape or unknown) and `orientationTurns` (native quarter turns from 0 to 3, or null when unavailable). Use the image coordinates directly. Applying rotation again would move the target.

Read geometry before input. Optionally include `geometryVersion` in the request. Resolution, session or calibration changes revoke the old geometry; refresh status and reacquire. A `202` response means dispatch through the existing transport, not confirmation that the iPhone UI performed the action. Never automatically retry input after timeout/disconnection.

Durations are **seconds**, `0.05..10` for long press, swipe and path. Tap uses the existing 40ms gesture. Paths have 2..256 points, evenly timed over the total duration and interpolated by the shared gesture executor. Nonfinite/out-of-bounds coordinates are rejected, not clamped.

## Device preparation and windows

`GET /app/status` requires `device.read` and returns `managementVersion`, `background`,
`mainWindowVisible`, `apiRunning`, and `independentWindowOpen`.

Before acquiring a lease, `POST /devices/{id}/prepare` with `{ "enableControl": false }`
starts or reuses background capture. Set `enableControl` to `true` to also request the existing
USB/wireless control startup; omitting the property defaults to `true`. This can prepare DDI and
requires the same trust, binding, Developer Mode and device confirmations as the UI. It cannot
automatically satisfy those requirements. The result reports `capturing`, `controlAvailable`,
`mainWindowVisible`, and `actionRequired`; HTTP 200 alone does not establish control readiness.
Allow enough client time for first-time DDI preparation, and refresh status after cancellation.

`POST /devices/{id}/window/open` has no body and opens or activates that device's independent
preview, creating its session if needed. It returns `opened` and `mainWindowVisible`.
Both operations require `device.control` and `screen.capture`, reject an active lease for the
same physical device, and serialize application management with `MANAGEMENT_BUSY` on conflict.
They do not switch the main window's selected device. After preparation, read fresh status/geometry
and then acquire control. Implementation: [HTTP routes](../../src/App/Automation/AutomationApiHost.cs)
and [application management](../../src/App/MainWindow.AutomationManagement.cs).

## Control sessions

1. `POST /devices/{id}/control/acquire` with `{ "durationSeconds": 30 }`.
2. Store `sessionToken` and `expiresAt`. Send the token as `X-Control-Session` on input, clipboard writes and release.
3. Renew by calling acquire with the same header. TTL is 5..300 seconds; HTTP keepalive does not renew it.
4. `POST /devices/{id}/control/release` in a `finally` block.

Manual held input/in-flight writes prevent acquisition. During an API lease, conflicting UI, mapping and shortcut device input is rejected through shared admission. Other devices have independent leases. Concurrent API input to a busy device gets 409 instead of an unbounded queue. Release/cancellation uses a separate path so it can cancel a long gesture.

### Interactive drag

Check `capabilities.touchMove` on the device. With `device.control`, send these requests sequentially under the same lease. Wait for each `202` response before sending the next point.

1. POST `input/touch-down` with `{"x":500,"y":800}` and save the returned `touchId`.
2. POST `input/touch-move` with `{"touchId":"returned-id","x":510,"y":500}` for each new absolute position in capture pixels. Each call moves the same contact once without lifting. You can include the leased `geometryVersion`.
3. POST `input/touch-up` with `{"touchId":"returned-id"}` to lift at the last position.

### Multiple fingers

Read `capabilities.maxTouchPoints` from device status. The limit is 5 on Universal HID, 1 on Indigo and 0 when absolute touch is unavailable. Each `touch-down` returns a separate ID. You can move or release any one of them with the single-contact endpoints above. Finish all contacts before taps, swipes, paths, key or text input.

When `capabilities.touchBatch` is true, send 1–5 changes per POST to `/api/v1/devices/{id}/input/touch-batch`. Here is a two-finger spread. Send each line as a separate JSON body with the same `X-API-Key` and `X-Control-Session`. Wait for HTTP 202 before sending the next line.

```jsonl
{"touches":[{"action":"down","x":300,"y":500},{"action":"down","x":500,"y":500}]}
{"touches":[{"action":"move","touchId":"A","x":250,"y":500},{"action":"move","touchId":"B","x":550,"y":500}]}
{"touches":[{"action":"up","touchId":"A"},{"action":"up","touchId":"B"}]}
```

The response is `{"status":"dispatched","touchIds":["A","B"]}`. Substitute the actual IDs from the first response. Each result corresponds to the action at the same index. A down allocates a new ID. Move and up echo the supplied ID. You can mix actions in one request and include `geometryVersion` alongside `touches`. The bridge sends simultaneous moves together. When replacing fingers it applies releases before new presses.

Each contact expires after 10 seconds without a successful move. Omitted contacts keep their position and deadline. Renew the lease separately. Expiry or release of the lease lifts all fingers on the original transport. On an uncertain write the service attempts to lift all contacts. Failed cleanup keeps ownership locked until recovery.

The service validates the whole request before dispatch. Invalid, expired or repeated IDs return 400. Out-of-bounds coordinates and unsupported batch input return 422. Exceeding the active contact limit returns 409. Batch calls use the general request budget. Individual `touch-up` and `control/release` retain a separate cleanup budget.

## Additional controls

The following paths are relative to `/api/v1/devices/{id}/`. Use POST with JSON and the active lease unless a different method is shown. All input actions return 202 on dispatch. Check actual UI effects separately.

| Input | Example body | Behavior |
|---|---|---|
| `input/key-down`, `input/key-up` | `{"key":"SHIFT"}` | Hold or release one key. `input/key` restores other held keys after its pulse. |
| `input/hotkey` | `{"keys":["CMD","C"]}` | Press 2–10 distinct keys together. Up to six non-modifiers plus CTRL, SHIFT, ALT and CMD. |
| `input/shortcut` | `{"shortcut":"control_center"}` | Phone actions include home, app_switcher, control_center, notification_center, dock (iPad), lock, siri, volume_up and volume_down. Check `capabilities.shortcuts`. |
| `input/release-all` | `{}` | Lift contacts and release keys without ending the lease. |
| `input/double-tap` | `{"x":300,"y":400}` | Two taps at one point. |
| `input/swipe-back` | `{}` | Drag inward from the left edge. The app may ignore this gesture. |
| `input/scroll` | `{"x":300,"y":600,"dy":-300}` | Move a finger by dx and/or dy, in pixels. |
| `input/pinch` | `{"x":400,"y":500,"radius":100,"scale":1.5}` | Two fingers start at x ± radius. Scale above 1 spreads them, 0 to 1 pinches inward. |
| `input/rotate` | `{"x":400,"y":500,"radius":100,"degrees":90}` | Positive degrees turn clockwise. Use up to one turn in either direction. |

Release contacts before sending new key presses. You can still use `key-up` while a finger is down. Release held keys before shortcuts or text. Pinch and rotate require `touchBatch` and validate the entire path before pressing. Optional `duration` is 0.05–10 seconds. Scroll and back default to 0.24 seconds, pinch and rotation to 0.35. Always release control in a finally block.

## Screens, apps and recording

Use the same device prefix. OCR requires `screen.capture` and a Windows OCR language. No lease is needed. All word boxes use original screenshot pixels, including results from a crop.

| Method and suffix | Request and result |
|---|---|
| POST `ocr/full` | Send `{}` to get `ocr.text`, `ocr.words[]` with text, x, y, width, height, and the frame geometry. |
| POST `ocr/region` | Send `{"x":0,"y":100,"width":500,"height":200}`. A crop can cut off words. |
| POST `snapshot` | Also requires `device.read`. `{}` returns device state, geometry, `imagePngBase64` and OCR from one frame. Set `includeImage` or `includeOcr` to false to omit that payload. |
| POST `apps/close`, `apps/restart` | Send `{"bundleId":"com.example.app"}` with `device.control` and a lease. These operations can lose unsaved work. Close reports signal-sent or not-running. Restart uses CoreDevice without enabling Metal HUD. |
| GET, PUT `clipboard/image` | With `capabilities.clipboardImage`, read PNG or 204 if empty. PUT a PNG or JPEG body with matching Content-Type, Content-Length and a lease. Maximum 2,800,000 bytes. The app may resize or recompress for iOS. |
| POST `capture/start`, `capture/stop`, `control/stop` | No body. Start capture alone, stop that device session, or disable reverse control. Use `prepare` to start both. Stopping capture also ends dependent outputs. |
| POST `recording/start`, `recording/stop` | No body. Uses desktop recording preferences. Save the pending recording in Mirract. No host path is accepted. |
| GET `recording/status` | `device.read` returns `recording` and `pendingSave`. |

Capture, recording and control start/stop operations require `device.control` and `screen.capture`. Release the control lease first. To record automated input, start recording, acquire control, perform the input, release control and then stop recording.

GET `/api/v1/events/devices` with `device.read` opens an SSE stream. It starts with `device.snapshot` containing `devices`, then reports `device.added`, `device.connected`, `device.disconnected`, `device.removed`, `control.changed`, `geometry.changed` and `capture.changed`. Removal carries `deviceId`. Other changes carry the device object. Four subscriptions are allowed. Sampling is once per second, so brief transitions may be missed. Use `/api/v1/events` for capture session transitions.

## Device files

POST under `/api/v1/devices/{id}/files/`. Paths are relative to the selected device root. For shared app documents include `"root":"documents"` and `"bundleId":"com.example.app"`. Read operations use `device.read`. Use `hub/list_dir` and `hub/read_file` for listing and chunked reads.

| Suffix | Body |
|---|---|
| `apps`, `roots` | `{}` lists sharing apps or discovers roots. For roots follow `nextOffset` with `{"offset":4,"limit":4}` using the returned offset. |
| `stat` | `{"root":"media","path":"Reports/a.txt"}`. Keep the result for conditional changes. |
| `mkdir` | `{"path":"Reports"}` under an existing parent. |
| `write` | Stream `application/octet-stream` with Content-Length up to 512 MiB. Put base64-encoded UTF-8 JSON such as `{"path":"Reports/a.txt"}` in `X-File-Metadata`. Omit `expected` to create only. |
| `move` | Supply `path`, `destination` and `expected`. Destination must be new and in the same root. |
| `set-time` | Supply `path`, `modifiedNs` (Unix nanoseconds) and `expected`. |
| `delete` | Supply `path` and `expected`. Removes one regular file or empty directory. |

Writes require an active control lease, `device.control` and `files.write`. Deletion requires the lease, `device.control` and `files.delete`. For overwrite, move, time changes or deletion, pass the entire latest stat result as `expected`. Refresh it after any change. Writable roots are media, documents and container where iOS permits. The server chooses its own temporary upload file. Never send a Windows source path.

## Core endpoints

| Method | Path | Body / result |
|---|---|---|
| GET | `/events` | SSE snapshot and capture session transitions |
| GET | `/app/status` | Application management status |
| GET | `/devices` | `{devices:[...]}` |
| GET | `/devices/{id}` | Device details |
| GET | `/devices/{id}/status` | Status, capabilities, geometry, lease summary |
| POST | `/devices/{id}/prepare` | `{enableControl:false}` → capture/control readiness and action required |
| POST | `/devices/{id}/window/open` | No body → independent window status |
| POST | `/devices/{id}/control/acquire` | `{durationSeconds:30}` → session token, expiry, and leased geometry |
| POST | `/devices/{id}/control/release` | No body → 204 |
| POST | `/devices/{id}/input/tap` | `{x:500,y:800}` |
| POST | `/devices/{id}/input/long-press` | `{x:500,y:800,duration:1.5}` |
| POST | `/devices/{id}/input/touch-down` | `{x:500,y:800}` → touchId |
| POST | `/devices/{id}/input/touch-move` | `{touchId:"...",x:510,y:500}` → 202 dispatched |
| POST | `/devices/{id}/input/touch-up` | `{touchId:"..."}` |
| POST | `/devices/{id}/input/touch-batch` | [1–5 changes](#multiple-fingers) → `{status:"dispatched",touchIds:[...]}` |
| POST | `/devices/{id}/input/swipe` | `{x1:500,y1:800,x2:500,y2:200,duration:0.5}` |
| POST | `/devices/{id}/input/touch-path` | `{points:[{x:500,y:800},{x:510,y:500}],duration:0.8}` |
| POST | `/devices/{id}/input/key` | `{key:"ENTER"}` |
| POST | `/devices/{id}/input/text` | `{text:"Hello"}`; uses existing paste operation |
| GET | `/devices/{id}/clipboard` | `{text:"..."}` directly from phone |
| PUT | `/devices/{id}/clipboard` | `{text:"..."}`; pure write, no Command+V → 204 |
| POST | `/devices/{id}/ocr` | `{"text":"Verify"}` (1–100 characters). Requires `screen.capture`. Returns `matched`, `geometryVersion` and normalized center `x`, `y` for a unique match in one frame. Sends no input. |
| GET | `/devices/{id}/screenshot` | `image/png` from existing native capture |

Table bodies use abbreviated notation; transmitted JSON needs quoted keys. Keys include A–Z, 0–9, ENTER, ESCAPE, TAB, SPACE, BACKSPACE, DELETE, INSERT, arrows, HOME, END, PAGEUP, PAGEDOWN, SHIFT, CTRL, ALT and the existing F3–F12 mapping. This API is independent of Windows keyboard layout; Unicode text uses the existing pasteboard path.

On a real iPhone, `input/text` may open an iOS **Allow Paste** prompt (the source may be named `dtpasteboardd`). Handle that prompt on the phone and verify the destination field before continuing. A `202` response can arrive while the prompt is still open. Do not send follow-up keys or restore/change the phone clipboard until the paste finishes; changing the clipboard while permission is pending can cancel the insertion. Clipboard tests should keep the original text in memory and restore it only if the clipboard still contains the test value, so they do not overwrite a later user copy or background synchronization.

Screenshots require an already active capture and a decoded frame. Concurrent callers for the same source share pending work, including target resolution, GPU readback and PNG encoding. Two encoder slots process a queue of at most 32 sources; a source waits at most two seconds for a slot before returning 429 with `Retry-After`. An individual request can be cancelled without cancelling its peers. When all callers leave, queued work is cancelled; work already executing retains its encoder slot until it finishes. Screenshot operations have a ten-second deadline and return 503 if readback/encoding cannot finish in time. Capture restarts invalidate the old result. No completed-frame cache, WPF window or desktop screenshot is used. Device clipboard reads do not synthesize Command+C or overwrite the Windows clipboard. Empty text is a valid clipboard value.

If an existing capture temporarily has no decoded frame, the same coalesced task waits up to 500 ms for a new frame and refreshes its dimensions. Encoder slots become available to other devices between attempts. Persistent missing frames or a stopped capture return 503. This does not start or restart capture, and never serves a cached PNG.

The API uses fast lossless PNG compression at the original capture resolution. This reduces encoding work and avoids intermediate full-size bitmap copies; PNG files can be larger than screenshots saved through the UI. The HTTP content type and decoded pixels are unchanged.

The PNG response includes `X-Screenshot-Geometry-Version`. Read the width and height from the PNG IHDR and send the header value as `geometryVersion` for input based on that image. This avoids extra status requests between screenshot and input. The server rejects stale geometry before dispatching input. Use the same source ID for acquisition, renewal and input, including when a physical device has both wired and AirPlay sources.

## Limits and errors

Defaults are 60 authenticated general requests/s (burst 120), 30 screenshot requests/s (burst 30), two simultaneous encoders, 64 KiB UTF-8 text, 128 KiB JSON, and 64 HTTP connections. At most 32 screenshot requests can await or transmit a response simultaneously, including requests sharing the same encode. Screenshots have their own budget, leaving the general budget available for input and status. Release has a separate limited allowance. Change the screenshot rate from 1 to 30 per second in **Developer tools → Automation API** and click **Apply**. Applications sharing a key share these budgets. Actual screenshot throughput also depends on frame availability and encoding time. The input queue is fail-fast and path expansion follows the existing point, duration and transport limits.

Errors use `{ "error": { "code": "...", "message": "..." }, "requestId": "..." }`:

| HTTP | Codes |
|---|---|
| 400 | INVALID_REQUEST |
| 401 / 403 | UNAUTHORIZED / FORBIDDEN |
| 404 | DEVICE_NOT_FOUND |
| 409 | CONTROL_LOCKED, CONTROL_NOT_AVAILABLE, GEOMETRY_CHANGED, MANAGEMENT_BUSY, DEVICE_NOT_READY |
| 422 | CAPABILITY_NOT_SUPPORTED, INVALID_COORDINATE, INVALID_DURATION |
| 429 | RATE_LIMITED; Retry-After header |
| 500 | INTERNAL_ERROR / INPUT_FAILED |
| 501 | UNSUPPORTED_RUNTIME (host without application management) |
| 503 | DEVICE_NOT_CONNECTED, CONTROL_NOT_AVAILABLE, CLIPBOARD_UNAVAILABLE, SCREENSHOT_UNAVAILABLE |

Future event/frame WebSockets will reuse device identity, ownership, authentication and frame services. No WebSocket stream or script execution endpoint is exposed in v1.

The v1.8.5 API includes `/devices/{id}/apps`, `/devices/{id}/apps/launch`, and the shared device-management actions. App launch and other mutations require the existing exclusive control lease. Experimental CoreDevice mirroring uses the desktop app’s local bridge and is not a public API capture-start endpoint. See [Device Hub](../en/USER_GUIDE.md#device-management) and the [Python SDK / stdio MCP](../../sdk/python/README.md).

## Validation and publishing

The expanded Device Hub publishes GET /api/v1/hub/actions and
POST /api/v1/devices/{id}/hub/{action}. Reads require device.read; mutations require
device.control and the current lease. Recording uses the separate management endpoints above.

To restart an installed app with the Metal performance HUD, send
`POST /api/v1/devices/{id}/hub/restart_with_metal_hud` with `{"bundleId":"com.example.game"}`
and the current `X-Control-Session` header. The bridge closes the selected app and
starts it with `MTL_HUD_ENABLED=1`. A successful result confirms the launch request.
Check the device or mirrored picture to confirm the HUD is visible.

Upload IPA/profile bytes to /api/v1/devices/{id}/apps/install or /profiles/install
using application/octet-stream, Content-Length and X-File-Name.
Host paths are never accepted by public actions. Renew the lease during long installs;
the SDK handles streaming and renewal. See [device-management capabilities and limits](../en/USER_GUIDE.md#device-management).

Run `App.Runtime.Tests --automation-api`, Python `automation_clipboard_test.py`, the existing keyboard/router/mapping/clipboard/touch suites and localization verification. Real USB/wireless/BLE and multi-device coordinate effects still need device testing; simulation is not proof of an iPhone action.

Kestrel is supplied by `Microsoft.AspNetCore.App`. Both self-contained publish variants must ship its runtime, with no IIS/Hosting Bundle installation. The installer needs no API firewall rule. Local docs/OpenAPI are in the app assembly. Rebuild the repository bridge recipe so the packaged executable advertises the new clipboard capability; keep its runtime manifest/payload together. Packaging checks include ASP.NET assemblies for the multi-file variant.
