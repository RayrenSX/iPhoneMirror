"""Trusted USB device actions against isolated transports."""
import asyncio
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock, call, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import usb_touch_bridge as bridge
from pymobiledevice3.services.diagnostics import DiagnosticsService


class DeviceActionTests(unittest.IsolatedAsyncioTestCase):
    async def run_action(self, action='restart', *, paired=True, target=None, failure=None):
        udid = '00008101-0000000000000001'
        ipc = SimpleNamespace(emit=AsyncMock(), close=AsyncMock())
        session = SimpleNamespace(_start_capture_mux=AsyncMock(), _close_capture_mux=Mock())
        lockdown = SimpleNamespace(udid=target or udid, paired=paired, close=AsyncMock())
        diagnostics = SimpleNamespace(connect=AsyncMock(), sleep=AsyncMock(), restart=AsyncMock(),
                                      shutdown=AsyncMock(), close=AsyncMock())
        if failure:
            getattr(diagnostics, action).side_effect = failure
        factory = AsyncMock(return_value=lockdown)
        with patch.object(bridge, 'BridgeChannel', return_value=ipc), \
             patch.object(bridge, 'TouchSession', return_value=session), \
             patch.object(bridge, 'create_using_usbmux', factory), \
             patch('pymobiledevice3.services.diagnostics.DiagnosticsService', return_value=diagnostics) as service:
            result = await bridge.device_action_async(udid, action)
        factory.assert_awaited_once_with(serial=udid, connection_type='USB', autopair=False)
        session._start_capture_mux.assert_awaited_once_with(attempts=1)
        session._close_capture_mux.assert_called_once()
        lockdown.close.assert_awaited_once()
        ipc.close.assert_awaited_once()
        report = ipc.emit.await_args_list[-1].args[0]
        self.assertEqual((report['udid'], report['action'], report['success']), (udid, action, result))
        return result, diagnostics, service, report

    async def test_each_action_targets_only_requested_device(self):
        for action in ('restart', 'shutdown'):
            with self.subTest(action=action):
                result, diagnostics, service, _ = await self.run_action(action)
                self.assertTrue(result)
                for method in ('sleep', 'restart', 'shutdown'):
                    self.assertEqual(getattr(diagnostics, method).await_count, int(method == action))
                diagnostics.close.assert_awaited_once()

    async def test_identity_mismatch_and_missing_trust_never_send_power(self):
        for parameters in ({'target': 'different-device'}, {'paired': False}):
            result, diagnostics, service, _ = await self.run_action(**parameters)
            self.assertFalse(result)
            service.assert_not_called()
            for method in ('sleep', 'restart', 'shutdown'):
                getattr(diagnostics, method).assert_not_awaited()

    async def test_uncertain_failure_never_retries(self):
        result, diagnostics, _, report = await self.run_action('restart', failure=ConnectionError('device disconnected'))
        self.assertFalse(result)
        self.assertIn('disconnected', report['message'])
        diagnostics.restart.assert_awaited_once()
        diagnostics.close.assert_awaited_once()

    async def test_unknown_action_rejected_before_device_access(self):
        for action in ('sleep', 'erase'):
            with self.subTest(action=action), patch.object(bridge, 'BridgeChannel') as ipc:
                with self.assertRaises(ValueError):
                    await bridge.device_action_async('00008101', action)
                ipc.assert_not_called()

    async def test_projection_recovery_requires_the_requested_trusted_usb_device(self):
        udid = '00008101-0000000000000001'
        ipc = SimpleNamespace(emit=AsyncMock(), close=AsyncMock())
        session = SimpleNamespace(_start_capture_mux=AsyncMock(), _close_capture_mux=Mock())
        lockdown = SimpleNamespace(udid=udid, paired=True, close=AsyncMock())
        action = 'recover-wired-projection'
        with patch.object(bridge, 'BridgeChannel', return_value=ipc), \
             patch.object(bridge, 'TouchSession', return_value=session), \
             patch.object(bridge, 'create_using_usbmux', AsyncMock(return_value=lockdown)) as connect, \
             patch.object(bridge, '_recover_wired_projection', AsyncMock()) as recover:
            self.assertTrue(await bridge.device_action_async(udid, action))
            recover.assert_awaited_once_with(session, lockdown, udid)
            connect.assert_awaited_once_with(serial=udid, connection_type='USB', autopair=False)
            self.assertEqual(ipc.emit.await_args.args[0], {
                'event': 'device_action_result', 'success': True, 'udid': udid, 'action': action,
            })
            lockdown.udid = '00008101-0000000000000002'
            self.assertFalse(await bridge.device_action_async(udid, action))
            self.assertEqual(ipc.emit.await_args.args[0]['stage'], 'usb_connect')
            self.assertEqual(ipc.emit.await_args.args[0]['code'], 'usb_connect_failed')
            lockdown.udid, lockdown.paired = udid, False
            self.assertFalse(await bridge.device_action_async(udid, action))
            self.assertEqual(recover.await_count, 1)
            lockdown.paired = True
            recover.side_effect = TimeoutError()
            self.assertFalse(await bridge.device_action_async(udid, action))
            self.assertEqual(ipc.emit.await_args.args[0]['code'], 'projection_timeout')

    async def test_normal_usb_recovery_reports_unverified_service_without_restarting(self):
        udid = '00008101-0000000000000001'
        ipc = SimpleNamespace(emit=AsyncMock(), close=AsyncMock())
        lockdown = SimpleNamespace(udid=udid, paired=True, product_version='16.5', close=AsyncMock())
        info = AsyncMock()
        info.__aenter__.return_value = info
        info.proclist.return_value = [
            dict(pid=41, name='sharingd', realAppName='/usr/libexec/sharingd', isApplication=False)]
        prefix = 'pymobiledevice3.services.dvt.instruments.'
        with (patch.object(bridge, 'BridgeChannel', return_value=ipc),
              patch.object(bridge, 'published_capture_mux', return_value=None),
              patch.object(bridge, '_get_usb_backend', return_value=Mock()),
              patch.object(bridge, '_find_usb_devices', return_value=[SimpleNamespace(serial=udid, activated=False)]),
              patch.object(bridge, 'create_using_usbmux', AsyncMock(return_value=lockdown)),
              patch(prefix + 'dvt_provider.DvtProvider', return_value=AsyncMock()),
              patch(prefix + 'device_info.DeviceInfo', return_value=info),
              patch(prefix + 'process_control.ProcessControl') as control):
            self.assertFalse(await bridge.device_action_async(udid, 'recover-wired-projection'))
        warning, report = [item.args[0] for item in ipc.emit.await_args_list]
        self.assertEqual(warning['code'], 'capture_mux_device_absent')
        self.assertNotIn(udid, warning['message'])
        self.assertEqual(report['stage'], 'projection_recovery')
        self.assertEqual(report['code'], 'projection_process_unverified')
        self.assertIn('mediaserverd', report['message'])
        control.assert_not_called()
        lockdown.close.assert_awaited_once()
        ipc.close.assert_awaited_once()

    async def test_projection_recovery_checks_exact_processes_and_live_pids(self):
        sharing = '/usr/libexec/sharingd'
        media = '/usr/sbin/mediaserverd'
        processes = [
            dict(pid=41, name='sharingd', realAppName=sharing, isApplication=False),
            dict(pid=42, name='mediaserverd', realAppName=media, isApplication=False),
            dict(pid=99, name='sharingd', realAppName='/var/test/sharingd', isApplication=False),
        ]
        for rows, live_paths, expected in (
            (processes, [sharing, media], [call(41), call(42)]),
            (processes[:1] + processes[2:], [], []),
            (processes, ['/var/test/reused-pid'], []),
        ):
            with self.subTest(rows=rows, live_paths=live_paths):
                info = AsyncMock()
                info.__aenter__.return_value = info
                info.proclist.return_value = rows
                info.execname_for_pid.side_effect = live_paths
                info.is_running_pid.return_value = False
                control = AsyncMock()
                control.__aenter__.return_value = control
                prefix = 'pymobiledevice3.services.dvt.instruments.'
                with patch(prefix + 'dvt_provider.DvtProvider', return_value=AsyncMock()), \
                     patch(prefix + 'device_info.DeviceInfo', return_value=info), \
                     patch(prefix + 'process_control.ProcessControl', return_value=control):
                    if expected:
                        await bridge._restart_projection_daemons(Mock())
                        self.assertEqual(info.is_running_pid.await_args_list, expected)
                    else:
                        with self.assertRaises(RuntimeError):
                            await bridge._restart_projection_daemons(Mock())
                    self.assertEqual(control.kill.await_args_list, expected)


if __name__ == '__main__':
    unittest.main()
