"""stdio MCP: every device tool takes an opaque id; no default-device guessing."""
from __future__ import annotations

import atexit
import base64
from contextlib import closing
import json
import threading
from .client import Client, MirrorError


def create_server(client=None):
    from mcp.server.fastmcp import FastMCP
    from mcp.server.fastmcp.utilities.types import Image
    from mcp.types import TextContent

    client = client or Client()
    server = FastMCP("Mirract")
    devices = {}
    lock = threading.RLock()

    def selected(device_id):
        with lock:
            if device_id not in devices:
                devices[device_id] = client.device(device_id)
            return devices[device_id]

    @server.tool()
    def list_devices() -> list[dict]:
        """List devices and capabilities. Choose an explicit id for later calls."""
        return client.devices()

    @server.tool()
    def acquire_control(device_id: str, seconds: int = 30) -> dict:
        """Reserve an already enabled device. Renewed on input; release when finished."""
        d = selected(device_id).acquire(seconds)
        return {"deviceId": d.id, "status": "acquired", "geometry": d.control_geometry}

    @server.tool()
    def release_control(device_id: str) -> dict:
        """Release this client's lease and held contacts."""
        selected(device_id).release()
        return {"status": "released"}

    @server.tool()
    def wait_for_text(device_id: str, text: str, timeout: float = 10) -> dict:
        """Find one unique OCR phrase on a mirrored device. Returns normalized x/y and geometryVersion without tapping."""
        return selected(device_id).wait_for_text(text, timeout)

    @server.tool()
    def screenshot(device_id: str) -> list:
        """Current native PNG plus geometry. Coordinates exclude preview borders and DPI."""
        shot = selected(device_id).screenshot()
        return [Image(data=shot.png, format="png").to_image_content(),
                TextContent(type="text", text=__import__("json").dumps(shot.geometry))]

    @server.tool()
    def tap(device_id: str, x: float, y: float, geometry_version: str | None = None) -> dict:
        """Tap using 0..1 screenshot fractions. Pass the screenshot's version to reject a stale frame."""
        return selected(device_id).tap_fraction(x, y, geometry_version=geometry_version)

    @server.tool()
    def swipe(device_id: str, x1: float, y1: float, x2: float, y2: float, duration: float = .3) -> dict:
        """Swipe between 0..1 screenshot fractions; duration is seconds."""
        return selected(device_id).swipe_fraction(x1, y1, x2, y2, duration)

    @server.tool()
    def press_key(device_id: str, key: str) -> dict:
        """Send a documented API key such as ENTER or ESCAPE."""
        return selected(device_id).key(key)

    @server.tool()
    def type_text(device_id: str, text: str) -> dict:
        """Paste text into the phone. Changes its clipboard; requires text capability."""
        return selected(device_id).text(text)

    @server.tool()
    def list_apps(device_id: str, include_hidden: bool = False, include_internal: bool = False, include_clips: bool = False) -> dict:
        """List installed apps via an already ready CoreDevice bridge."""
        return selected(device_id).list_apps(include_hidden, include_internal, include_clips)

    @server.tool()
    def launch_app(device_id: str, bundle_id: str) -> dict:
        """Launch a specific app without killing its existing process; requires control."""
        return selected(device_id).launch_app(bundle_id)

    @server.tool(annotations={"readOnlyHint": True})
    def device_info(device_id: str) -> dict:
        """Read hardware, battery and disk details; unavailable domains are explicit."""
        return selected(device_id).device_info()

    @server.tool(annotations={"readOnlyHint": True})
    def standby_state(device_id: str) -> dict:
        """Read StandBy and lock screen visibility on a supported CoreDevice connection. Visibility does not prove authentication."""
        return selected(device_id).standby_state()

    @server.tool(annotations={"readOnlyHint": True})
    def hub_capabilities(device_id: str) -> dict:
        """Inspect supported actions, advertised services, settings and file limits."""
        return selected(device_id).capabilities()

    @server.tool()
    def prepare_device(device_id: str, enable_control: bool = True) -> dict:
        """Explicitly prepare capture/control, including DDI when required."""
        return selected(device_id).prepare(enable_control)

    @server.tool()
    def open_device_window(device_id: str) -> dict:
        """Open this device's existing projection window."""
        return selected(device_id).open_window()

    @server.tool(annotations={"readOnlyHint": True})
    def app_icon(device_id: str, bundle_id: str) -> list:
        """Read an installed app's PNG icon."""
        import base64
        icon = selected(device_id).app_icon(bundle_id)
        return [Image(data=base64.b64decode(icon["data"], validate=True), format="png").to_image_content()]

    @server.tool(annotations={"readOnlyHint": True})
    def list_processes(device_id: str) -> dict:
        """List running process tokens and identifiers."""
        return selected(device_id).processes()

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def terminate_process(device_id: str, pid: int, signal: int = 15) -> dict:
        """Send SIGTERM (15) or SIGKILL (9) once; requires control."""
        return selected(device_id).terminate(pid, signal)

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def install_app(device_id: str, path: str) -> dict:
        """Upload an explicit local IPA (up to 512 MiB) and install it; requires control."""
        return selected(device_id).install_app(path)

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def uninstall_app(device_id: str, bundle_id: str) -> dict:
        """Remove an installed app and its data; requires control."""
        return selected(device_id).uninstall_app(bundle_id)

    @server.tool(annotations={"readOnlyHint": True})
    def list_profiles(device_id: str, kind: str = "all") -> dict:
        """List provisioning/configuration profiles without exposing private payloads."""
        return selected(device_id).profiles(kind)

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def install_profile(device_id: str, path: str) -> dict:
        """Upload a local mobileprovision/mobileconfig; configuration installation may prompt on the phone."""
        return selected(device_id).install_profile(path)

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def remove_profile(device_id: str, kind: str, identifier: str) -> dict:
        """Remove a specified provisioning/configuration profile; requires control."""
        return selected(device_id).remove_profile(kind, identifier)

    @server.tool(annotations={"readOnlyHint": True})
    def list_device_files(device_id: str, path: str = "", root: str = "media", offset: int = 0, limit: int = 200, scope: dict | None = None) -> dict:
        """Page through the media or crashes file service. Paths are relative; links cannot be traversed."""
        return selected(device_id).list_dir(path, root, offset, limit, **(scope or {}))

    @server.tool(annotations={"readOnlyHint": True})
    def read_device_file(device_id: str, path: str, root: str = "media", offset: int = 0, length: int = 196608, scope: dict | None = None) -> dict:
        """Read one bounded base64 chunk without writing a host file."""
        return selected(device_id).read_file(path, root, offset, length, **(scope or {}))

    @server.tool()
    def download_device_file(device_id: str, path: str, destination: str, root: str = "media", scope: dict | None = None) -> dict:
        """Export a device file to an explicit local destination; never replaces existing files."""
        return selected(device_id).download(path, destination, root, **(scope or {}))

    @server.tool()
    def export_crash_reports(device_id: str, destination: str) -> dict:
        """Export crash, spin and log reports into a new local directory (5000 files / 1 GiB maximum)."""
        return selected(device_id).export_crashes(destination)

    @server.tool(annotations={"readOnlyHint": True})
    def start_syslog(device_id: str) -> dict:
        """Start a bounded log subscription; poll within 60 seconds and stop when finished."""
        return selected(device_id).start_logs()

    @server.tool(annotations={"readOnlyHint": True})
    def poll_syslog(device_id: str, stream_id: str, cursor: int = 0, limit: int = 200) -> dict:
        """Read logs since a cursor; dropped messages and disconnects are reported."""
        return selected(device_id).poll_logs(stream_id, cursor, limit)

    @server.tool(annotations={"readOnlyHint": True})
    def stop_syslog(device_id: str, stream_id: str) -> dict:
        """Close this log subscription."""
        return selected(device_id).stop_logs(stream_id)

    @server.tool(annotations={"readOnlyHint": True})
    def get_phone_settings(device_id: str) -> dict:
        """Read appearance/accessibility settings; unsupported actions are explicit."""
        return selected(device_id).settings()

    @server.tool()
    def set_phone_setting(device_id: str, key: str, value: bool | float | str) -> dict:
        """Apply an allowlisted phone setting once; inspect capabilities for keys and text sizes."""
        return selected(device_id).set_setting(key, value)

    @server.tool()
    def set_simulated_location(device_id: str, latitude: float, longitude: float) -> dict:
        """Set simulated device location; requires control. Clear it after use."""
        return selected(device_id).set_location(latitude, longitude)

    @server.tool()
    def clear_simulated_location(device_id: str) -> dict:
        """Restore the phone's actual location; requires control."""
        return selected(device_id).clear_location()

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def device_power(device_id: str, action: str) -> dict:
        """Request restart, shutdown or sleep once; requires control."""
        return selected(device_id).device_action(action)

    @server.tool(annotations={"idempotentHint": False})
    def press_phone_button(device_id: str, button: str) -> dict:
        """Press home, app_switcher, lock, volume_up or volume_down once; requires control."""
        return selected(device_id).press_button(button)

    @server.tool(annotations={"readOnlyHint": True})
    def tunnel_info(device_id: str) -> dict:
        """Inspect the selected bridge's existing tunnel without discovering another device."""
        return selected(device_id).tunnel_info()

    @server.tool()
    def long_press(device_id: str, x: float, y: float, duration: float = .6, geometry_version: str | None = None) -> dict:
        """Hold at capture pixels for duration seconds."""
        return selected(device_id).long_press(x=x, y=y, duration=duration, geometry_version=geometry_version)

    @server.tool()
    def double_tap(device_id: str, x: float, y: float, geometry_version: str | None = None) -> dict:
        """Tap twice at capture pixels."""
        return selected(device_id).double_tap(x=x, y=y, geometry_version=geometry_version)

    @server.tool()
    def touch_down(device_id: str, x: float, y: float, geometry_version: str | None = None) -> dict:
        """Hold at capture pixels and return an independent touchId."""
        return selected(device_id).touch_down(x=x, y=y, geometry_version=geometry_version)

    @server.tool()
    def touch_move(device_id: str, touch_id: str, x: float, y: float, geometry_version: str | None = None) -> dict:
        """Move one held finger to absolute capture pixels."""
        return selected(device_id).touch_move(touch_id=touch_id, x=x, y=y, geometry_version=geometry_version)

    @server.tool()
    def touch_path(device_id: str, points: list[dict], duration: float = .4, geometry_version: str | None = None) -> dict:
        """Trace 2 to 256 pixel points with x and y."""
        return selected(device_id).touch_path(points=points, duration=duration, geometry_version=geometry_version)

    @server.tool()
    def touch_batch(device_id: str, touches: list[dict], geometry_version: str | None = None) -> dict:
        """Send 1 to 5 changes. Use action down with x,y, move with touchId,x,y or up with touchId. Pixel coordinates. Returns IDs in request order."""
        return selected(device_id).touch_batch(touches=touches, geometry_version=geometry_version)

    @server.tool()
    def scroll(device_id: str, x: float, y: float, dx: float = 0, dy: float = 0, duration: float = .24, geometry_version: str | None = None) -> dict:
        """Move a finger by dx,dy pixels from x,y."""
        return selected(device_id).scroll(x=x, y=y, dx=dx, dy=dy, duration=duration, geometry_version=geometry_version)

    @server.tool()
    def pinch(device_id: str, x: float, y: float, radius: float, scale: float, duration: float = .35, geometry_version: str | None = None) -> dict:
        """Pinch around x,y in pixels. Scale above one spreads fingers."""
        return selected(device_id).pinch(x=x, y=y, radius=radius, scale=scale, duration=duration, geometry_version=geometry_version)

    @server.tool()
    def rotate(device_id: str, x: float, y: float, radius: float, degrees: float, duration: float = .35, geometry_version: str | None = None) -> dict:
        """Rotate two fingers clockwise in degrees. Center and radius use pixels."""
        return selected(device_id).rotate(x=x, y=y, radius=radius, degrees=degrees, duration=duration, geometry_version=geometry_version)

    @server.tool()
    def touch_up(device_id: str, touch_id: str) -> dict:
        """Release one finger at its last position."""
        return selected(device_id).touch_up(touch_id=touch_id)

    @server.tool()
    def key_down(device_id: str, key: str) -> dict:
        """Hold a key until key_up, release_all or lease end."""
        return selected(device_id).key_down(key=key)

    @server.tool()
    def key_up(device_id: str, key: str) -> dict:
        """Release one held key."""
        return selected(device_id).key_up(key=key)

    @server.tool()
    def hotkey(device_id: str, keys: list[str]) -> dict:
        """Press a chord such as CMD and C together."""
        return selected(device_id).hotkey(keys=keys)

    @server.tool()
    def release_all(device_id: str) -> dict:
        """Lift all fingers and release held keys while retaining the lease."""
        return selected(device_id).release_all()

    @server.tool()
    def swipe_back(device_id: str, duration: float = .24) -> dict:
        """Swipe from the left edge to navigate back."""
        return selected(device_id).swipe_back(duration=duration)

    @server.tool()
    def press_shortcut(device_id: str, shortcut: str) -> dict:
        """Send home, app_switcher, control_center, notification_center, dock, lock, siri, volume_up or volume_down."""
        return selected(device_id).shortcut(shortcut=shortcut)

    @server.tool(annotations={"readOnlyHint": True})
    def get_device_status(device_id: str) -> dict:
        """Read control status, capabilities and capture geometry."""
        return selected(device_id).status()

    @server.tool(annotations={"readOnlyHint": True})
    def get_orientation(device_id: str) -> dict:
        """Read capture orientation and optional native quarter turns."""
        return selected(device_id).orientation()

    @server.tool(annotations={"readOnlyHint": True})
    def ocr_full(device_id: str) -> dict:
        """Recognize the whole screenshot and return text and pixel bounds."""
        return selected(device_id).ocr_full()

    @server.tool(annotations={"readOnlyHint": True})
    def ocr_region(device_id: str, x: int, y: int, width: int, height: int) -> dict:
        """Recognize a rectangle in capture pixels. Word bounds use the full frame."""
        return selected(device_id).ocr_region(x=x, y=y, width=width, height=height)

    @server.tool(annotations={"readOnlyHint": True})
    def get_device_setting(device_id: str, key: str) -> dict:
        """Read one phone setting."""
        return selected(device_id).get_setting(key=key)

    @server.tool(annotations={"readOnlyHint": True})
    def get_device_settings_capabilities(device_id: str) -> dict:
        """List advertised settings and write support."""
        return selected(device_id).settings_probe()

    @server.tool(annotations={"readOnlyHint": True})
    def recording_status(device_id: str) -> dict:
        """Check active and pending recordings."""
        return selected(device_id).recording_status()

    @server.tool(annotations={"readOnlyHint": True})
    def file_roots(device_id: str, offset: int = 0, limit: int = 4) -> dict:
        """Discover available device file roots, up to four probes per page."""
        return selected(device_id).file_roots(offset=offset, limit=limit)

    @server.tool(annotations={"readOnlyHint": True})
    def shared_document_apps(device_id: str) -> dict:
        """List apps with file sharing enabled."""
        return selected(device_id).shared_document_apps()

    @server.tool(annotations={"readOnlyHint": True})
    def stat_file(device_id: str, path: str, root: str = "media", scope: dict | None = None) -> dict:
        """Read file metadata. For documents pass bundleId in scope."""
        return selected(device_id).stat_file(path, root, **(scope or {}))

    @server.tool(annotations={"readOnlyHint": True})
    def get_app_status() -> dict:
        """Read the local app management state."""
        return client.app_status()

    @server.tool(annotations={"readOnlyHint": True})
    def list_device_hub_actions() -> dict:
        """List public device actions and timeouts."""
        return client.actions()

    @server.tool(annotations={"readOnlyHint": True})
    def wait_for_event(devices: bool = True, initial: bool = False, timeout: int = 10) -> dict:
        """Subscribe to capture or device SSE. Return the next change after the snapshot, or the snapshot if initial is true."""
        if not 1 <= timeout <= 60:
            raise ValueError("timeout must be 1..60 seconds")
        with closing(client.events(devices=devices, timeout=timeout)) as stream:
            first = next(stream, None)
            return (first if initial else next(stream, None)) or {"timedOut": True}

    @server.tool(annotations={"readOnlyHint": True})
    def snapshot(device_id: str, include_image: bool = True, include_ocr: bool = True) -> list:
        """Read device state, optional PNG and OCR from one frame. OCR boxes use pixels."""
        data = selected(device_id).snapshot(include_image, include_ocr)
        encoded = data.pop("imagePngBase64", None)
        result = [TextContent(type="text", text=json.dumps(data, ensure_ascii=False))]
        if encoded:
            result.append(Image(data=base64.b64decode(encoded, validate=True), format="png").to_image_content())
        return result

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def close_app(device_id: str, bundle_id: str) -> dict:
        """Close app by bundle ID. May discard unsaved work."""
        return selected(device_id).close_app(bundle_id=bundle_id)

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def restart_app(device_id: str, bundle_id: str) -> dict:
        """Restart app by bundle ID. May discard unsaved work."""
        return selected(device_id).restart_app(bundle_id=bundle_id)

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def restart_with_metal_hud(device_id: str, bundle_id: str) -> dict:
        """Restart with Metal HUD by bundle ID. May discard unsaved work."""
        return selected(device_id).restart_with_metal_hud(bundle_id=bundle_id)

    @server.tool()
    def start_capture(device_id: str) -> dict:
        """Start capture only. Release control before calling."""
        return selected(device_id).start_capture()

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def stop_capture(device_id: str) -> dict:
        """Stop this capture session. Release control before calling."""
        return selected(device_id).stop_capture()

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def stop_control(device_id: str) -> dict:
        """Disable reverse control. Release control before calling."""
        return selected(device_id).stop_control()

    @server.tool()
    def start_recording(device_id: str) -> dict:
        """Start recording using desktop recording preferences. Release control before calling."""
        return selected(device_id).start_recording()

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def stop_recording(device_id: str) -> dict:
        """Stop recording and leave it pending save in the desktop app. Release control before calling."""
        return selected(device_id).stop_recording()

    @server.tool(annotations={"readOnlyHint": True})
    def read_clipboard(device_id: str) -> dict:
        """Read text from the device clipboard."""
        return {"text": selected(device_id).read_clipboard()}

    @server.tool()
    def write_clipboard(device_id: str, text: str) -> dict:
        """Replace device clipboard text without pasting."""
        selected(device_id).write_clipboard(text)
        return {"status": "written"}

    @server.tool(annotations={"readOnlyHint": True})
    def read_clipboard_image(device_id: str) -> list:
        """Read a PNG from the device clipboard if present."""
        png = selected(device_id).read_clipboard_image()
        return [Image(data=png, format="png").to_image_content()] if png else [TextContent(type="text", text="No clipboard image.")]

    @server.tool()
    def write_clipboard_image(device_id: str, image_base64: str) -> dict:
        """Replace the device clipboard with a base64 PNG or JPEG without pasting."""
        selected(device_id).write_clipboard_image(base64.b64decode(image_base64, validate=True))
        return {"status": "written"}

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def upload_file(device_id: str, source: str, path: str, expected: dict | None = None, root: str = "media", scope: dict | None = None) -> dict:
        """Upload an explicit local file. Omit expected for create-only or supply stat_file metadata for replacement. For documents pass bundleId in scope."""
        return selected(device_id).upload_file(source=source, path=path, expected=expected, root=root, **(scope or {}))

    @server.tool()
    def make_directory(device_id: str, path: str, root: str = "media", scope: dict | None = None) -> dict:
        """Create a device directory under an existing parent. For documents pass bundleId in scope."""
        return selected(device_id).make_directory(path=path, root=root, **(scope or {}))

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def move_file(device_id: str, path: str, destination: str, expected: dict, root: str = "media", scope: dict | None = None) -> dict:
        """Move to a new path. Pass the current stat_file result. For documents pass bundleId in scope."""
        return selected(device_id).move_file(path=path, destination=destination, expected=expected, root=root, **(scope or {}))

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def delete_file(device_id: str, path: str, expected: dict, root: str = "media", scope: dict | None = None) -> dict:
        """Delete one regular file or empty directory. Pass the current stat_file result. For documents pass bundleId in scope."""
        return selected(device_id).delete_file(path=path, expected=expected, root=root, **(scope or {}))

    @server.tool(annotations={"destructiveHint": True, "idempotentHint": False})
    def set_file_time(device_id: str, path: str, modified_ns: int, expected: dict, root: str = "media", scope: dict | None = None) -> dict:
        """Set modification time in Unix nanoseconds using current stat_file metadata. For documents pass bundleId in scope."""
        return selected(device_id).set_file_time(path=path, modified_ns=modified_ns, expected=expected, root=root, **(scope or {}))

    def close():
        for device in list(devices.values()):
            try:
                device.release()
            except MirrorError:
                pass
    atexit.register(close)
    return server


def main():
    create_server().run(transport="stdio")


if __name__ == "__main__":
    main()
