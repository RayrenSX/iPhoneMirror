import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock, call, patch

root = Path(__file__).resolve().parents[1]
source = root / 'tools' if (root / 'tools' / 'usb_touch_bridge.py').is_file() else root / 'src'
sys.path.insert(0, str(source))
import usb_touch_bridge as bridge


class CameraCompatibleControlTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120, 'device', 'wireless')
        self.session._prepare_wireless_ddi_if_needed = AsyncMock()
        self.session._prepare_pasteboard_resources = AsyncMock()
        self.session._ping_hid = AsyncMock()
        self.session._run_serve = AsyncMock()
        self.rsd = SimpleNamespace(udid='device', product_version='27.2.1', peer_info={},
                                   __aenter__=AsyncMock(), __aexit__=AsyncMock())
        self.indigo = SimpleNamespace(SERVICE_NAME=bridge.IndigoHIDService.SERVICE_NAME,
                                      __aenter__=AsyncMock(), __aexit__=AsyncMock(),
                                      send_button=AsyncMock(), send_touch=AsyncMock())
        self.tunnel = SimpleNamespace(address='fd00::2', port=1234,
                                      client=SimpleNamespace(tun=SimpleNamespace(set_peer=Mock())))
        dial_plane = SimpleNamespace(dial=Mock(), __aenter__=AsyncMock(), __aexit__=AsyncMock())
        self.enterContext(patch('pymobiledevice3.remote.userspace_tunnel.UserspaceDialPlane', return_value=dial_plane))
        self.enterContext(patch.object(bridge, 'RemoteServiceDiscoveryService', Mock(return_value=self.rsd)))
        async def close(service, _timeout):
            await service.__aexit__(None, None, None)

        self.enterContext(patch.object(bridge, '_bounded_remote_exit', close))
        self.media_gate = self.enterContext(patch.object(bridge, 'touch_session'))
        self.display = self.enterContext(patch.object(bridge, 'DisplayService'))
        self.open_indigo = self.enterContext(patch.object(bridge, 'IndigoTouchService', return_value=self.indigo))

    async def test_wireless_ios_27_becomes_ready_without_a_display_service(self):
        await self.session._connect_with_tunnel_result(self.tunnel)

        self.media_gate.assert_not_called()
        self.display.assert_not_called()
        self.session._ping_hid.assert_awaited_once_with(self.indigo)
        self.session._run_serve.assert_awaited_once()
        self.indigo.__aexit__.assert_awaited_once()
        ready, = (args[0] for args, _ in self.session.ipc.emit.await_args_list if args[0]['event'] == 'ready')
        self.assertEqual('indigo', ready['authMode'])
        self.assertTrue(ready['gateOpen'])
        self.assertTrue(ready['nativeKeyboardVisible'])
        self.assertIn('iphoneMirror.usb_keyboard.v1', ready['capabilities'])
        self.assertNotIn('iphoneMirror.native_keyboard.v1', ready['capabilities'])

    async def test_failed_indigo_never_opens_a_screen_stream(self):
        self.indigo.__aenter__.side_effect = ConnectionError('Indigo unavailable')
        with self.assertRaisesRegex(ConnectionError, 'Indigo unavailable'):
            await self.session._connect_with_tunnel_result(self.tunnel)

        self.media_gate.assert_not_called()
        self.display.assert_not_called()
        self.session._run_serve.assert_not_awaited()
        self.indigo.__aexit__.assert_awaited_once()

    async def test_unregistered_indigo_uses_the_existing_service_registration_retry(self):
        self.indigo.__aenter__.side_effect = bridge.InvalidServiceError('Indigo still registering', 'device', '27.2.1')
        with self.assertRaises(bridge.BridgePrerequisiteError) as failure:
            await self.session._connect_with_tunnel_result(self.tunnel)

        self.assertEqual('touch_surface_unavailable', failure.exception.code)
        self.media_gate.assert_not_called()
        self.indigo.__aexit__.assert_awaited_once()

    async def test_only_explicit_coredevice_projection_can_open_the_media_gate(self):
        self.session._allow_screen_stream = True
        self.media_gate.side_effect = RuntimeError('existing media gate selected')
        with self.assertRaisesRegex(RuntimeError, 'existing media gate selected'):
            await self.session._connect_with_tunnel_result(self.tunnel)
        self.media_gate.assert_called_once()
        self.open_indigo.assert_not_called()

    async def test_older_ios_uses_direct_hid_without_a_media_gate(self):
        self.rsd.product_version = '26.6.1'
        self.session._initialize_touch_with_retry = AsyncMock()
        self.session._emit_ready = AsyncMock()
        await self.session._connect_with_tunnel_result(self.tunnel)

        self.session._initialize_touch_with_retry.assert_awaited_once_with(open_media_gate=False)
        self.session._emit_ready.assert_awaited_once()
        self.media_gate.assert_not_called()
        self.display.assert_not_called()

    async def test_wired_ios_27_also_uses_indigo(self):
        self.session.transport_mode = 'usb'
        await self.test_wireless_ios_27_becomes_ready_without_a_display_service()


