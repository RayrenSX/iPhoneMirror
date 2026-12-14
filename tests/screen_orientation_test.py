"""Read-only direction and sharing of a single capture-usbmux owner."""
import asyncio
import contextlib
import io
import os
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, Mock, call, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import screen_orientation as direction
import usb_touch_bridge as bridge

UDID = '00008120-001E29591A040032'


class DirectionTests(unittest.IsolatedAsyncioTestCase):
    async def test_direction_failure_retains_shared_broker_until_parent_disconnects(self):
        for failure in (ConnectionError('springboard stopped'), TimeoutError('direction timed out'), 0):
            with self.subTest(failure=repr(failure)):
                disconnected = asyncio.Event()
                ipc = SimpleNamespace(wait_for_disconnect=disconnected.wait, close=AsyncMock())
                session = SimpleNamespace(_start_capture_mux=AsyncMock(), _close_capture_mux=Mock())
                lockdown = SimpleNamespace(udid=UDID, close=AsyncMock())
                tried_service = asyncio.Event()
                class Springboard:
                    connect = AsyncMock()
                    close = AsyncMock()
                    async def get_interface_orientation(self):
                        tried_service.set()
                        if isinstance(failure, BaseException): raise failure
                        return failure
                fake_bridge = SimpleNamespace(BridgeChannel=lambda: ipc,
                    TouchSession=lambda *args, **kwargs: session,
                    create_using_usbmux=AsyncMock(return_value=lockdown), _udid_matches=bridge._udid_matches)
                output = io.StringIO()
                with patch.dict(os.environ, {'USBMUXD_SOCKET_ADDRESS': '127.0.0.1:31234'}), \
                     patch.object(direction, 'SpringBoardServicesService', lambda _: Springboard()), \
                     contextlib.redirect_stdout(output):
                    task = asyncio.create_task(direction.observe_orientation(fake_bridge, UDID))
                    try:
                        await asyncio.wait_for(tried_service.wait(), .5)
                        await asyncio.sleep(.03)
                        self.assertIn('IM_MUX 31234', output.getvalue())
                        self.assertIn('IM_ORIENTATION_UNAVAILABLE', output.getvalue())
                        self.assertFalse(task.done(), 'direction failure must not terminate the shared mux owner')
                        session._close_capture_mux.assert_not_called()
                        disconnected.set()
                        await asyncio.wait_for(task, .5)
                    finally:
                        task.cancel()
                        await asyncio.gather(task, return_exceptions=True)
                session._close_capture_mux.assert_called_once()
                lockdown.close.assert_awaited_once()
                Springboard.close.assert_awaited_once()

    async def test_valid_readings_resume_after_unknown_and_disconnected_service(self):
        disconnected = asyncio.Event()
        recovered = asyncio.Event()
        ipc = SimpleNamespace(wait_for_disconnect=disconnected.wait, close=AsyncMock())
        session = SimpleNamespace(_start_capture_mux=AsyncMock(), _close_capture_mux=Mock(),
                                  _usb_mux_transport=None)
        async def start_mux(**_):
            session._usb_mux_transport = SimpleNamespace(failure_reason=None, resumed=False)
        session._start_capture_mux.side_effect = start_mux
        lockdowns = [SimpleNamespace(udid=UDID, close=AsyncMock()) for _ in range(2)]
        services = [
            SimpleNamespace(connect=AsyncMock(), close=AsyncMock(),
                get_interface_orientation=AsyncMock(side_effect=[
                    3, ValueError('unknown orientation'), 0, 4, ConnectionError('service stopped')])),
            SimpleNamespace(connect=AsyncMock(), close=AsyncMock(),
                get_interface_orientation=AsyncMock(side_effect=lambda: recovered.set() or 3)),
        ]
        fake_bridge = SimpleNamespace(BridgeChannel=lambda: ipc,
            TouchSession=lambda *args, **kwargs: session,
            create_using_usbmux=AsyncMock(side_effect=lockdowns), _udid_matches=bridge._udid_matches)
        output = io.StringIO()
        with patch.dict(os.environ, {'USBMUXD_SOCKET_ADDRESS': '127.0.0.1:31234'}), \
             patch.object(direction, 'RETRY_INTERVAL', .01), \
             patch.object(direction, 'SpringBoardServicesService', side_effect=services), \
             contextlib.redirect_stdout(output):
            task = asyncio.create_task(direction.observe_orientation(fake_bridge, UDID))
            try:
                await asyncio.wait_for(recovered.wait(), 3)
                await asyncio.sleep(.03)
                session._close_capture_mux.assert_not_called()
                disconnected.set()
                await asyncio.wait_for(task, .5)
            finally:
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)
        self.assertEqual(output.getvalue().splitlines(), [
            'IM_MUX 31234', 'IM_ORIENTATION 3', 'IM_ORIENTATION_UNAVAILABLE',
            'IM_ORIENTATION_RETRY_FAILED',
            'IM_ORIENTATION 4', 'IM_ORIENTATION_UNAVAILABLE', 'IM_ORIENTATION 3',
        ])
        session._start_capture_mux.assert_awaited_once_with(attempts=1)
        session._close_capture_mux.assert_called_once()
        for lockdown, service in zip(lockdowns, services):
            lockdown.close.assert_awaited_once()
            service.close.assert_awaited_once()

    async def test_delayed_capture_mux_is_retried_and_then_reports_direction(self):
        disconnected = asyncio.Event()
        ipc = SimpleNamespace(wait_for_disconnect=disconnected.wait, close=AsyncMock())
        session = SimpleNamespace(_usb_mux_transport=None, _close_capture_mux=Mock())
        mux = SimpleNamespace(failure_reason=None, resumed=False)
        async def start_mux(**_):
            if session._start_capture_mux.await_count == 2:
                session._usb_mux_transport = mux
                os.environ['USBMUXD_SOCKET_ADDRESS'] = '127.0.0.1:31234'
        session._start_capture_mux = AsyncMock(side_effect=start_mux)
        lockdown = SimpleNamespace(udid=UDID, close=AsyncMock())
        springboard = SimpleNamespace(connect=AsyncMock(), close=AsyncMock(),
            get_interface_orientation=AsyncMock(side_effect=lambda: disconnected.set() or 3))
        open_lockdown = AsyncMock(side_effect=[bridge.DeviceNotFoundError(UDID), lockdown])
        fake_bridge = SimpleNamespace(BridgeChannel=lambda: ipc,
            TouchSession=lambda *args, **kwargs: session,
            create_using_usbmux=open_lockdown, _udid_matches=bridge._udid_matches)
        output = io.StringIO()
        with patch.dict(os.environ), patch.object(direction, 'RETRY_INTERVAL', .01), \
             patch.object(direction, 'SpringBoardServicesService', return_value=springboard), \
             contextlib.redirect_stdout(output):
            os.environ.pop('USBMUXD_SOCKET_ADDRESS', None)
            await asyncio.wait_for(direction.observe_orientation(fake_bridge, UDID), 1)
        self.assertEqual(output.getvalue().splitlines(), [
            'IM_ORIENTATION_UNAVAILABLE', 'IM_MUX 31234', 'IM_ORIENTATION 3',
        ])
        self.assertEqual(session._start_capture_mux.await_count, 2)
        self.assertEqual([call.kwargs['usbmux_address'] for call in open_lockdown.await_args_list],
                         [None, '127.0.0.1:31234'])

    async def test_dead_mux_reader_resumes_at_same_port_and_refreshes_direction(self):
        disconnected = asyncio.Event()
        ipc = SimpleNamespace(wait_for_disconnect=disconnected.wait, close=AsyncMock())
        old_mux = SimpleNamespace(failure_reason=None, resumed=False)
        new_mux = SimpleNamespace(failure_reason=None, resumed=True)
        session = SimpleNamespace(_usb_mux_transport=None, _usb_mux_resume=None)
        def close_mux(**_):
            session._usb_mux_transport = None
        async def start_mux(**_):
            if session._start_capture_mux.await_count == 1:
                session._usb_mux_transport = old_mux
            else:
                self.assertIs(session._usb_mux_resume, old_mux)
                session._usb_mux_resume = None
                session._usb_mux_transport = new_mux
            os.environ['USBMUXD_SOCKET_ADDRESS'] = '127.0.0.1:31234'
        session._close_capture_mux = Mock(side_effect=close_mux)
        session._start_capture_mux = AsyncMock(side_effect=start_mux)
        def fail_reader():
            old_mux.failure_reason = 'USB reader stopped'
            raise ConnectionError('SpringBoard socket closed')
        reads = iter((1, fail_reader, lambda: disconnected.set() or 4))
        def read():
            value = next(reads)
            return value() if callable(value) else value
        springboard = SimpleNamespace(connect=AsyncMock(), close=AsyncMock(),
            get_interface_orientation=AsyncMock(side_effect=read))
        open_lockdown = AsyncMock(side_effect=[SimpleNamespace(udid=UDID, close=AsyncMock())
                                               for _ in range(2)])
        fake_bridge = SimpleNamespace(BridgeChannel=lambda: ipc,
            TouchSession=lambda *args, **kwargs: session,
            create_using_usbmux=open_lockdown, _udid_matches=bridge._udid_matches)
        output = io.StringIO()
        with patch.dict(os.environ), patch.object(direction, 'RETRY_INTERVAL', .01), \
             patch.object(direction, 'SpringBoardServicesService', return_value=springboard), \
             contextlib.redirect_stdout(output):
            await asyncio.wait_for(direction.observe_orientation(fake_bridge, UDID), 1)
        self.assertEqual(output.getvalue().splitlines(), [
            'IM_MUX 31234', 'IM_ORIENTATION 1', 'IM_ORIENTATION_UNAVAILABLE', 'IM_ORIENTATION 4',
        ])
        self.assertEqual(session._start_capture_mux.await_args_list, [call(attempts=1)] * 2)
        self.assertEqual(session._close_capture_mux.call_args_list, [call(keep_listener=True), call()])
        self.assertFalse(new_mux.resumed)

    async def test_stale_borrowed_endpoint_requests_fresh_child_environment(self):
        ipc = SimpleNamespace(wait_for_disconnect=asyncio.Event().wait, close=AsyncMock())
        session = SimpleNamespace(_usb_mux_transport=None, _close_capture_mux=Mock(),
            _start_capture_mux=AsyncMock(side_effect=ConnectionError('owner stopped')))
        fake_bridge = SimpleNamespace(BridgeChannel=lambda: ipc,
            TouchSession=lambda *args, **kwargs: session, create_using_usbmux=AsyncMock())
        output = io.StringIO()
        key = direction.capture_mux_environment_key(UDID)
        with patch.dict(os.environ, {key: '127.0.0.1:31234'}), \
             patch.object(direction, 'RETRY_INTERVAL', .01), contextlib.redirect_stdout(output):
            await asyncio.wait_for(direction.observe_orientation(fake_bridge, UDID), 1)
        self.assertEqual(session._start_capture_mux.await_count, 3)
        self.assertEqual(output.getvalue().splitlines(), [
            'IM_ORIENTATION_UNAVAILABLE', 'IM_ORIENTATION_RETRY_FAILED', 'IM_ORIENTATION_RETRY_FAILED',
        ])
        fake_bridge.create_using_usbmux.assert_not_called()
        session._close_capture_mux.assert_called_once()

    async def test_transport_replacement_reuses_the_running_listener(self):
        from iostouch.qt.usbmuxd_server import MuxError, UsbmuxdThread
        old_mux = Mock()
        new_mux = Mock()
        server = UsbmuxdThread(old_mux, UDID, port=0)
        address = server.start()
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120, udid=UDID)
        old_transport = Mock(mux=old_mux, serial=UDID)
        new_transport = Mock(mux=new_mux, serial=UDID)
        session._usb_mux_server = server
        session._usb_mux_transport = old_transport
        session._usb_mux_resume = old_transport
        device = SimpleNamespace(activated=True, serial=UDID, dev=object())
        with patch.dict(os.environ, {'USBMUXD_SOCKET_ADDRESS': address}):
            try:
                session._close_capture_mux(keep_listener=True)
                old_mux.abort_all.assert_called_once()
                old_transport.close.assert_called_once()
                with self.assertRaises(MuxError):
                    await server.server._connect_owned(62078)
                with patch.object(bridge, '_get_usb_backend'), \
                     patch.object(bridge, '_find_usb_devices', side_effect=[[], [], [device]]), \
                     patch.object(bridge, '_UsbMuxTransport', return_value=new_transport), \
                     patch.object(bridge, '_UsbmuxdThread', side_effect=AssertionError('new listener')):
                    await session._start_capture_mux(attempts=1)
                    self.assertIs(session._usb_mux_resume, old_transport)
                    await session._start_capture_mux(attempts=1)
                self.assertIs(session._usb_mux_server, server)
                self.assertEqual(server.server.address, address)
                self.assertIs(await server.server._connect_owned(62078), new_mux.connect.return_value)
                new_transport.resume_from.assert_called_once_with(old_transport)
            finally:
                session._close_capture_mux()

    def test_identity_and_loopback_only(self):
        self.assertEqual(direction.capture_mux_environment_key(UDID),
                         direction.capture_mux_environment_key(UDID.replace('-', '').lower()))
        for value in ('192.168.1.1:1234', '127.0.0.1:0', '127.0.0.1:65536',
                      '127.0.0.1:1234/path', '127.0.0.1:１２３４', None):
            self.assertIsNone(direction.capture_mux_address(value))
        with self.assertRaises(ValueError):
            direction.capture_mux_environment_key('../other-device')

    async def test_borrowing_never_claims_a_second_usb_interface(self):
        events = SimpleNamespace(emit=AsyncMock())
        session = bridge.TouchSession(events, 120, udid=UDID)
        key = direction.capture_mux_environment_key(UDID)
        client = SimpleNamespace(udid=UDID, close=AsyncMock())
        with patch.dict(os.environ, {key: '127.0.0.1:31234', 'USBMUXD_SOCKET_ADDRESS': 'old'}), \
             patch.object(bridge, 'create_using_usbmux', AsyncMock(return_value=client)), \
             patch.object(bridge, '_get_usb_backend', Mock(side_effect=AssertionError('must not claim USB'))):
            await session._start_capture_mux(attempts=1)
            await session._start_capture_mux(attempts=1)
            self.assertEqual(os.environ['USBMUXD_SOCKET_ADDRESS'], '127.0.0.1:31234')
            client.close.assert_awaited_once()
            session._close_capture_mux()
            self.assertEqual(os.environ['USBMUXD_SOCKET_ADDRESS'], 'old')

    async def test_stale_or_wrong_device_broker_cannot_fall_through_to_claim(self):
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120, udid=UDID)
        key = direction.capture_mux_environment_key(UDID)
        client = SimpleNamespace(udid='another-device', close=AsyncMock())
        with patch.dict(os.environ, {key: '127.0.0.1:31234', 'USBMUXD_SOCKET_ADDRESS': 'old'}), \
             patch.object(bridge, 'create_using_usbmux', AsyncMock(return_value=client)), \
             patch.object(bridge, '_get_usb_backend', Mock(side_effect=AssertionError('must not claim USB'))):
            with self.assertRaises(ConnectionError):
                await session._start_capture_mux(attempts=1)
            self.assertEqual(os.environ['USBMUXD_SOCKET_ADDRESS'], 'old')
            client.close.assert_awaited_once()

    async def test_borrowed_broker_recovery_never_claims_owner_usb_interface(self):
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120, udid=UDID)
        session._usb_mux_borrowed = True
        discovery_error = bridge.DeviceNotFoundError(UDID)
        with patch.object(bridge, '_get_usb_backend', Mock(side_effect=AssertionError('must not claim owner USB'))):
            with self.assertRaises(bridge.DeviceNotFoundError) as caught:
                await session._recover_lockdown_via_capture_mux(discovery_error)
        self.assertIs(caught.exception, discovery_error)

    async def test_stdin_close_releases_only_orientation_resources(self):
        done = asyncio.Event()
        ipc = SimpleNamespace(wait_for_disconnect=done.wait, close=AsyncMock())
        session = SimpleNamespace(_start_capture_mux=AsyncMock(), _close_capture_mux=Mock())
        lockdown = SimpleNamespace(udid=UDID, close=AsyncMock())
        class Springboard:
            connect = AsyncMock()
            close = AsyncMock()
            async def get_interface_orientation(self):
                done.set()
                return 4
        fake_bridge = SimpleNamespace(BridgeChannel=lambda: ipc,
            TouchSession=lambda *args, **kwargs: session,
            create_using_usbmux=AsyncMock(return_value=lockdown), _udid_matches=bridge._udid_matches)
        output = io.StringIO()
        with patch.dict(os.environ, {'USBMUXD_SOCKET_ADDRESS': '127.0.0.1:31234'}), \
             patch.object(direction, 'SpringBoardServicesService', lambda _: Springboard()), \
             contextlib.redirect_stdout(output):
            await direction.observe_orientation(fake_bridge, UDID)
        self.assertIn('IM_MUX 31234', output.getvalue())
        self.assertIn('IM_ORIENTATION 4', output.getvalue())
        lockdown.close.assert_awaited_once()
        session._close_capture_mux.assert_called_once()
        ipc.close.assert_awaited_once()
        fake_bridge.create_using_usbmux.assert_awaited_once_with(
            serial=UDID, connection_type='USB', autopair=False, usbmux_address='127.0.0.1:31234')


if __name__ == '__main__':
    unittest.main()
