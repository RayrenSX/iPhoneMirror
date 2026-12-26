from __future__ import annotations

import json
import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, nullcontext
import http.client
import math
import os
from pathlib import Path
import threading
import time
from dataclasses import dataclass
from typing import Any, Callable, Iterable, TypeVar
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlsplit
from urllib.request import Request, build_opener, ProxyHandler, HTTPRedirectHandler


_Result = TypeVar("_Result")


class MirrorError(RuntimeError):
    def __init__(self, code: str, message: str, status: int = 0):
        super().__init__(f"{code}: {message}")
        self.code, self.status = code, status


class _NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise MirrorError("INVALID_RESPONSE", "The local API must not redirect.", code)


@dataclass(frozen=True)
class Screenshot:
    png: bytes
    geometry: dict[str, Any]


class Client:
    """No implicit device selection, transport startup, or input retry.

    Credentials default to IPHONEMIRROR_API_KEY and IPHONEMIRROR_API_URL.
    Only the loopback HTTP listener is accepted; proxies and redirects are disabled.
    """

    def __init__(self, key: str | None = None, address: str | None = None, timeout: float = 30):
        self.key = key or os.environ.get("IPHONEMIRROR_API_KEY", "")
        self.address = (address or os.environ.get("IPHONEMIRROR_API_URL", "http://127.0.0.1:17890")).rstrip("/")
        url = urlsplit(self.address)
        if (url.scheme != "http" or url.hostname not in ("127.0.0.1", "localhost") or
                url.username or url.password or url.path or url.query or url.fragment or not url.port):
            raise ValueError("Use http://127.0.0.1:PORT for the local API.")
        if len(self.key) != 64 or any(c not in "0123456789abcdefABCDEF" for c in self.key):
            raise ValueError("Set IPHONEMIRROR_API_KEY to the key copied from Developer tools.")
        if not math.isfinite(timeout) or timeout <= 0:
            raise ValueError("timeout must be positive and finite")
        self.timeout = timeout
        self._http = build_opener(ProxyHandler({}), _NoRedirect())
        self._screenshot_has_geometry: bool | None = None

    def request(self, method: str, path: str, body=None, *, session=None, binary=False, timeout=None,
                screenshot_geometry=False, content_type=None):
        if not path.startswith("/") or ".." in path.split("/") or "?" in path or "#" in path:
            raise ValueError("Invalid API path")
        headers = {"X-API-Key": self.key, "Accept": "image/png" if binary else "application/json"}
        if session:
            headers["X-Control-Session"] = session
        data = None
        if body is not None:
            headers["Content-Type"] = content_type or "application/json"
            data = body if content_type else json.dumps(body, ensure_ascii=False, allow_nan=False).encode("utf-8")
        req = Request(self.address + "/api/v1" + path, data=data, headers=headers, method=method)
        try:
            with self._http.open(req, timeout=timeout or self.timeout) as response:
                if response.status == 204:
                    return None
                limit = 96 * 1024 * 1024 if path.endswith("/snapshot") else (64 if binary else 4) * 1024 * 1024
                content = response.read(limit + 1)
                if len(content) > limit:
                    raise MirrorError("INVALID_RESPONSE", "API response exceeds the client limit.")
                if binary:
                    if response.headers.get_content_type() != "image/png" or not content.startswith(b"\x89PNG\r\n\x1a\n"):
                        raise MirrorError("INVALID_RESPONSE", "Expected a PNG screenshot.")
                    if screenshot_geometry:
                        version = response.headers.get("X-Screenshot-Geometry-Version")
                        self._screenshot_has_geometry = version is not None
                        if version is not None:
                            if (not version or len(content) < 33 or content[8:16] != b"\x00\x00\x00\rIHDR"):
                                raise MirrorError("INVALID_RESPONSE", "Screenshot geometry is invalid.")
                            width = int.from_bytes(content[16:20], "big")
                            height = int.from_bytes(content[20:24], "big")
                            if not width or not height:
                                raise MirrorError("INVALID_RESPONSE", "Screenshot dimensions are invalid.")
                            return Screenshot(content, {"width": width, "height": height,
                                "version": version, "coordinateSpace": "capturePixels"})
                    return content
                return json.loads(content) if content else None
        except HTTPError as error:
            try:
                detail = json.loads(error.read(131072))["error"]
                code, message = detail["code"], detail["message"]
            except (ValueError, KeyError, TypeError):
                code, message = "HTTP_ERROR", f"Local API returned HTTP {error.code}."
            raise MirrorError(code, message, error.code) from None
        except (URLError, OSError, http.client.HTTPException) as error:
            # Never include the request/headers or automatically replay an uncertain action.
            raise MirrorError("CONNECTION_FAILED", f"Local API connection failed ({type(error).__name__}); input may already have happened.") from None
        except (ValueError, UnicodeError):
            raise MirrorError("INVALID_RESPONSE", "The local API did not return valid JSON.") from None

    def devices(self) -> list[dict[str, Any]]:
        return self.request("GET", "/devices")["devices"]

    def device(self, device_id: str) -> Device:
        if not isinstance(device_id, str) or not device_id or len(device_id) > 512:
            raise ValueError("Pass an explicit opaque device id from devices().")
        return Device(self, device_id)

    def acquire_controls(self, device_ids: Iterable[str], seconds: int = 30) -> dict[str, Device | MirrorError]:
        """Acquire distinct devices concurrently. Release each returned Device when finished."""
        if type(seconds) is not int or not 5 <= seconds <= 300:
            raise ValueError("Lease duration must be 5..300 seconds.")
        return self._for_devices(device_ids, lambda device: device.acquire(seconds))

    def screenshots(self, device_ids: Iterable[str]) -> dict[str, Screenshot | MirrorError]:
        """Capture PNGs and geometry concurrently on already-mirroring devices."""
        return self._for_devices(device_ids, Device.screenshot)

    def _for_devices(self, device_ids: Iterable[str], operation: Callable[[Device], _Result]) -> dict[str, _Result | MirrorError]:
        if isinstance(device_ids, str):
            raise ValueError("Pass a collection of opaque device ids from devices().")
        devices = [self.device(device_id) for device_id in dict.fromkeys(device_ids)]

        def run(device):
            try:
                return operation(device)
            except MirrorError as error:
                return error

        with ThreadPoolExecutor(max_workers=8) as pool:
            return dict(zip((device.id for device in devices), pool.map(run, devices)))

    def actions(self):
        return self.request("GET", "/hub/actions")["actions"]

    def app_status(self):
        return self.request("GET", "/app/status")

    def events(self, devices=False, *, timeout=None):
        """Yield SSE messages until the overall timeout expires. Close the generator when done."""
        if timeout is not None and (not math.isfinite(timeout) or timeout <= 0):
            raise ValueError("Use a positive event timeout.")
        deadline = time.monotonic() + timeout if timeout is not None else None
        path = "/events/devices" if devices else "/events"
        url = urlsplit(self.address)
        connection = http.client.HTTPConnection(url.hostname, url.port, timeout=timeout or max(30, self.timeout))
        try:
            connection.request("GET", "/api/v1" + path,
                               headers={"X-API-Key": self.key, "Accept": "text/event-stream"})
            # A connection-close response hands the socket to the stream.
            transport = connection.sock
            if deadline is not None:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    return
                transport.settimeout(remaining)
            with connection.getresponse() as stream:
                if stream.status != 200:
                    raise MirrorError("HTTP_ERROR", "Event subscription rejected.", stream.status)
                if stream.headers.get_content_type() != "text/event-stream":
                    raise MirrorError("INVALID_RESPONSE", "Expected an event stream")
                event = {}
                for raw in _event_lines(stream, transport, deadline):
                    if deadline is not None and time.monotonic() >= deadline:
                        return
                    line = raw.decode("utf-8").rstrip("\r\n")
                    if not line:
                        if "data" in event:
                            yield event
                        event = {}
                    elif line.startswith("data:"):
                        event["data"] = json.loads(line[5:])
                    elif line.startswith(("id:", "event:")):
                        key, value = line.split(":", 1)
                        event[key] = value.strip()
        except TimeoutError:
            if timeout is None:
                raise MirrorError("CONNECTION_FAILED", "Event stream timed out.") from None
        except (OSError, http.client.HTTPException):
            if deadline is not None and time.monotonic() >= deadline:
                return
            raise MirrorError("CONNECTION_FAILED", "Event stream was interrupted.") from None
        finally:
            connection.close()

    def upload(self, path: str, source: Path, session: str, *, metadata=None):
        url = urlsplit(self.address)
        connection = http.client.HTTPConnection(url.hostname, url.port, timeout=max(720 if metadata is not None else 420, self.timeout))
        try:
            with source.open("rb") as file:
                size = os.fstat(file.fileno()).st_size
                maximum = (512 if metadata is not None or source.suffix.lower() == ".ipa" else 8) * 1024 * 1024
                if size > maximum or (size == 0 and metadata is None):
                    raise ValueError("The upload size is invalid.")
                extra = ({"X-File-Metadata": base64.b64encode(json.dumps(metadata, allow_nan=False).encode()).decode()}
                         if metadata is not None else {"X-File-Name": "package" + source.suffix.lower()})
                connection.putrequest("POST", "/api/v1" + path)
                for name, value in {"X-API-Key": self.key, "X-Control-Session": session,
                    "Content-Type": "application/octet-stream", **extra,
                    "Content-Length": str(size)}.items():
                    connection.putheader(name, value)
                connection.endheaders()
                remaining = size
                while remaining:
                    data = file.read(min(65536, remaining))
                    if not data:
                        raise MirrorError("FILE_CHANGED", "The package changed during upload.")
                    connection.send(data)
                    remaining -= len(data)
                response = connection.getresponse()
                data = response.read(4 * 1024 * 1024 + 1)
                if len(data) > 4 * 1024 * 1024:
                    raise MirrorError("INVALID_RESPONSE", "Oversized upload response.")
                result = json.loads(data)
                if response.status != 200:
                    error = result.get("error", {})
                    raise MirrorError(error.get("code", "HTTP_ERROR"), error.get("message", "Installation failed."), response.status)
                return result
        except (OSError, http.client.HTTPException) as error:
            raise MirrorError("CONNECTION_FAILED", f"Upload failed ({type(error).__name__}); do not retry automatically.") from None
        finally:
            connection.close()