class CameraCompatibleDdiTests(unittest.IsolatedAsyncioTestCase):
    async def test_wireless_ddi_checks_the_selected_hid_service(self):
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120, 'device', 'wireless')
        rsd = SimpleNamespace(product_version='27.2.1', peer_info={
            'Services': {bridge.IndigoHIDService.SERVICE_NAME: {}}})
        with patch.object(bridge, 'prepare_cryptex_ddi', AsyncMock()) as prepare:
            await session._prepare_wireless_ddi_if_needed(rsd)
            prepare.assert_not_awaited()

            rsd.peer_info['Services'] = {bridge.UniversalHIDServiceService.SERVICE_NAME: {}}
            with self.assertRaises(bridge.BridgePrerequisiteError) as failure:
                await session._prepare_wireless_ddi_if_needed(rsd)
            self.assertEqual('wireless_ddi_reconnect', failure.exception.code)
            prepare.assert_awaited_once()


class IndigoKeyboardTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120)
        self.session.auth_mode = 'indigo'
        self.session.indigo = SimpleNamespace(send_button=AsyncMock())
        self.send = self.session.indigo.send_button

    async def report(self, *usages):
        await self.session._apply_keyboard({}, None, list(usages))

    async def test_spanish_enye_with_shift_repeats_and_iso_transition(self):
        await self.report(0x33, 0xe1)
        await self.report(0x33, 0xe1)
        await self.report(0x64)
        await self.report()
        self.assertEqual(self.send.await_args_list, [
            call(7, 0xe1, 1), call(7, 0x33, 1), call(7, 0x33, 2),
            call(7, 0xe1, 2), call(7, 0x64, 1), call(7, 0x64, 2)])
        self.assertFalse(self.session._held_keyboard_usages)
        self.assertIsNone(self.session.hid)

    async def test_system_button_does_not_release_direct_key(self):
        await self.report(4)
        await self.session._apply_button(7, 4, 'down')
        await self.session._apply_button(7, 4, 'up')
        self.send.assert_awaited_once_with(7, 4, 1)
        await self.report()
        self.assertEqual(self.send.await_args_list[-1], call(7, 4, 2))

    async def test_partial_write_releases_keys_on_shutdown(self):
        self.send.side_effect = [None, OSError('disconnected'), None, None]
        with self.assertRaises(OSError):
            await self.report(0x33, 0xe1)
        await self.session._release_button_state()
        self.assertEqual(self.send.await_args_list[-2:], [call(7, 0x33, 2), call(7, 0xe1, 2)])
        self.assertFalse(self.session._held_keyboard_usages)


