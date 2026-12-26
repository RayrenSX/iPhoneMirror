"""SDK + real stdio MCP round trips against an isolated HTTP contract fixture."""
import asyncio
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import sys
import threading
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'sdk/python/src'))
from iphonemirror import Client, MirrorError

KEY = 'a' * 64
TOKEN = 'b' * 64
PNG = bytes.fromhex('89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000b49444154789c636000020000050001a5f645400000000049454e44ae426082')


class Handler(BaseHTTPRequestHandler):
    geometry = {'width': 100, 'height': 200, 'version': '1'}
    requests = []
    leased = False
    fail_input = False
    screenshot_geometry = None
    def log_message(self, *args): pass
    def do_GET(self): self.handle_request()
    def do_PUT(self): self.handle_request()
    def do_POST(self): self.handle_request()
    def handle_request(self):
        raw = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        body = raw if self.headers.get('Content-Type') in ('application/octet-stream','image/png','image/jpeg') else json.loads(raw or b'null')
        type(self).requests.append((self.command, self.path, body, self.headers.get('X-Control-Session')))
        if self.headers.get('X-API-Key') != KEY:
            return self.reply({'error': {'code': 'UNAUTHORIZED', 'message': 'Invalid key'}}, 401)
        if self.path in ('/api/v1/events', '/api/v1/events/devices'):
            prefix = 'device' if self.path.endswith('devices') else 'capture'
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            if getattr(self.server, "finite_events", False):
                payload = 'event: device.snapshot\r\ndata: {"name":"手机"}\r\n\r\n'.encode()
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            self.end_headers()
            if getattr(self.server, "late_heartbeat", False):
                self.wfile.write(b'event: device.snapshot\ndata: {}\n\n')
                time.sleep(.45)
                self.wfile.write(b': keep-alive\n\n')
                time.sleep(.55)
                return
            self.wfile.write(('event: ' + prefix + '.snapshot\ndata: {}\n\n: keep-alive\n\nevent: geometry.changed\ndata: {"id":"phone-a"}\n\n').encode())
            return
        if self.path.endswith('/clipboard/image'):
            return self.reply(PNG) if self.command == 'GET' else self.reply(None, 204)
        if self.path.endswith('/clipboard'):
            return self.reply({'text': 'test'}) if self.command == 'GET' else self.reply(None, 204)
        if self.path.endswith('/files/write'):
            import base64
            return self.reply({'metadata': json.loads(base64.b64decode(self.headers['X-File-Metadata'])), 'bytes': len(raw)})
        if self.path == '/api/v1/devices':
            return self.reply({'devices': [{'id': 'phone-a'}]})
        if self.path == '/api/v1/hub/actions':
            actions = json.loads((ROOT / 'tools/device_hub_contract.json').read_text())['actions']
            return self.reply({'actions': {k: v for k, v in actions.items() if v['public']}})
        if '/hub/' in self.path:
            action = self.path.rsplit('/', 1)[-1]
            if action == 'read_file':
                return self.reply({'size': 6, 'offset': body.get('offset', 0), 'modified': 1, 'eof': True, 'data': 'YWJjMTIz'})
            return self.reply({'action': action, 'arguments': body})
        if self.path.endswith('/install'):
            if self.headers.get('X-Control-Session') != TOKEN:
                return self.reply({'error': {'code': 'CONTROL_LOCKED', 'message': 'Acquire first'}}, 409)
            return self.reply({'bytes': len(raw), 'name': self.headers.get('X-File-Name')})
        if self.path.endswith('/status') and '/coredevice/' not in self.path:
            return self.reply({'geometry': self.geometry, 'control': {'available': True}})
        if self.path.endswith('/control/acquire'):
            if self.headers.get('X-Control-Session') != (TOKEN if self.leased else None):
                return self.reply({'error': {'code': 'CONTROL_LOCKED', 'message': 'Owner changed'}}, 409)
            type(self).leased = True
            return self.reply({'sessionToken': TOKEN, 'expiresAt': '2099-01-01T00:00:00Z'})
        if self.path.endswith('/control/release'):
            type(self).leased = False
            return self.reply(None, 204)
        if self.path.endswith('/ocr'):
            return self.reply({'matched': body['text'] == 'Verify', 'x': .5, 'y': .3, 'geometryVersion': '1'})
        if self.path.endswith('/screenshot'):
            return self.reply(PNG)
        if '/input/' in self.path or self.path.endswith('/apps/launch'):
            if not self.leased or self.headers.get('X-Control-Session') != TOKEN:
                return self.reply({'error': {'code': 'CONTROL_LOCKED', 'message': 'Acquire first'}}, 409)
            if self.fail_input:
                return self.reply({'error': {'code': 'INPUT_FAILED', 'message': 'Unknown effect'}}, 500)
            return self.reply({'status': 'dispatched'}, 202)
        return self.reply({'apps': [], 'running': True})

    def reply(self, value, code=200):
        binary = isinstance(value, bytes)
        data = value if binary else b'' if value is None else json.dumps(value).encode()
        self.send_response(code)
        self.send_header('Content-Type', 'image/png' if binary else 'application/json')
        self.send_header('Content-Length', str(len(data)))
        if binary and self.screenshot_geometry is not None:
            self.send_header('X-Screenshot-Geometry-Version', self.screenshot_geometry)
        self.end_headers()
        self.wfile.write(data)


class SdkTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True); cls.thread.start()
        cls.address = f'http://127.0.0.1:{cls.server.server_port}'
    @classmethod
    def tearDownClass(cls): cls.server.shutdown(); cls.server.server_close(); cls.thread.join()
    def setUp(self):
        Handler.requests, Handler.leased, Handler.fail_input = [], False, False
        Handler.screenshot_geometry = None
        Handler.geometry = {'width': 100, 'height': 200, 'version': '1'}
        self.client = Client(KEY, self.address)

    def test_ocr_lookup_without_input(self):
        phone = self.client.device('phone-a')
        self.assertTrue(phone.wait_for_text('Verify', 0)['matched'])
        self.assertFalse(phone.wait_for_text('Absent', 0)['matched'])
        with self.assertRaises(ValueError):
            phone.wait_for_text(' ', 0)
        self.assertEqual([r[1] for r in Handler.requests], ['/api/v1/devices/phone-a/ocr'] * 2)

    def test_explicit_device_auth_lease_and_fraction_bounds(self):
        self.assertEqual(self.client.devices()[0]['id'], 'phone-a')
        device = self.client.device('phone-a')
        with self.assertRaises(MirrorError): device.tap(1, 2)
        with device:
            device.tap_fraction(1, 1)
            _, _, body, token = Handler.requests[-1]
            self.assertEqual((body['x'], body['y'], body['geometryVersion'], token), (99, 199, '1', TOKEN))
            self.assertEqual(device.screenshot().png, PNG)
            device.launch_app('com.apple.Preferences')
        self.assertFalse(Handler.leased)

    def test_changed_geometry_and_uncertain_input_never_retry(self):
        device = self.client.device('phone-a').acquire()
        Handler.geometry = {'width': 200, 'height': 100, 'version': '2'}
        with self.assertRaises(MirrorError) as changed: device.tap_fraction(.5, .5)
        self.assertEqual(changed.exception.code, 'GEOMETRY_CHANGED')
        self.assertFalse(any('/input/' in path for _, path, _, _ in Handler.requests))
        Handler.fail_input = True
        with self.assertRaises(MirrorError): device.tap(20, 30)
        self.assertEqual(sum('/input/' in path for _, path, _, _ in Handler.requests), 1)
        device.release()

    def test_renewal_preserves_token_and_bad_coordinates_rejected(self):
        device = self.client.device('phone-a').acquire()
        device._renew_at = 0
        device.key('ENTER')
        acquire = [r for r in Handler.requests if r[1].endswith('/acquire')]
        self.assertEqual([r[3] for r in acquire], [None, TOKEN])
        for value in (-.1, 1.01, float('nan'), True):
            with self.assertRaises(ValueError): device.tap_fraction(value, .5)
        device.release()

    def test_only_explicit_acquire_can_replace_an_expired_lease(self):
        device = self.client.device('phone-a').acquire()
        Handler.leased = False
        Handler.geometry = {'width': 200, 'height': 100, 'version': '2'}
        device._renew_at = 0
        Handler.requests.clear()
        with self.assertRaises(MirrorError) as expired:
            device.tap(1, 2)
        self.assertEqual(expired.exception.code, 'CONTROL_LOCKED')
        self.assertEqual([(r[1].split('/')[-1], r[3]) for r in Handler.requests], [('acquire', TOKEN)])
        device.acquire()
        self.assertEqual([r[3] for r in Handler.requests if r[1].endswith('/acquire')], [TOKEN, TOKEN, None])
        self.assertEqual(device.control_geometry, Handler.geometry)
        device.tap(1, 2)
        self.assertEqual(Handler.requests[-1][2]['geometryVersion'], '2')
        device.release()

    def test_event_timeout_bounds_total_wait_including_heartbeat(self):
        self.server.late_heartbeat = True
        self.addCleanup(delattr, self.server, 'late_heartbeat')
        start = time.monotonic()
        events = list(self.client.events(devices=True, timeout=.6))
        elapsed = time.monotonic() - start
        self.assertEqual([e['event'] for e in events], ['device.snapshot'])
        self.assertGreaterEqual(elapsed, .55)
        self.assertLess(elapsed, .9)

    def test_event_timeout_accepts_clean_end_of_fixed_length_stream(self):
        self.server.finite_events = True
        self.addCleanup(delattr, self.server, 'finite_events')
        self.assertEqual(list(self.client.events(devices=True, timeout=2)),
                         [{'event': 'device.snapshot', 'data': {'name': '手机'}}])

    def test_timed_gesture_renews_same_lease_without_replaying_input(self):
        phone = self.client.device('phone-a').acquire(5)
        self.addCleanup(phone.release)
        request = self.client.request
        renewed = threading.Event()

        def slow_gesture(method, path, *args, **kwargs):
            result = request(method, path, *args, **kwargs)
            if path.endswith('/control/acquire'):
                renewed.set()
            if path.endswith('/input/long-press'):
                self.assertTrue(renewed.wait(4))
            return result

        self.client.request = slow_gesture
        phone.long_press(10, 20, duration=6)
        self.assertEqual([r[3] for r in Handler.requests if r[1].endswith('/acquire')], [None, TOKEN])
        self.assertEqual([r[3] for r in Handler.requests if '/input/' in r[1]], [TOKEN])

    def test_parallel_screenshots_fetch_pixels_and_geometry_in_one_request_each(self):
        Handler.screenshot_geometry = 'frame-geometry'
        shots = self.client.screenshots(['phone-a', 'phone-b', 'phone-a'])
        self.assertEqual(list(shots), ['phone-a', 'phone-b'])
        self.assertEqual({path for _, path, _, _ in Handler.requests}, {
            '/api/v1/devices/phone-a/screenshot', '/api/v1/devices/phone-b/screenshot'})
        self.assertEqual(len(Handler.requests), 2)
        for shot in shots.values():
            self.assertEqual(shot.png, PNG)
            self.assertEqual(shot.geometry, {'width': 1, 'height': 1, 'version': 'frame-geometry', 'coordinateSpace': 'capturePixels'})
        with self.client.device('phone-a') as phone:
            with self.assertRaises(MirrorError) as error:
                phone.tap(0, 0, geometry_version=shots['phone-a'].geometry['version'])
            self.assertEqual(error.exception.code, 'GEOMETRY_CHANGED')
            self.assertFalse(any('/input/' in path for _, path, _, _ in Handler.requests))

    def test_legacy_screenshot_keeps_status_checks_after_negotiation(self):
        phone = self.client.device('phone-a')
        self.assertEqual(phone.screenshot().geometry, Handler.geometry)
        Handler.requests.clear()
        self.assertEqual(phone.screenshot().png, PNG)
        self.assertEqual([path.rsplit('/', 1)[-1] for _, path, _, _ in Handler.requests],
                         ['status', 'screenshot', 'status'])
        Handler.screenshot_geometry = 'upgraded'
        self.assertEqual(phone.screenshot().geometry['version'], 'upgraded')
        Handler.requests.clear()
        self.assertEqual(phone.screenshot().geometry['version'], 'upgraded')
        self.assertEqual(len(Handler.requests), 1)

    def test_release_can_retry_with_same_token_after_rate_limit(self):
        phone = self.client.device('phone-a').acquire()
        real_request = self.client.request
        attempts = []

        def request(method, path, body=None, *, session=None):
            attempts.append(session)
            if len(attempts) == 1:
                raise MirrorError('RATE_LIMITED', 'Cleanup budget exceeded', 429)
            return real_request(method, path, body, session=session)

        self.client.request = request
        with self.assertRaises(MirrorError) as error:
            phone.release()
        self.assertEqual(error.exception.status, 429)
        with self.assertRaises(MirrorError) as pending:
            phone.tap(1, 1)
        self.assertEqual(pending.exception.code, 'CONTROL_LOCKED')
        phone.release()
        self.assertEqual(attempts, [TOKEN, TOKEN])
        self.assertIsNone(phone.control_geometry)

    def test_loopback_and_credentials_only(self):
        for address in ('https://127.0.0.1:80', 'http://example.com:80', self.address + '/path', 'http://user:pass@127.0.0.1:80'):
            with self.assertRaises(ValueError): Client(KEY, address)
        with self.assertRaises(ValueError): Client('not-a-key', self.address)
        with self.assertRaises(MirrorError) as invalid: Client('c' * 64, self.address).devices()
        self.assertEqual(invalid.exception.code, 'UNAUTHORIZED')

    def test_acquire_controls_overlaps_devices_and_preserves_partial_success(self):
        entered = threading.Barrier(2, timeout=2)
        requests = []

        def request(method, path, body=None, *, session=None, binary=False):
            requests.append((method, path, session, body, binary))
            if path.endswith('/release'):
                return None
            if path.endswith('/tap'):
                return {'status': 'dispatched'}
            if path.endswith('/screenshot'):
                return PNG
            entered.wait()
            if '/busy/' in path:
                raise MirrorError('CONTROL_LOCKED', 'Device is busy', 409)
            return {'sessionToken': TOKEN, 'geometry': Handler.geometry}

        self.client.request = request
        acquired = self.client.acquire_controls(['phone-a', 'busy', 'phone-a'], seconds=60)
        self.assertEqual(set(acquired), {'phone-a', 'busy'})
        self.assertEqual(acquired['busy'].code, 'CONTROL_LOCKED')
        phone = acquired['phone-a']
        self.assertEqual(phone.screenshot_png(), PNG)
        phone.tap_fraction(.5, .5)
        phone.release()
        self.assertEqual(requests[2:], [
            ('GET', '/devices/phone-a/screenshot', None, None, True),
            ('POST', '/devices/phone-a/input/tap', TOKEN, {'x': 50, 'y': 100, 'geometryVersion': '1'}, False),
            ('POST', '/devices/phone-a/control/release', TOKEN, None, False),
        ])

    def test_extended_api(self):
        phone = self.client.device("phone-a")
        self.assertEqual([event["event"] for event in self.client.events(devices=True)], ["device.snapshot", "geometry.changed"])
        self.assertEqual(list(self.client.events())[0]["event"], "capture.snapshot")
        self.assertEqual(phone.read_clipboard_image(), PNG)
        self.assertEqual(phone.read_clipboard(), "test")
        phone.snapshot(False, True)
        self.assertEqual(Handler.requests[-1][2], {"includeImage": False, "includeOcr": True})
        phone.ocr_region(5, 10, 20, 30)
        self.assertEqual(Handler.requests[-1][2]["width"], 20)
        with self.assertRaises(MirrorError):
            phone.hotkey(["CMD", "A"])
        with phone:
            phone.hotkey(["CMD", "A"])
            self.assertEqual(Handler.requests[-1][2]["keys"], ["CMD", "A"])
            phone.touch_batch([{"action": "down", "x": 25, "y": 30}])
            self.assertEqual(Handler.requests[-1][2]["geometryVersion"], "1")
            phone.touch_move("abc", 10, 20)
            self.assertEqual(Handler.requests[-1][2]["touchId"], "abc")
            phone.pinch(50, 80, 10, 2)
            phone.rotate(50, 80, 10, 90)
            phone.write_clipboard_image(PNG)
            with self.assertRaises(ValueError):
                phone.write_clipboard_image(b"not an image")
            phone.write_clipboard("abc")
            phone.restart_app("com.example.test")
            self.assertEqual(Handler.requests[-1][3], TOKEN)
            with tempfile.TemporaryDirectory() as folder:
                local = Path(folder) / "source.bin"
                local.write_bytes(b"hello")
                result = phone.upload_file(local, "dest.bin")
                self.assertEqual(result["bytes"], 5)
                self.assertEqual(result["metadata"]["path"], "dest.bin")
                self.assertNotIn("sourcePath", result["metadata"])
            phone.release_all()
        phone.start_capture()
        phone.start_recording()
        phone.stop_recording()
        phone.stop_capture()

    def test_mcp_stdio_actual_handshake_tools_and_png(self):
        try:
            import mcp
        except ImportError: self.skipTest('Install sdk/python[mcp]')
        async def run():
            from mcp import ClientSession, StdioServerParameters
            from mcp.client.stdio import stdio_client
            env = {**os.environ, 'IPHONEMIRROR_API_KEY': KEY, 'IPHONEMIRROR_API_URL': self.address,
                   'PYTHONPATH': str(ROOT / 'sdk/python/src')}
            params = StdioServerParameters(command=sys.executable, args=['-m', 'iphonemirror.mcp_server'], env=env)
            async with stdio_client(params) as (read, write):
                async with ClientSession(read, write) as session:
                    await session.initialize()
                    tools = await session.list_tools()
                    self.assertEqual(len(tools.tools), 85)
                    self.assertTrue({"pinch", "rotate", "touch_batch", "key_down", "release_all", "snapshot",
                        "ocr_region", "file_roots", "upload_file", "read_clipboard_image", "start_recording",
                        "stop_capture", "restart_app", "wait_for_event"} <= {t.name for t in tools.tools})
                    self.assertTrue({'install_app', 'uninstall_app', 'set_phone_setting', 'set_simulated_location',
                        'export_crash_reports', 'poll_syslog', 'terminate_process', 'device_info', 'wait_for_text'} <= {t.name for t in tools.tools})
                    annotations = {t.name: t.annotations for t in tools.tools}
                    self.assertTrue(annotations['uninstall_app'].destructiveHint)
                    self.assertTrue(annotations['get_phone_settings'].readOnlyHint)
                    self.assertTrue(annotations['standby_state'].readOnlyHint)
                    result = await session.call_tool('standby_state', {'device_id': 'phone-a'})
                    self.assertFalse(result.isError)
                    result = await session.call_tool('list_devices', {})
                    self.assertFalse(result.isError)
                    found = await session.call_tool('wait_for_text', {'device_id': 'phone-a', 'text': 'Verify', 'timeout': 0})
                    self.assertFalse(found.isError)
                    result = await session.call_tool('acquire_control', {'device_id': 'phone-a'})
                    self.assertFalse(result.isError)
                    for tool, args in [("hotkey", {"keys": ["CMD", "C"]}), ("touch_move", {"touch_id": "abc", "x": 1, "y": 2}),
                                       ("pinch", {"x": 50, "y": 40, "radius": 10, "scale": 2}), ("read_clipboard_image", {}),
                                       ("release_all", {}), ("restart_app", {"bundle_id": "com.example.test"})]:
                        result = await session.call_tool(tool, {"device_id": "phone-a", **args})
                        self.assertFalse(result.isError, str(result))
                    result = await session.call_tool('set_phone_setting', {'device_id': 'phone-a', 'key': 'appearance', 'value': 'dark'})
                    self.assertFalse(result.isError)
                    result = await session.call_tool('device_power', {'device_id': 'phone-a', 'action': 'sleep'})
                    self.assertFalse(result.isError)
                    result = await session.call_tool('tap', {'device_id': 'phone-a', 'x': .5, 'y': .5})
                    self.assertFalse(result.isError)
                    shot = await session.call_tool('screenshot', {'device_id': 'phone-a'})
                    self.assertFalse(shot.isError)
                    self.assertEqual([c.type for c in shot.content], ['image', 'text'])
                    await session.call_tool('release_control', {'device_id': 'phone-a'})
        asyncio.run(run())

    def test_crash_report_pagination_stops_on_nonadvancing_responses(self):
        device = self.client.device('phone-a')
        for cursor in (0, -1, True, "2", 2, 201, 100001):
            with self.subTest(cursor=cursor), tempfile.TemporaryDirectory() as directory:
                calls = []
                def page(path, root, offset, refresh):
                    calls.append(offset)
                    self.assertEqual(calls, [0])
                    entries = [] if cursor == 2 else [
                        {"name": "report.ips", "path": "report.ips", "type": "file", "size": 6}]
                    return {"entries": entries, "nextOffset": cursor}
                device.list_dir = page
                with self.assertRaises(MirrorError) as failure:
                    device.export_crashes(Path(directory) / 'reports')
                self.assertEqual(failure.exception.code, 'INVALID_RESPONSE')

    def test_crash_report_pagination_and_refresh(self):
        device = self.client.device('phone-a')
        calls = []
        def page(path, root, offset, refresh):
            calls.append((offset, refresh))
            name = f'report-{offset}.ips'
            return {"entries": [{"name": name, "path": name, "type": "file", "size": 6}],
                    "nextOffset": 1 if offset == 0 else None}
        device.list_dir = page
        with tempfile.TemporaryDirectory() as directory:
            result = device.export_crashes(Path(directory) / 'reports')
            self.assertEqual((result['files'], result['bytes']), (2, 12))
            self.assertEqual(calls, [(0, True), (1, False)])

    def test_crash_export_skips_unreadable_page_with_valid_continuation(self):
        device = self.client.device('phone-a')
        def page(path, root, offset, refresh):
            if offset == 0:
                return {"entries": [], "total": 201, "nextOffset": 200}
            self.assertEqual((offset, refresh), (200, False))
            return {"entries": [{"name": "report.ips", "path": "report.ips", "type": "file", "size": 6}],
                    "total": 201, "nextOffset": None}
        device.list_dir = page
        with tempfile.TemporaryDirectory() as directory:
            result = device.export_crashes(Path(directory) / 'reports')
            self.assertEqual((result['files'], result['bytes']), (1, 6))

    def test_interrupted_download_can_retry_the_same_path(self):
        device = self.client.device('phone-a')
        def interrupted(path, root, offset):
            if offset:
                raise KeyboardInterrupt
            return {"size": 6, "offset": 0, "data": "YWJj", "eof": False}
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / 'clip.mp4'
            reader = device.read_file
            device.read_file = interrupted
            with self.assertRaises(KeyboardInterrupt):
                device.download('clip.mp4', target)
            self.assertFalse(target.exists())
            device.read_file = reader
            device.download('clip.mp4', target)
            self.assertEqual(target.read_bytes(), b'abc123')

    def test_malformed_chunks_do_not_leave_an_incomplete_download(self):
        device = self.client.device('phone-a')
        for values in ({"eof": "false"}, {"eof": False}, {"size": True}, {"offset": False},
                       {"data": "!!!"}, {"data": None}, {"size": "3"}):
            with self.subTest(values=values), tempfile.TemporaryDirectory() as directory:
                target = Path(directory) / 'clip.mp4'
                device.read_file = lambda *_: {"size": 3, "offset": 0, "data": "YWJj",
                                               "eof": True, **values}
                with self.assertRaises(MirrorError) as failure:
                    device.download('clip.mp4', target)
                self.assertEqual(failure.exception.code, 'INVALID_RESPONSE')
                self.assertFalse(target.exists())

    def test_management_mutations_uploads_and_downloads(self):
        device = self.client.device('phone-a')
        self.assertEqual(device.device_info()['action'], 'device_info')
        self.assertEqual(device.standby_state(), {'action': 'standby_state', 'arguments': {}})
        self.assertEqual(Handler.requests[-1], ('POST', '/api/v1/devices/phone-a/hub/standby_state', {}, None))
        with self.assertRaises(MirrorError): device.set_setting('appearance', 'dark')
        self.assertFalse(any(path.endswith('/hub/set_setting') for _, path, _, _ in Handler.requests))
        with device:
            device.set_setting('appearance', 'dark')
            device.set_location(31.2, 121.5)
            device.device_action('sleep')
            with tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / 'test.ipa'
                path.write_bytes(b'x' * 200000)
                result = device.install_app(path)
                self.assertEqual(result, {'bytes': 200000, 'name': 'package.ipa'})
                target = Path(directory) / 'download'
                result = device.download('DCIM/file', target)
                self.assertEqual(target.read_bytes(), b'abc123')
                with self.assertRaises(FileExistsError): device.download('DCIM/file', target)
                self.assertEqual(target.read_bytes(), b'abc123')
        self.assertEqual(sum(path.endswith('/hub/set_setting') for _, path, _, _ in Handler.requests), 1)
        with self.assertRaises(ValueError): device.hub('install_app', path='C:/secret.ipa')


if __name__ == '__main__': unittest.main()
