import asyncio
import io
import sys
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / ('tools' if (root / 'tools/usb_touch_bridge.py').exists() else 'src')))
from iostouch import usb_volume as volume


def request(number, delta):
    return (f'Jan 01 10:00:00 Device SpringBoard(SpringBoard)[36] <Notice>: ({number})'
            f"Volume Change by delta '{delta}' was Denied; reason: "
            'Error Domain=com.apple.springboard.volumeControl.state Code=2 '
            '"SpringBoard can change the volume only if the current route has volume control, '
            'or if we\'re fully muted.." UserInfo={sensitive}')


class UsbVolumeTests(unittest.IsolatedAsyncioTestCase):
    async def test_only_denied_steps_are_emitted(self):
        down = request(10, '-0.062500')

        async def watch():
            for line in (b'private', 'private', down.replace('Code=2', 'Code=3'),
                         down.replace('SpringBoard(SpringBoard)', 'Other(App)'),
                         down.replace('Denied', 'Allowed'), request(11, '1.000000'),
                         down, down, request(11, '-0.062500'), request(12, '0.062500'), down):
                yield line

        device = MagicMock(paired=True, udid='AA-BB')
        logs = MagicMock()
        logs.return_value.__aenter__.return_value.watch = watch
        output = io.StringIO()
        with patch.object(volume, 'create_using_usbmux', return_value=device) as connect, \
                patch.object(volume, 'SyslogService', logs), redirect_stdout(output):
            await volume._listen('aabb', '127.0.0.1:1234')
        connect.assert_awaited_once_with(serial='aabb', connection_type='USB', autopair=False,
                                         usbmux_address='127.0.0.1:1234')
        self.assertEqual(output.getvalue().splitlines(),
                         ['IM_VOLUME_READY', 'IM_VOLUME_DOWN', 'IM_VOLUME_DOWN', 'IM_VOLUME_UP'])
        device.__aexit__.assert_awaited_once()
        logs.return_value.__aexit__.assert_awaited_once()

    async def test_requires_matching_trusted_device_and_active_broker(self):
        with patch.object(volume, 'published_capture_mux', return_value=None), \
                patch.object(volume, 'create_using_usbmux') as connect, \
                patch.object(volume, 'SyslogService') as logs:
            with self.assertRaises(ConnectionError):
                await volume.observe('aabb', AsyncMock())
            connect.assert_not_called()
            for device in (MagicMock(udid='aabb', paired=False), MagicMock(udid='ccdd', paired=True)):
                connect.return_value = device
                with self.assertRaises(ConnectionError):
                    await volume._listen('aabb', '127.0.0.1:1234')
                device.__aexit__.assert_awaited_once()
            logs.assert_not_called()

    async def test_parent_disconnect_cancels_idle_reader(self):
        ipc = AsyncMock()
        started = asyncio.Event()
        stopped = asyncio.Event()

        async def listen(*args):
            started.set()
            try:
                await asyncio.Event().wait()
            finally:
                stopped.set()

        ipc.wait_for_disconnect.side_effect = started.wait
        with patch.object(volume, 'published_capture_mux', return_value='127.0.0.1:1234'), \
                patch.object(volume, '_listen', listen):
            await asyncio.wait_for(volume.observe('aabb', ipc), 2)
        self.assertTrue(stopped.is_set())
        ipc.close.assert_awaited_once()


if __name__ == '__main__':
    unittest.main()