class IndigoTouchTests(unittest.IsolatedAsyncioTestCase):
    async def test_edge_swipe_uses_indigo_while_other_touches_use_universal_hid(self):
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120)
        session.auth_mode = 'direct'
        session.indigo = SimpleNamespace(send_touch=AsyncMock())
        session._send_touch_report = AsyncMock()
        slots = bridge.FiveSlotStateMachine()
        left = bridge.IndigoTouchService.LEFT

        async def send(pointer_id, action, x, *, edge=False):
            frame = {'schema': bridge.MESSAGE_SCHEMA, 'kind': bridge.MESSAGE_KIND, 'seq': 1,
                     'points': [{'pointerId': pointer_id, 'action': action,
                                 'normalizedX': x, 'normalizedY': .5, 'edgeSwipe': edge}]}
            _, _, points = bridge.decode_touch_batch(frame)
            await session._apply_frame(slots, frame, points)

        for action, x in (('down', .002), ('move', .35), ('up', .7)):
            await send(10, action, x, edge=True)
        self.assertEqual([call(.002, .5, 0, edge=left), call(.35, .5, 1, edge=left),
                          call(.7, .5, 2, edge=left)], session.indigo.send_touch.await_args_list)
        session._send_touch_report.assert_not_awaited()

        session.indigo.send_touch.reset_mock()
        await send(11, 'down', .4)
        await send(12, 'down', .002, edge=True)
        await send(11, 'up', .4)
        await send(12, 'move', .4, edge=True)
        await send(12, 'up', .7, edge=True)
        session.indigo.send_touch.assert_not_awaited()
        self.assertEqual(2, session._send_touch_report.await_count)

        await send(13, 'down', .002, edge=True)
        await send(14, 'down', .4)
        await send(13, 'up', .7, edge=True)
        await send(14, 'up', .4)
        self.assertEqual([call(.002, .5, 0, edge=left), call(.002, .5, 2, edge=left)],
                         session.indigo.send_touch.await_args_list)
        self.assertEqual(4, session._send_touch_report.await_count)
        self.assertIsNone(session._indigo_touch)

    async def test_primary_touch_moves_and_releases_even_if_the_host_stops_mid_gesture(self):
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120)
        session.auth_mode = 'indigo'
        session.indigo = SimpleNamespace(send_touch=AsyncMock())

        def point(pointer_id, action, x):
            return {'pointerId': pointer_id, 'action': action, 'normalizedX': x, 'normalizedY': .5}

        slots = bridge.FiveSlotStateMachine()
        await session._apply_frame(slots, {}, [point(1, 'down', .25), point(2, 'down', .75)])
        await session._apply_frame(slots, {}, [point(1, 'move', .5), point(2, 'move', .65)])
        await session._apply_frame(slots, {}, [point(3, 'down', .8), point(1, 'up', .5)])
        await session._apply_frame(slots, {}, [point(2, 'up', .65)])
        await session._release_hid_state()

        self.assertEqual([call(.25, .5, 0, edge=0), call(.5, .5, 1, edge=0), call(.5, .5, 2, edge=0),
                          call(.8, .5, 0, edge=0), call(.8, .5, 2, edge=0)],
                         session.indigo.send_touch.await_args_list)
        self.assertIsNone(session._indigo_touch)

    async def test_edge_swipe_keeps_its_starting_edge_until_cleanup(self):
        session = bridge.TouchSession(SimpleNamespace(emit=AsyncMock()), 120)
        session.auth_mode = 'indigo'
        session.indigo = SimpleNamespace(send_touch=AsyncMock())
        await session._apply_indigo_touch([
            {'pointerId': 1, 'action': 'down', 'normalizedX': .98, 'normalizedY': .002}])
        await session._apply_indigo_touch([
            {'pointerId': 1, 'action': 'move', 'normalizedX': .98, 'normalizedY': .4}])
        await session._release_hid_state()

        top = bridge.IndigoTouchService.TOP
        self.assertEqual([call(.98, .002, 0, edge=top), call(.98, .4, 1, edge=top),
                          call(.98, .4, 2, edge=top)], session.indigo.send_touch.await_args_list)

    async def test_digitizer_wire_payload_uses_double_coordinates(self):
        service = bridge.IndigoTouchService(None)
        service._service = SimpleNamespace(send_request=AsyncMock())
        await service.send_touch(0, 1, bridge.IndigoTouchService.START, edge=bridge.IndigoTouchService.BOTTOM)

        message, = service._service.send_request.await_args.args
        self.assertEqual('IndigoDigitizerEvent', message['messageType'])
        self.assertEqual('com.apple.coredevice.feature.remote.hid.digitizer', message['featureIdentifier'])
        payload = message['payload']
        self.assertEqual({'x': 0.0, 'y': 1.0}, payload['pointOne'])
        self.assertEqual(bridge.IndigoTouchService.BOTTOM, payload['edge'])
        self.assertTrue(all(type(value) is float for value in payload['pointOne'].values()))
        self.assertTrue(all(isinstance(payload[key], bridge.XpcUInt64Type)
                            for key in ('eventType', 'edge', 'target')))