def _event_lines(stream, transport, deadline):
    # Recompute the remaining budget on every read, even for a partial
    # heartbeat or a UTF-8 character split between HTTP chunks.
    pending = bytearray()
    # read1 closes the response when the last Content-Length byte arrives.
    while not stream.isclosed():
        if deadline is not None:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return
            transport.settimeout(remaining)
        chunk = stream.read1(65536)
        if not chunk:
            return
        parts = chunk.split(b"\n")
        pending.extend(parts[0])
        if len(parts) > 1:
            yield bytes(pending)
            yield from parts[1:-1]
            pending = bytearray(parts[-1])


class Device:
    def __init__(self, client: Client, device_id: str):
        self.client, self.id = client, device_id
        self.path = "/devices/" + quote(device_id, safe="")
        self._token: str | None = None
        self._geometry: dict | None = None
        self._geometry_from_lease = False
        self._release_pending = False
        self._renew_at = 0.0
        self._seconds = 30
        self._lock = threading.RLock()

    def status(self):
        return self.client.request("GET", self.path + "/status")

    @property
    def control_geometry(self) -> dict[str, Any] | None:
        """Return a copy of the geometry captured when this device acquired control."""
        with self._lock:
            return self._geometry.copy() if self._geometry is not None else None

    def acquire(self, seconds=30):
        if type(seconds) is not int or not 5 <= seconds <= 300:
            raise ValueError("Lease duration must be 5..300 seconds.")
        with self._lock:
            if self._release_pending:
                raise MirrorError("CONTROL_LOCKED", "Finish releasing this device before acquiring it again.")
            self._acquire(seconds, replace_stale=True)
            return self

    def _acquire(self, seconds, *, replace_stale):
        previous = self._token
        path = self.path + "/control/acquire"
        body = {"durationSeconds": seconds}
        try:
            result = self.client.request("POST", path, body, session=previous)
        except MirrorError as error:
            if not replace_stale or previous is None or error.status != 409 or error.code != "CONTROL_LOCKED":
                raise
            previous = None
            result = self.client.request("POST", path, body)
        token, geometry = result["sessionToken"], result.get("geometry")
        geometry_from_lease = geometry is not None
        if not geometry_from_lease:
            # Older servers expose geometry only through status.
            try:
                geometry = self.status()["geometry"]
            except Exception:
                if previous is None:
                    try:
                        self.client.request("POST", self.path + "/control/release", session=token)
                    except MirrorError:
                        pass
                raise
        self._token, self._seconds = token, seconds
        self._geometry, self._geometry_from_lease = geometry, geometry_from_lease
        self._renew_at = time.monotonic() + seconds * 0.5

    def release(self):
        with self._lock:
            lost_lease = None
            if self._token:
                self._release_pending = True
                try:
                    self.client.request("POST", self.path + "/control/release", session=self._token)
                except MirrorError as error:
                    if error.status != 409 or error.code != "CONTROL_LOCKED":
                        raise
                    lost_lease = error
            self._release_pending = False
            self._token = None
            self._geometry = None
            self._geometry_from_lease = False
            if lost_lease is not None:
                raise lost_lease

    def __enter__(self):
        return self.acquire()

    def __exit__(self, exc_type, exc, tb):
        try:
            self.release()
        except MirrorError:
            if exc_type is None:
                raise

    def _owned(self):
        if not self._token or self._release_pending:
            raise MirrorError("CONTROL_LOCKED", "Acquire this device before sending input.")
        if time.monotonic() >= self._renew_at:
            self._acquire(self._seconds, replace_stale=False)
        return self._token

    def wait_for_text(self, text: str, timeout: float = 10) -> dict:
        """Wait for a unique OCR match. Returns normalized coordinates without sending input."""
        if not isinstance(text, str) or not 1 <= len(text.strip()) <= 100 or len(text) > 100 or not 0 <= timeout <= 300:
            raise ValueError("Expected a nonempty phrase up to 100 characters and a timeout of 0–300 seconds")
        deadline = time.monotonic() + timeout
        version = None
        while True:
            result = self.client.request("POST", self.path + "/ocr", {"text": text})
            if version is not None and result["geometryVersion"] != version:
                raise MirrorError("GEOMETRY_CHANGED", "The target changed during OCR.")
            version = result["geometryVersion"]
            remaining = deadline - time.monotonic()
            if result["matched"] or remaining <= 0:
                return result
            time.sleep(min(1, remaining))

    def screenshot(self) -> Screenshot:
        if self.client._screenshot_has_geometry is not False:
            result = self.client.request("GET", self.path + "/screenshot", binary=True, screenshot_geometry=True)
            if isinstance(result, Screenshot):
                return result
            # An older server cannot identify the frame's session. Sample
            # both sides of a new capture to keep the legacy geometry check.
        before = self.status()["geometry"]
        result = self.client.request("GET", self.path + "/screenshot", binary=True, screenshot_geometry=True)
        if isinstance(result, Screenshot):
            return result
        after = self.status()["geometry"]
        if before != after:
            raise MirrorError("GEOMETRY_CHANGED", "The capture changed during screenshot; take a new screenshot.")
        return Screenshot(result, after)

    def screenshot_png(self) -> bytes:
        """Read the current PNG in one request when input geometry is unnecessary."""
        return self.client.request("GET", self.path + "/screenshot", binary=True)

    def _input(self, action: str, *, geometry_version: str | None = None, **body):
        timed = action in ("long-press", "swipe", "touch-path", "scroll", "swipe-back", "pinch", "rotate")
        with self._lock, (self._keep_lease() if timed else nullcontext(self._owned())) as token:
            lease_geometry = self._geometry["version"]
            if geometry_version is not None and geometry_version != lease_geometry:
                raise MirrorError("GEOMETRY_CHANGED", "The screenshot geometry differs from the control lease.")
            body["geometryVersion"] = lease_geometry
            return self.client.request("POST", self.path + "/input/" + action, body, session=token)

    def _point(self, x, y):
        if any(isinstance(v, bool) or not isinstance(v, (int, float)) or not math.isfinite(v) or not 0 <= v <= 1 for v in (x, y)):
            raise ValueError("Fractional coordinates must be finite and between 0 and 1.")
        # Current servers validate the geometry version sent with input. Older
        # servers keep the SDK's preflight check for fractional coordinates.
        geometry = self._geometry if self._geometry_from_lease else self.status()["geometry"]
        if self._geometry is None or geometry != self._geometry:
            raise MirrorError("GEOMETRY_CHANGED", "Acquire control using the current screenshot geometry.")
        w, h = geometry["width"], geometry["height"]
        if not w or not h:
            raise MirrorError("SCREENSHOT_UNAVAILABLE", "Wait for a decoded frame.")
        return min(x * w, w - 1), min(y * h, h - 1)

    def tap(self, x, y, *, geometry_version: str | None = None):
        return self._input("tap", x=x, y=y, geometry_version=geometry_version)

    def tap_fraction(self, x, y, *, geometry_version: str | None = None):
        with self._lock:
            self._owned()
            px, py = self._point(x, y)
            return self.tap(px, py, geometry_version=geometry_version)

    def swipe_fraction(self, x1, y1, x2, y2, duration=.3):
        with self._lock:
            self._owned()
            start, end = self._point(x1, y1), self._point(x2, y2)
            return self._input("swipe", x1=start[0], y1=start[1], x2=end[0], y2=end[1], duration=duration)

    def key(self, key: str):
        return self._input("key", key=key)

    def text(self, text: str):
        return self._input("text", text=text)

    def long_press(self, x, y, duration=.6, *, geometry_version=None):
        return self._input("long-press", x=x, y=y, duration=duration, geometry_version=geometry_version)

    def double_tap(self, x, y, *, geometry_version=None):
        return self._input("double-tap", x=x, y=y, geometry_version=geometry_version)

    def touch_down(self, x, y, *, geometry_version=None):
        return self._input("touch-down", x=x, y=y, geometry_version=geometry_version)

    def touch_move(self, touch_id, x, y, *, geometry_version=None):
        return self._input("touch-move", touchId=touch_id, x=x, y=y, geometry_version=geometry_version)

    def touch_up(self, touch_id):
        return self._input("touch-up", touchId=touch_id)

    def touch_batch(self, touches, *, geometry_version=None):
        return self._input("touch-batch", touches=list(touches), geometry_version=geometry_version)

    def touch_path(self, points, duration=.4, *, geometry_version=None):
        return self._input("touch-path", points=list(points), duration=duration, geometry_version=geometry_version)

    def key_down(self, key): return self._input("key-down", key=key)
    def key_up(self, key): return self._input("key-up", key=key)
    def hotkey(self, keys):
        if isinstance(keys, str):
            raise ValueError("Pass separate key names, e.g. ['CMD', 'C'].")
        return self._input("hotkey", keys=list(keys))
    def shortcut(self, shortcut): return self._input("shortcut", shortcut=shortcut)
    def release_all(self): return self._input("release-all")
    def swipe_back(self, duration=.24): return self._input("swipe-back", duration=duration)

    def scroll(self, x, y, dx=0, dy=0, duration=.24, *, geometry_version=None):
        return self._input("scroll", x=x, y=y, dx=dx, dy=dy, duration=duration, geometry_version=geometry_version)

    def pinch(self, x, y, radius, scale, duration=.35, *, geometry_version=None):
        return self._input("pinch", x=x, y=y, radius=radius, scale=scale, duration=duration, geometry_version=geometry_version)

    def rotate(self, x, y, radius, degrees, duration=.35, *, geometry_version=None):
        return self._input("rotate", x=x, y=y, radius=radius, degrees=degrees, duration=duration, geometry_version=geometry_version)

    def ocr_full(self): return self.client.request("POST", self.path + "/ocr/full", {})
    def orientation(self): return self.client.request("GET", self.path + "/orientation")

    def ocr_region(self, x, y, width, height):
        return self.client.request("POST", self.path + "/ocr/region", dict(x=x, y=y, width=width, height=height))

    def snapshot(self, include_image=True, include_ocr=True):
        return self.client.request("POST", self.path + "/snapshot", dict(includeImage=include_image, includeOcr=include_ocr))

    def _change(self, path, args):
        with self._lock, self._keep_lease() as token:
            timeout = 130 if path == "/files/delete" else 60
            return self.client.request("POST", self.path + path, args, session=token, timeout=max(timeout, self.client.timeout))

    def close_app(self, bundle_id): return self._change("/apps/close", {"bundleId": bundle_id})
    def restart_app(self, bundle_id): return self._change("/apps/restart", {"bundleId": bundle_id})
    def restart_with_metal_hud(self, bundle_id): return self.hub("restart_with_metal_hud", bundleId=bundle_id)
    def settings_probe(self): return self.hub("settings_probe")
    def read_clipboard(self): return self.client.request("GET", self.path + "/clipboard")["text"]

    def write_clipboard(self, text):
        with self._lock:
            return self.client.request("PUT", self.path + "/clipboard", {"text": text}, session=self._owned())

    def read_clipboard_image(self):
        return self.client.request("GET", self.path + "/clipboard/image", binary=True, timeout=max(self.client.timeout, 40))

    def write_clipboard_image(self, data: bytes):
        if not isinstance(data, bytes) or not 0 < len(data) <= 2_800_000:
            raise ValueError("Use up to 2800000 bytes of PNG or JPEG data.")
        if data.startswith(b"\x89PNG\r\n\x1a\n"):
            mime = "image/png"
        elif data.startswith(b"\xff\xd8\xff"):
            mime = "image/jpeg"
        else:
            raise ValueError("Expected a PNG or JPEG image.")
        with self._lock:
            return self.client.request("PUT", self.path + "/clipboard/image", data, content_type=mime,
                                       session=self._owned(), timeout=max(40, self.client.timeout))

    def start_capture(self): return self.client.request("POST", self.path + "/capture/start", timeout=max(90, self.client.timeout))
    def stop_capture(self): return self.client.request("POST", self.path + "/capture/stop")
    def stop_control(self): return self.client.request("POST", self.path + "/control/stop")
    def start_recording(self): return self.client.request("POST", self.path + "/recording/start")
    def stop_recording(self): return self.client.request("POST", self.path + "/recording/stop")
    def recording_status(self): return self.client.request("GET", self.path + "/recording/status")

    def file_roots(self, offset=0, limit=4):
        return self.client.request("POST", self.path + "/files/roots", dict(offset=offset, limit=limit), timeout=max(70, self.client.timeout))

    def shared_document_apps(self):
        return self.client.request("POST", self.path + "/files/apps", {})

    def stat_file(self, path, root="media", **scope):
        return self.client.request("POST", self.path + "/files/stat", dict(path=path, root=root, **scope))

    def make_directory(self, path, root="media", **scope):
        return self._change("/files/mkdir", dict(path=path, root=root, **scope))

    def move_file(self, path, destination, expected, root="media", **scope):
        return self._change("/files/move", dict(path=path, destination=destination, expected=expected, root=root, **scope))

    def set_file_time(self, path, modified_ns, expected, root="media", **scope):
        return self._change("/files/set-time", dict(path=path, modifiedNs=modified_ns, expected=expected, root=root, **scope))

    def delete_file(self, path, expected, root="media", **scope):
        return self._change("/files/delete", dict(path=path, expected=expected, root=root, **scope))

    def upload_file(self, source, path, root="media", *, expected=None, **scope):
        metadata = dict(path=path, root=root, expected=expected, **scope)
        with self._lock, self._keep_lease() as token:
            return self.client.upload(self.path + "/files/write", Path(source), token, metadata=metadata)

    def apps(self):
        return self.client.request("GET", self.path + "/apps")

    def launch_app(self, bundle_id: str):
        with self._lock:
            return self.client.request("POST", self.path + "/apps/launch", {"bundleId": bundle_id}, session=self._owned())

    def prepare(self, enable_control=True):
        return self.client.request("POST", self.path + "/prepare", {"enableControl": bool(enable_control)},
                                   timeout=max(420, self.client.timeout))

    def open_window(self):
        return self.client.request("POST", self.path + "/window/open")

    @contextmanager
    def _keep_lease(self):
        token = self._owned()
        seconds = self._seconds
        stop = threading.Event()
        errors = []
        def renew():
            while not stop.wait(min(30, seconds / 3)):
                try:
                    # Renewal is read-only with respect to the cached capture geometry.
                    self.client.request("POST", self.path + "/control/acquire",
                                        {"durationSeconds": seconds}, session=token)
                    if not stop.is_set():
                        self._renew_at = time.monotonic() + seconds * .5
                except Exception as error:
                    errors.append(error)
                    return
        worker = threading.Thread(target=renew, name="iPhoneMirror-lease", daemon=True)
        worker.start()
        try:
            yield token
        finally:
            stop.set()
            worker.join(timeout=self.client.timeout + 1)
        if errors or worker.is_alive():
            raise MirrorError("CONTROL_LOCKED", "Lease renewal failed during the operation; inspect its result before retrying.")

    def hub(self, operation: str, **arguments):
        """Invoke a published action. Mutations require an explicitly acquired lease."""
        if not isinstance(operation, str) or not operation.replace("_", "").isalnum():
            raise ValueError("Invalid Device Hub action")
        actions = self.client.actions()
        if operation not in actions:
            raise ValueError("Unknown or private Device Hub action")
        policy = actions[operation]
        path = self.path + "/hub/" + operation
        if policy["readOnly"]:
            return self.client.request("POST", path, arguments, timeout=max(self.client.timeout, policy["timeout"] + 10))
        with self._lock, self._keep_lease() as token:
            return self.client.request("POST", path, arguments, session=token,
                                       timeout=max(self.client.timeout, policy["timeout"] + 10))

    def device_info(self): return self.hub("device_info")
    def standby_state(self): return self.hub("standby_state")
    def capabilities(self): return self.hub("capabilities")
    def tunnel_info(self): return self.hub("tunnel_info")
    def list_apps(self, include_hidden=False, include_internal=False, include_clips=False):
        return self.hub("apps", includeHidden=include_hidden, includeInternal=include_internal, includeClips=include_clips)
    def app_icon(self, bundle_id): return self.hub("get_app_icon", bundleId=bundle_id)
    def processes(self): return self.hub("list_processes")
    def terminate(self, pid, signal=15): return self.hub("terminate_app", pid=pid, signal=signal)
    def uninstall_app(self, bundle_id): return self.hub("uninstall_app", bundleId=bundle_id)
    def profiles(self, kind="all"): return self.hub("list_profiles", kind=kind)
    def remove_profile(self, kind, identifier): return self.hub("remove_profile", kind=kind, id=identifier)
    def settings(self): return self.hub("get_settings")
    def get_setting(self, key): return self.hub("get_setting", key=key)
    def set_setting(self, key, value): return self.hub("set_setting", key=key, value=value)
    def set_location(self, latitude, longitude): return self.hub("set_location", latitude=latitude, longitude=longitude)
    def clear_location(self): return self.hub("clear_location")
    def device_action(self, action): return self.hub("device_action", action=action)
    def press_button(self, button): return self.hub("press_button", button=button)
    def list_dir(self, path="", root="media", offset=0, limit=200, refresh=False, **scope):
        return self.hub("list_dir", root=root, path=path, offset=offset, limit=limit, refresh=refresh, **scope)
    def read_file(self, path, root="media", offset=0, length=192 * 1024, **scope):
        return self.hub("read_file", root=root, path=path, offset=offset, length=length, **scope)
    def start_logs(self): return self.hub("syslog_start")
    def poll_logs(self, stream_id, cursor=0, limit=200):
        return self.hub("syslog_poll", streamId=stream_id, cursor=cursor, limit=limit)
    def stop_logs(self, stream_id): return self.hub("syslog_stop", streamId=stream_id)

    def install_app(self, path):
        source = Path(path)
        if source.suffix.lower() != ".ipa":
            raise ValueError("Choose an .ipa file.")
        with self._lock, self._keep_lease() as token:
            return self.client.upload(self.path + "/apps/install", source, token)

    def install_profile(self, path):
        source = Path(path)
        if source.suffix.lower() not in (".mobileprovision", ".mobileconfig"):
            raise ValueError("Choose a .mobileprovision or .mobileconfig file.")
        with self._lock, self._keep_lease() as token:
            return self.client.upload(self.path + "/profiles/install", source, token)

    def download(self, remote_path, destination, root="media", max_bytes=1024**3, **scope):
        """Download in bounded chunks; refuse replacement and detect a changing source."""
        target = Path(destination)
        initial = None
        created = None
        completed = False
        offset = 0
        try:
            with target.open("xb") as file:
                created = os.fstat(file.fileno())
                while True:
                    part = self.read_file(remote_path, root, offset, **scope)
                    if (not isinstance(part, dict) or type(part.get("size")) is not int or
                            type(part.get("offset")) is not int or type(part.get("eof")) is not bool or
                            not isinstance(part.get("data"), str) or part["size"] < 0):
                        raise MirrorError("INVALID_RESPONSE", "Invalid file chunk metadata.")
                    identity = (part["size"], part.get("modified"))
                    if initial is None:
                        initial = identity
                    if identity != initial or part["offset"] != offset:
                        raise MirrorError("FILE_CHANGED", "The device file changed during download.")
                    if part["size"] > max_bytes:
                        raise ValueError("File exceeds the download limit.")
                    try:
                        data = base64.b64decode(part["data"], validate=True)
                    except ValueError as error:
                        raise MirrorError("INVALID_RESPONSE", "Invalid file chunk encoding.") from error
                    if len(data) > 192 * 1024 or offset + len(data) > part["size"]:
                        raise MirrorError("INVALID_RESPONSE", "Invalid file chunk.")
                    file.write(data)
                    offset += len(data)
                    if part["eof"]:
                        if offset != part["size"]:
                            raise MirrorError("FILE_CHANGED", "The file ended early.")
                        break
                    if not data or offset == part["size"]:
                        raise MirrorError("INVALID_RESPONSE", "Download made no progress.")
            completed = True
            return {"path": str(target.resolve()), "bytes": offset}
        finally:
            # Also clean up Ctrl+C. Leave a pre-existing or replaced path alone.
            if created is not None and not completed:
                try:
                    if os.path.samestat(created, target.lstat()):
                        target.unlink()
                except FileNotFoundError:
                    pass

    def export_crashes(self, destination, max_bytes=1024**3, max_files=5000):
        target = Path(destination)
        target.mkdir(parents=True, exist_ok=False)
        pending = [("", target, 0)]
        files, total, directories = 0, 0, 1
        while pending:
            remote, local, depth = pending.pop()
            if depth > 16:
                raise ValueError("Crash report nesting exceeds 16 directories.")
            cursor = 0
            while True:
                page = self.list_dir(remote, "crashes", cursor, refresh=(not remote and cursor == 0))
                for entry in page["entries"]:
                    name = entry["name"]
                    if (name in ("", ".", "..") or name.rstrip(" .") != name or
                            any(c in name for c in '/\\:\0<>|"?*') or
                            name.split(".")[0].upper() in {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)), *(f"LPT{i}" for i in range(1, 10))}):
                        raise MirrorError("INVALID_RESPONSE", "Unsafe device file name.")
                    child = local / name
                    path = "/".join(p for p in (remote, name) if p)
                    if entry["path"] != path:
                        raise MirrorError("INVALID_RESPONSE", "Unexpected device path.")
                    if entry["type"] == "directory":
                        directories += 1
                        if directories > max_files:
                            raise ValueError("Crash report export exceeds its directory budget.")
                        child.mkdir(exist_ok=False)
                        pending.append((path, child, depth + 1))
                    elif entry["type"] == "file":
                        if files >= max_files or entry["size"] > max_bytes - total:
                            raise ValueError("Crash report export exceeds its file/byte budget.")
                        result = self.download(path, child, "crashes", max_bytes - total)
                        total += result["bytes"]
                        files += 1
                next_offset = page["nextOffset"]
                if next_offset is None:
                    break
                # The bridge can filter every entry on a page (unreadable or
                # removed files). Its cursor still advances over the raw names.
                total_entries = page.get("total")
                if (type(next_offset) is not int or not cursor < next_offset < 100000 or
                        next_offset > cursor + 200 or
                        (total_entries is not None and
                         (type(total_entries) is not int or not next_offset < total_entries <= 100000)) or
                        (not page["entries"] and (total_entries is None or next_offset != cursor + 200))):
                    raise MirrorError("INVALID_RESPONSE", "Crash report listing made no progress.")
                cursor = next_offset
        return {"path": str(target.resolve()), "files": files, "bytes": total}
