import asyncio
import os
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))

import usb_touch_bridge  # noqa: F401  (installs the send_request override)
from hyperframe.frame import DataFrame, WindowUpdateFrame
from pymobiledevice3.remote import remotexpc


class Writer:
    def __init__(self):
        self.frames = []

    def write(self, data):
        self.frames.append(data)

    async def drain(self):
        pass


class LargeRequestTests(unittest.IsolatedAsyncioTestCase):
    def connection(self):
        connection = remotexpc.RemoteXPCConnection(('::1', 1))
        connection._writer = Writer()
        granted = []

        async def receive():
            granted.append(None)
            stream = 0 if len(granted) % 2 else remotexpc.ROOT_CHANNEL
            return WindowUpdateFrame(stream_id=stream, window_increment=65536)

        connection._receive_frame = receive
        return connection

    async def test_large_request_is_split_into_frames(self):
        connection = self.connection()
        message_id = connection.next_message_id[remotexpc.ROOT_CHANNEL]
        request = {'command': 'SET', 'data': os.urandom(1_000_000)}
        await connection.send_request(request, wanting_reply=True)
        payload = bytearray()
        for raw in connection._writer.frames:
            _, length = DataFrame.parse_frame_header(memoryview(raw[:9]))
            self.assertLessEqual(length, remotexpc.MAX_OUTBOUND_FRAME_SIZE)
            payload += raw[9:]
        self.assertEqual(bytes(payload), remotexpc.create_xpc_wrapper(
            request, message_id=message_id, wanting_reply=True))
        self.assertEqual(connection.next_message_id[remotexpc.ROOT_CHANNEL], message_id + 1)

    async def test_small_request_stays_one_frame(self):
        connection = self.connection()
        await connection.send_request({'command': 'PULL'})
        self.assertEqual(len(connection._writer.frames), 1)


if __name__ == '__main__':
    unittest.main()
