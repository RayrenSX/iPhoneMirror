"""Exercise the pinned SDK's real handshake, framing and window updates offline."""
import asyncio
import os
import sys
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, patch

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / ('tools' if (root / 'tools/usb_touch_bridge.py').exists() else 'src')))

import usb_touch_bridge as bridge
from hyperframe.frame import DataFrame, Frame, RstStreamFrame, SettingsFrame, WindowUpdateFrame
from pymobiledevice3.remote import remotexpc
from pymobiledevice3.remote.core_device.pasteboard_service import data_item

ROOT = remotexpc.ROOT_CHANNEL


class Peer:
    def __init__(self, window):
        self.reader = asyncio.StreamReader()
        self.feed(SettingsFrame(settings={SettingsFrame.INITIAL_WINDOW_SIZE: window}))
        self.connection_credit = 65535
        self.stream_credit = {ROOT: window, remotexpc.REPLY_CHANNEL: window}
        self.window = window
        self.frames = []
        self.replenish = True

    def feed(self, frame):
        self.reader.feed_data(frame.serialize())

    def write(self, data):
        if data == remotexpc.HTTP2_MAGIC:
            return
        frame, size = Frame.parse_frame_header(memoryview(data[:9]))
        if not isinstance(frame, DataFrame):
            return
        frame.parse_body(memoryview(data[9:]))
        stream = frame.stream_id
        if size > min(16384, self.connection_credit, self.stream_credit[stream]):
            raise AssertionError('DATA exceeds the peer frame size or available credit')
        self.frames.append(frame)
        self.connection_credit -= size
        self.stream_credit[stream] -= size
        # Only grant credit after the sender has used the advertised window.
        if self.replenish and self.connection_credit == 0:
            self.feed(WindowUpdateFrame(stream_id=0, window_increment=65535))
            self.connection_credit = 65535
        if self.replenish and self.stream_credit[stream] == 0:
            self.feed(WindowUpdateFrame(stream_id=stream, window_increment=self.window))
            self.stream_credit[stream] = self.window

    async def drain(self):
        pass

    def close(self):
        self.reader.feed_eof()

    async def wait_closed(self):
        pass


class LargeRequestTests(unittest.IsolatedAsyncioTestCase):
    async def connect(self, window=65535):
        peer = Peer(window)
        dial = AsyncMock(return_value=(peer.reader, peer))
        rsd = bridge.RemoteServiceDiscoveryService(('::1', 1), open_connection=dial)
        rsd.peer_info = {'Services': {bridge.PasteboardService.SERVICE_NAME: {'Port': 1234}}}
        service = await self.enterAsyncContext(bridge.PasteboardService(rsd))
        dial.assert_awaited_once_with('::1', 1234)
        peer.frames.clear()
        return service, peer

    async def test_large_request_is_split_into_frames(self):
        # Even a message below 16 KiB can exceed the remaining stream window.
        for window, size in ((65535, bridge.MAX_CLIPBOARD_IMAGE_BYTES), (4096, 1_000_000), (4096, 8192)):
            with self.subTest(window=window, size=size):
                service, peer = await self.connect(window)
                connection = service.service
                message_id = connection.next_message_id[ROOT]
                items = [data_item('public.png', os.urandom(size))]
                request = {'command': 'SET', 'pasteboardName': 'general',
                           'items': items, 'sourceMetadata': None}
                async with asyncio.timeout(3):
                    await connection.send_request(request, wanting_reply=True)
                self.assertGreater(len(peer.frames), 1)
                self.assertTrue(all(frame.stream_id == ROOT for frame in peer.frames))
                self.assertEqual(b''.join(frame.data for frame in peer.frames),
                                 remotexpc.create_xpc_wrapper(request, message_id=message_id, wanting_reply=True))
                self.assertEqual(connection.next_message_id[ROOT], message_id + 1)

    async def test_small_request_stays_one_frame(self):
        service, peer = await self.connect()
        with patch.object(remotexpc, 'create_xpc_wrapper', wraps=remotexpc.create_xpc_wrapper) as encode:
            await service.service.send_request({'command': 'PULL'})
            encode.assert_called_once()
        self.assertEqual(len(peer.frames), 1)

    async def test_hid_still_encodes_each_report_once(self):
        connection = remotexpc.RemoteXPCConnection(('::1', 1))
        connection._writer = Peer(65535)
        hid = bridge.UniversalHIDServiceService(None)
        hid._service = connection
        with patch.object(remotexpc, 'create_xpc_wrapper', wraps=remotexpc.create_xpc_wrapper) as encode:
            await hid.send_report(257, bytes(64))
            encode.assert_called_once()

    async def test_reply_read_while_waiting_for_credit_is_replayed(self):
        service, peer = await self.connect(4096)
        reply = {'command': 'SET_REPLY'}
        peer.feed(DataFrame(stream_id=ROOT, data=remotexpc.create_xpc_wrapper(reply, message_id=1)))
        async with asyncio.timeout(1):
            self.assertEqual(await service.set([data_item('public.png', bytes(20000))]), reply)

    async def test_reset_while_waiting_does_not_advance_message_id(self):
        service, peer = await self.connect(4096)
        peer.replenish = False
        peer.feed(RstStreamFrame(stream_id=ROOT))
        before = service.service.next_message_id[ROOT]
        with self.assertRaises(bridge.StreamClosedError):
            await service.service.send_request({'data': bytes(20000)})
        self.assertEqual(service.service.next_message_id[ROOT], before)
        self.assertEqual(peer.stream_credit[ROOT], 0)


if __name__ == '__main__':
    unittest.main()
