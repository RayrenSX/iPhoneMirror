"""CoreDevice live audio negotiation and Windows PCM delivery regressions."""
import asyncio
import os
from pathlib import Path
import struct
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch
import uuid

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))
from coredevice_media import FRAME, decoder_path
from device_hub import DeviceHub
from coredevice_media_test import datagrams, units


class Receiver:
    local_ip = 'fd00::1'

    def __init__(self, port):
        self.port = port
        self.packets = asyncio.Queue()
        self.recv = self.packets.get
        self.sendto = AsyncMock()
        self.closed = False

    def close(self):
        self.closed = True


def audio_packets():
    data = memoryview((ROOT / 'tests/fixtures/coredevice/stereo-48k-eld.frames').read_bytes())
    sequence = 0
    while data:
        length, = struct.unpack_from('<I', data)
        yield struct.pack('!BBHII', 128, 101, sequence, sequence * 480, 321) + bytes(data[4:4 + length])
        data = data[4 + length:]
        sequence += 1


class LiveAudioTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.pipe = 'iPhoneMirror.CoreDevice.' + uuid.uuid4().hex
        self.rsd = SimpleNamespace(product_version='27.2.1', peer_info={}, _bridge_tunnel_address='fd00::1',
                                   service=SimpleNamespace(address=('fd00::2', 12345)))
        self.owner = SimpleNamespace(rsd=self.rsd, transport=None, stream_answer=None,
                                     ipc=SimpleNamespace(emit=AsyncMock()))
        self.receivers = {}
        self.hub = DeviceHub(self.owner, self.new_receiver)

    def new_receiver(self, address):
        self.assertEqual(address, 'fd00::1')
        receiver = Receiver(4300 + len(self.receivers))
        self.receivers[receiver.port] = receiver
        return receiver

    async def test_audio_pipe_must_belong_to_the_requested_video_pipe(self):
        for invalid in (self.pipe, 'iPhoneMirror.CoreDevice.' + uuid.uuid4().hex + '.audio',
                        r'\\server\pipe\elsewhere', 11):
            with self.subTest(invalid=invalid), patch('device_hub.DisplayService') as service:
                with self.assertRaises(ValueError):
                    await self.hub.request('mirror_start', {'pipe': self.pipe, 'audioPipe': invalid})
                self.assertIsNone(self.hub.mirror)
                service.assert_not_called()

    async def exercise_mirror(self, *, request_audio, reject_audio=False):
        if os.name != 'nt':
            self.skipTest('The live host uses Windows named pipes')
        try:
            import win32file
            import win32pipe
            decoder_path()
        except (FileNotFoundError, ImportError):
            self.skipTest('Windows pipe bindings and the compatible decoder are required')

        def server(name):
            handle = win32pipe.CreateNamedPipe('\\\\.\\pipe\\' + name, win32pipe.PIPE_ACCESS_INBOUND,
                                               8, 1, 0, 1024 * 1024, 0, None)
            self.addCleanup(win32file.CloseHandle, handle)
            return handle

        async def read_frame(handle):
            async def read_exact(count):
                while win32pipe.PeekNamedPipe(handle, 0)[1] < count:
                    await asyncio.sleep(.01)
                return win32file.ReadFile(handle, count)[1]
            async with asyncio.timeout(5):
                header = FRAME.unpack(await read_exact(FRAME.size))
                self.assertEqual(header[0], b'IMCD')
                return header, await read_exact(header[4])

        video_pipe = server(self.pipe)
        audio_pipe = server(self.pipe + '.audio') if request_audio else None
        args = {'pipe': self.pipe, 'directVideo': True}
        if request_audio:
            args['audioPipe'] = self.pipe + '.audio'

        video_ids, audio_ids = [], []
        self.audio_requested = asyncio.Event()
        allow_audio = asyncio.Event()
        negotiations = []

        async def negotiate_video(**offer):
            video_ids.append(offer['client_session_id'])
            receiver = self.receivers[offer['receiver_port']]
            for packet in datagrams(next(units('portrait')), 100, 900):
                receiver.packets.put_nowait(packet)
            return {'connection': {'streamConfig': {'SourcePort': 5100, 'RemoteSSRC': 42, 'LocalSSRC': 123}}}

        async def negotiate_audio(**offer):
            audio_ids.append(offer['client_session_id'])
            self.audio_requested.set()
            await allow_audio.wait()
            if reject_audio:
                raise OSError('The device rejected its system audio stream')
            receiver = self.receivers[offer['receiver_port']]
            for packet in audio_packets():
                receiver.packets.put_nowait(packet)
            return {'connection': {'streamConfig': {'SourcePort': 5101, 'RemoteSSRC': 43, 'LocalSSRC': 321}}}

        def open_display(_):
            service = SimpleNamespace(connect=AsyncMock(), close=AsyncMock(),
                                      start_video_stream=negotiate_video, start_audio_stream=negotiate_audio)
            negotiations.append(service)
            return service

        with patch('device_hub.DisplayService', side_effect=open_display), \
             patch('device_hub.stop_display_media', new=AsyncMock(return_value=True)) as stop:
            try:
                started = await asyncio.wait_for(self.hub.request('mirror_start', args), 8)
                self.assertGreater(started['decodedFrames'], 0)
                header, _ = await read_frame(video_pipe)
                self.assertEqual((header[1], header[2], header[3]), (1, 144, 256))
                if request_audio:
                    self.assertEqual(started['audioState'], 'starting')
                    await asyncio.wait_for(self.audio_requested.wait(), 2)
                    allow_audio.set()
                    self.assertEqual(audio_ids, video_ids)
                    expected = 'unavailable' if reject_audio else 'streaming'
                    async with asyncio.timeout(5):
                        while self.hub.mirror.audio_state != expected:
                            await asyncio.sleep(.01)
                    if not reject_audio:
                        audio_data = bytearray()
                        for _ in range(6):
                            header, payload = await read_frame(audio_pipe)
                            self.assertEqual(header[1:5], (2, 48000, 2, 1920))
                            audio_data.extend(payload)
                        samples = struct.unpack(f'<{len(audio_data) // 2}h', audio_data)
                        self.assertGreater(max(samples), 2000)
                else:
                    self.assertEqual(audio_ids, [])
                stopped = await self.hub.request('mirror_stop', {'pipe': self.pipe})
                self.assertEqual(stopped.get('audioFrames', 0), 6 if request_audio and not reject_audio else 0)
                self.assertIs(stopped['running'], False)
                stop.assert_awaited_once()
            finally:
                allow_audio.set()
                await self.hub._stop_mirror()
        for receiver in self.receivers.values():
            self.assertTrue(receiver.closed)
        for service in negotiations:
            service.close.assert_awaited()

    async def test_real_decoders_write_video_and_pcm_to_separate_pipes(self):
        await self.exercise_mirror(request_audio=True)

    async def test_rejected_audio_keeps_the_video_session(self):
        await self.exercise_mirror(request_audio=True, reject_audio=True)

    async def test_legacy_video_request_does_not_open_an_audio_receiver(self):
        await self.exercise_mirror(request_audio=False)
