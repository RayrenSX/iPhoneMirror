"""CoreDevice RTP, bounded decode, feedback and deterministic packet replay.

Wire protocol notes are from rPlayHub fe6a7a9 and pymobiledevice3 11.3.1.
No device discovery, HID ownership, or unsolicited input lives in this module.
"""
from __future__ import annotations

import asyncio
import contextlib
import json
import math
import os
from pathlib import Path
import re
import struct
import sys
import threading
import time
from collections import OrderedDict
from dataclasses import dataclass

MAX_AU = 16 * 1024 * 1024
PACKET = struct.Struct("<4sIqIIII")
FRAME = struct.Struct("<4sIIIIq")
RECORD = struct.Struct("<QBI")
CAPTURE_MAGIC = b"IMRTP\x01\r\n"
START = b"\x00\x00\x00\x01"
VIDEO_REORDER_SECONDS = .008
VIDEO_REORDER_PACKETS = 32


@dataclass(frozen=True)
class RtpPacket:
    sequence: int
    timestamp: int
    ssrc: int
    marker: bool
    payload_type: int
    payload: bytes
    extension_profile: int = 0


def parse_rtp(data: bytes) -> RtpPacket:
    if len(data) < 12 or data[0] >> 6 != 2 or 192 <= data[1] <= 223:
        raise ValueError("Invalid RTP header")
    end = len(data)
    offset = 12 + (data[0] & 15) * 4
    if offset > end:
        raise ValueError("Truncated CSRC")
    profile = 0
    if data[0] & 16:
        if offset + 4 > end:
            raise ValueError("Truncated extension")
        profile, words = struct.unpack_from("!HH", data, offset)
        offset += 4 + words * 4
    if data[0] & 32:
        padding = data[-1]
        if not padding or padding > end - offset:
            raise ValueError("Invalid padding")
        end -= padding
    if offset >= end:
        raise ValueError("Empty RTP payload")
    seq, ts, ssrc = struct.unpack_from("!HII", data, 2)
    return RtpPacket(seq, ts, ssrc, bool(data[1] & 128), data[1] & 127, data[offset:end], profile)


def rvra_trailer(nal: bytes) -> tuple[int, int, int]:
    """Return the active width, height and escaped trailer length of a slice."""
    if len(nal) < 16 or ((nal[0] >> 1) & 63) >= 32 or nal[-1] != 3:
        return 0, 0, 0
    # Four separator zeros are escaped by HEVC. If the height ends in
    # zero (for example 1280), it adds a second emulation-prevention byte.
    if nal[-10:-5] == b"\x00\x00\x03\x00\x00":
        length = 14
    elif len(nal) >= 17 and nal[-12:-5] == b"\x00\x00\x03\x00\x00\x03\x00":
        length = 15
    else:
        return 0, 0, 0
    w, h = struct.unpack_from("!HH", nal, len(nal) - length)
    if (2 <= w <= 8192 and 2 <= h <= 8192 and not (w | h) & 1
            and (length == 15) == (h & 0xff == 0)):
        return w, h, length
    return 0, 0, 0


def active_size(nal: bytes) -> tuple[int, int]:
    return rvra_trailer(nal)[:2]


@dataclass(frozen=True)
class AccessUnit:
    data: bytes
    timestamp: int
    key: bool
    width: int = 0
    height: int = 0
    trailer_offset: int | None = None
    trailer_length: int = 0

    def decoder_data(self) -> bytes:
        if self.trailer_offset is None:
            return self.data
        at = self.trailer_offset
        return self.data[:at] + self.data[at + self.trailer_length:]


class HevcReceiver:
    """RFC 7798 without DONL (not negotiated). Loss invalidates the entire AU.

    A reordered/duplicate packet is ignored. A forward gap requires a new IRAP;
    no partially assembled frame is passed to the decoder or acknowledged.
    """
    def __init__(self):
        self.sequence = None
        self.timestamp = None
        self.ssrc = None
        self.nals = []
        self.fu = None
        self.size = 0
        self.corrupt = False
        self.wait_key = True
        self.parameters = {}
        self.dropped = 0
        self.gaps = 0

    def resync(self):
        self.wait_key = True

    def _reset(self):
        self.nals, self.fu, self.size, self.corrupt = [], None, 0, False

    def push(self, packet: RtpPacket) -> AccessUnit | None:
        if self.ssrc is not None and self.ssrc != packet.ssrc:
            self.sequence = None
            self.parameters.clear()
            self._reset()
            self.wait_key = True
        self.ssrc = packet.ssrc
        gap = False
        if self.sequence is not None:
            delta = (packet.sequence - self.sequence) & 65535
            if delta == 0 or delta >= 32768:
                return None
            gap = delta != 1
        if self.timestamp != packet.timestamp:
            if self.nals or self.fu:
                self.dropped += 1
                self.wait_key = True
            self._reset()
            self.timestamp = packet.timestamp
        self.sequence = packet.sequence
        if gap:
            self.gaps += 1
            self.corrupt, self.wait_key, self.fu = True, True, None
        if self.corrupt:
            self.nals, self.fu, self.size = [], None, 0
            if packet.marker:
                self.dropped += 1
                self._reset()
            return None
        p = packet.payload
        try:
            if len(p) < 2 or p[0] & 128 or not p[1] & 7:
                raise ValueError("Invalid HEVC NAL")
            kind = (p[0] >> 1) & 63
            if kind < 48:
                if self.fu is not None:
                    raise ValueError("Interrupted fragment")
                self.nals.append(p)
                self.size += len(p) + 4
            elif kind == 48:
                if self.fu is not None:
                    raise ValueError("Interrupted fragment")
                offset = 2
                while offset < len(p):
                    if offset + 2 > len(p):
                        raise ValueError("Truncated aggregation")
                    length = struct.unpack_from("!H", p, offset)[0]
                    offset += 2
                    if length < 2 or offset + length > len(p) or (p[offset] >> 1) & 63 >= 48:
                        raise ValueError("Invalid aggregation")
                    self.nals.append(p[offset:offset + length])
                    self.size += length + 4
                    offset += length
            elif kind == 49:
                if len(p) < 4 or p[2] & 63 >= 48 or p[2] & 192 == 192:
                    raise ValueError("Invalid FU")
                if p[2] & 128:
                    if self.fu is not None:
                        raise ValueError("Overlapping FU")
                    self.fu = bytearray([(p[0] & 129) | ((p[2] & 63) << 1), p[1]])
                if self.fu is None:
                    raise ValueError("Missing FU start")
                self.fu.extend(p[3:])
                self.size += len(p) + 4
                if p[2] & 64:
                    self.nals.append(bytes(self.fu))
                    self.fu = None
            else:
                raise ValueError("Unsupported HEVC packet")
            if self.size > MAX_AU:
                raise ValueError("Access unit too large")
        except ValueError:
            self.corrupt, self.wait_key, self.fu = True, True, None
            self.nals, self.size = [], 0
        if not packet.marker:
            return None
        if self.corrupt or self.fu is not None or not self.nals:
            self.dropped += 1
            self.wait_key = True
            self._reset()
            return None
        nals = self.nals
        self._reset()
        key = any(16 <= (n[0] >> 1) & 63 <= 23 for n in nals)
        for nal in nals:
            kind = (nal[0] >> 1) & 63
            if kind in (32, 33, 34):
                self.parameters[kind] = nal
        if not any((n[0] >> 1) & 63 < 32 for n in nals):
            return None
        if self.wait_key:
            if not key or len(self.parameters) != 3:
                self.dropped += 1
                return None
            nals = [self.parameters[k] for k in (32, 33, 34)] + [n for n in nals if (n[0] >> 1) & 63 not in (32, 33, 34)]
            self.wait_key = False
        w = h = 0
        trailer_offset = None
        trailer_length = 0
        remaining = 0
        data = b"".join(START + n for n in nals)
        for nal in reversed(nals):
            w, h, trailer_length = rvra_trailer(nal)
            if w:
                # Apple passes this size separately from the HEVC slice.
                trailer_offset = len(data) - remaining - trailer_length
                break
            remaining += len(START) + len(nal)
        return AccessUnit(data, packet.timestamp, key, w, h, trailer_offset, trailer_length)


class Feedback:
    def __init__(self, local_ssrc: int, remote_ssrc: int):
        self.local, self.remote = local_ssrc, remote_ssrc
        self.highest = self.base = None
        self.received = self.expected_prior = self.received_prior = 0
        self.last_ts = 0
        self.frame_packets = self.last_frame_packets = 0
        self.last_at = self.last_sr_at = 0.0
        self.lsr = 0

    def note(self, p: RtpPacket, now: float):
        if p.ssrc != self.remote:
            return
        if self.highest is None:
            self.highest = self.base = p.sequence
        else:
            delta = (p.sequence - (self.highest & 65535)) & 65535
            if delta == 0 or delta >= 32768:
                return
            self.highest += delta
        self.received += 1
        if p.timestamp != self.last_ts:
            self.frame_packets = 0
        self.frame_packets += 1
        if p.marker:
            self.last_frame_packets = self.frame_packets
        self.last_ts, self.last_at = p.timestamp, now

    def note_rtcp(self, data: bytes, now: float):
        offset = 0
        while offset + 4 <= len(data):
            length = (struct.unpack_from("!H", data, offset + 2)[0] + 1) * 4
            if length < 4 or offset + length > len(data) or data[offset] >> 6 != 2:
                return
            if data[offset + 1] == 200 and length >= 28 and struct.unpack_from("!I", data, offset + 4)[0] == self.remote:
                self.lsr = struct.unpack_from("!I", data, offset + 10)[0]
                self.last_sr_at = now
            offset += length

    def sdes(self):
        return struct.pack("!BBHI", 129, 202, 3, self.local) + b"\x01\x05imdev\x00"

    def reports(self, now: float, wall: float):
        expected = 0 if self.highest is None else self.highest - self.base + 1
        lost = max(0, min(0x7fffff, expected - self.received))
        interval = expected - self.expected_prior
        loss_interval = interval - (self.received - self.received_prior)
        fraction = max(0, min(255, loss_interval * 256 // interval)) if interval else 0
        self.expected_prior, self.received_prior = expected, self.received
        dlsr = int((now - self.last_sr_at) * 65536) if self.last_sr_at else 0
        rr = struct.pack("!BBHII", 129, 201, 7, self.local, self.remote)
        rr += bytes([fraction]) + lost.to_bytes(3, "big")
        rr += struct.pack("!IIII", (self.highest or 0) & 0xffffffff, 0, self.lsr, dlsr & 0xffffffff)
        ntp = wall + 2208988800
        sr = struct.pack("!BBHIIIIII", 128, 200, 6, self.local, int(ntp) & 0xffffffff,
                         int((ntp % 1) * 2**32), self.last_ts, 0, 0)
        return rr + self.sdes(), sr + self.sdes()

    def pli(self):
        return struct.pack("!BBHII", 129, 206, 2, self.local, self.remote)

    def complete(self, timestamp):
        return struct.pack("!BBHIII", 128, 204, 3, self.local, 5, timestamp)

    def rctl(self):
        # DisplayService compares the reported arrival clock to its own RTP
        # clock. A host clock with a different epoch looks like congestion.
        # Match the 24 kHz clock and packet-count fields used by Xcode.
        return struct.pack("!BBHI4sIIIII", 128, 204, 7, self.local, b"RCTL", 0x85000004,
                           ((self.last_ts >> 8) & 0xffff) << 16, self.last_frame_packets,
                           ((self.last_ts // 24) & 0xffff) << 16,
                           ((self.received & 0xffff) << 16) | 0xea61)


class PacketRecording:
    def __init__(self, path: Path):
        self.file = path.open("xb")
        self.file.write(CAPTURE_MAGIC)
        self.started = time.monotonic_ns()
        self.size = len(CAPTURE_MAGIC)

    def write(self, channel: int, data: bytes):
        if self.file is None:
            return
        if self.size + len(data) + RECORD.size > 1024**3:
            self.close()
            return
        self.file.write(RECORD.pack((time.monotonic_ns() - self.started) // 1000, channel, len(data)))
        self.file.write(data)
        self.size += len(data) + RECORD.size

    def close(self):
        if self.file:
            file, self.file = self.file, None
            file.close()


def read_recording(path: Path):
    with path.open("rb") as file:
        if file.read(len(CAPTURE_MAGIC)) != CAPTURE_MAGIC:
            raise ValueError("Not an iPhoneMirror RTP recording")
        previous = 0
        while header := file.read(RECORD.size):
            if len(header) != RECORD.size:
                raise ValueError("Truncated recording header")
            micros, channel, size = RECORD.unpack(header)
            if micros < previous or micros > 24 * 3600 * 1000000 or channel not in (0, 1) or not 1 <= size <= 65535:
                raise ValueError("Invalid recording record")
            data = file.read(size)
            if len(data) != size:
                raise ValueError("Truncated recording packet")
            previous = micros
            yield micros, channel, data


def decoder_path() -> Path:
    root = Path(sys.executable).parent if getattr(sys, "frozen", False) else Path(__file__).resolve().parents[1] / "dist"
    path = root / "CoreDevice" / "iPhoneMirror.MediaDecoder.exe"
    if not path.is_file():
        raise FileNotFoundError("CoreDevice decoder is missing; run scripts/build_coredevice_decoder.ps1")
    return path


class MediaPipeline:
    def __init__(self, pipe: str, width=0, height=0, recording: Path | None = None, *, live=False,
                 panel_width=0, panel_height=0, direct_video=False, audio_pipe=None):
        if not re.fullmatch(r"iPhoneMirror\.CoreDevice\.[a-f0-9]{32}", pipe):
            raise ValueError("Invalid private media pipe")
        if audio_pipe is not None and (not live or audio_pipe != pipe + ".audio"):
            raise ValueError("Invalid private audio pipe")
        if (any(type(n) is not int or n < 0 or n > 8192 or n == 1
                for n in (width, height, panel_width, panel_height))
                or bool(width) != bool(height) or bool(panel_width) != bool(panel_height)):
            raise ValueError("Invalid output dimensions")
        self.pipe_name, self.width, self.height = pipe, width, height
        self.panel_width, self.panel_height = panel_width, panel_height
        self.direct_video = direct_video and live and os.name == "nt"
        self.receiver = HevcReceiver()
        self.live = live
        self.reorder = {}
        self.reorder_timer = None
        self.recovered_packets = 0
        self.queues = [asyncio.Queue(12 if live else 4), asyncio.Queue(12)]
        self.tasks, self.processes = [], []
        self.output_tasks = []
        self.feedback_task = None
        self.pipe = None
        self.audio_pipe_name = audio_pipe
        self.audio_pipe = None
        self.audio_sequence = None
        self.pipe_failed = False
        self.live_video = asyncio.Queue(1) if live and not self.direct_video else None
        self.display_drops = 0
        self.received_video = 0
        self.decoded_video = 0
        self.interface_orientation = None
        self.frame_orientations = OrderedDict()
        self.pipe_lock = threading.Lock()
        self.recording = PacketRecording(recording) if recording else None
        self.feedback = [None, None]
        self.senders = [None, None]
        self.last_pli = 0
        self.pli_requests = 0
        self.pli_retry_delay = .7
        self.last_size = (0, 0)
        self.size_changes = 0
        self.missing_sizes = 0
        self.double_escaped_sizes = 0
        self.recovery_since = self.last_size_change = 0.0
        self.source_frame_gap = 0.0
        self.last_received_frame = 0.0
        self.frames = self.audio_frames = self.queue_drops = 0
        self.error = None
        self.closing = False
        self.finishing = False
        self.first_timestamps = [None, None]
        self.last_video = time.monotonic()
        self.encoded_recording = None
        self.recording_path = str(recording) if recording else None
        self.recording_error = None
        self.decoder_errors = [None, None]
        self.decoder_tasks = [[], []]
        self.decoder_restarts = [0, 0]
        self.restart_tasks = [None, None]
        self.restart_at = [0, 0]

    async def _start_decoder(self, executable, channel):
        direct = self.direct_video and not channel
        args = ["--audio"] if channel else ["--direct-video"] if direct else []
        return await asyncio.create_subprocess_exec(str(executable), *args,
            stdin=asyncio.subprocess.PIPE,
            stdout=self.pipe if direct else asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE if direct else asyncio.subprocess.DEVNULL,
            limit=1024 * 1024, creationflags=0x08000000 if os.name == "nt" else 0)

    async def start(self, audio=False):
        if self.direct_video and audio:
            raise ValueError("Direct video requires a dedicated preview pipe")
        executable = decoder_path()
        try:
            self.pipe = await asyncio.wait_for(asyncio.to_thread(open,
                "\\\\.\\pipe\\" + self.pipe_name, "wb", buffering=0), 5)
            for channel in range(2 if audio else 1):
                await self._add_decoder(executable, channel)
            if self.live_video is not None:
                self.tasks.append(asyncio.create_task(self._write_live_video()))
            self.feedback_task = asyncio.create_task(self._feedback())
            self.tasks.append(self.feedback_task)
        except BaseException:
            await self.close()
            raise

    async def _add_decoder(self, executable, channel):
        proc = await self._start_decoder(executable, channel)
        self.processes.append(proc)
        output = asyncio.create_task(self._output(proc, channel))
        self.output_tasks.append(output)
        self.decoder_tasks[channel] = [asyncio.create_task(self._input(channel, proc)), output]
        self.tasks.extend(self.decoder_tasks[channel])

    async def start_live_audio(self):
        # The native video decoder writes directly to its own pipe. Mixing
        # Python audio writes into that byte stream would interleave frames.
        self.audio_pipe = await asyncio.wait_for(asyncio.to_thread(open,
            "\\\\.\\pipe\\" + self.audio_pipe_name, "wb", buffering=0), 5)
        await self._add_decoder(decoder_path(), 1)

    def configure_feedback(self, channel, transport, answer, address):
        cfg = answer.get("connection", {}).get("streamConfig", {})
        port, local, remote = (int(cfg.get(k, 0)) for k in ("SourcePort", "RemoteSSRC", "LocalSSRC"))
        if not (1 <= port <= 65535 and 0 < local <= 0xffffffff and 0 < remote <= 0xffffffff):
            raise ValueError("CoreDevice did not negotiate RTCP feedback")
        self.feedback[channel] = Feedback(local, remote)
        self.senders[channel] = (transport, address, port)
        if self.feedback_task is not None and self.feedback_task.done():
            if (self.error or '').startswith('feedback_'):
                self.error = None
            self.feedback_task = asyncio.create_task(self._feedback())
            self.tasks.append(self.feedback_task)

    async def _send(self, channel, data):
        if self.senders[channel]:
            transport, address, port = self.senders[channel]
            await transport.sendto(data, address, port)

    async def _feedback(self):
        try:
            report_at = 0
            while True:
                now = time.monotonic()
                for channel, feedback in enumerate(self.feedback):
                    if feedback:
                        if now >= report_at:
                            for report in feedback.reports(now, time.time()):
                                try:
                                    await self._send(channel, report)
                                except Exception:
                                    if channel == 0:
                                        raise
                                    # Audio is optional; keep sending video feedback.
                                    break
                        if channel == 0:
                            # Ordinary RTCP reports keep the stream alive.
                            # AVConference rate control requires timely per-frame
                            # receipts. The decoder/IPC cannot supply that timing.
                            if self._should_request_keyframe(now):
                                await self._send(0, feedback.pli())
                                self.last_pli = now
                                self.pli_requests += 1
                                if self.receiver.wait_key:
                                    self.pli_retry_delay = min(4.0, 2 * self.pli_retry_delay)
                                self.recovery_since = 0.0
                if now >= report_at:
                    report_at = now + 1
                await asyncio.sleep(.05)
        except asyncio.CancelledError:
            raise
        except Exception as error:
            self.error = "feedback_" + type(error).__name__

    def _should_request_keyframe(self, now):
        if self.receiver.wait_key:
            return now - self.last_pli >= self.pli_retry_delay
        if now - self.last_video > 2:
            # Static displays may send nothing. One probe per idle episode
            # is sufficient until fresh input resumes.
            return self.last_pli < self.last_video
        # Avoid requesting large IDRs during continuous encoder adaptation.
        return bool(self.recovery_since and now - self.last_pli >= 3 and
                    now - self.last_size_change >= 1.2)

    def _note_video_frame(self, unit, now):
        if self.last_received_frame:
            self.source_frame_gap = max(self.source_frame_gap, now - self.last_received_frame)
        self.last_received_frame = now
        size = unit.width, unit.height
        if unit.key:
            self.recovery_since = 0.0
            self.pli_retry_delay = .7
            if not unit.width:
                self.last_size = (0, 0)
        if unit.trailer_length == 15:
            self.double_escaped_sizes += 1
        if not unit.width:
            self.missing_sizes += 1
        elif size != self.last_size:
            if self.last_size[0]:
                self.size_changes += 1
                if not unit.key:
                    self.recovery_since = self.recovery_since or now
                    self.last_size_change = now
            self.last_size = size

    def _cancel_reorder_timer(self):
        if self.reorder_timer is not None:
            self.reorder_timer.cancel()
            self.reorder_timer = None

    def _drain_reorder(self, expired=False):
        if expired:
            self.reorder_timer = None
        while self.reorder:
            next_seq = (self.receiver.sequence + 1) & 65535
            if next_seq in self.reorder:
                packet = self.reorder.pop(next_seq)
                self.recovered_packets += 1
            elif expired or len(self.reorder) >= VIDEO_REORDER_PACKETS:
                nearest = min(self.reorder, key=lambda seq: (seq - next_seq) & 65535)
                packet = self.reorder.pop(nearest)
                expired = False
            else:
                if self.reorder_timer is None:
                    self.reorder_timer = asyncio.get_running_loop().call_later(
                        VIDEO_REORDER_SECONDS, self._drain_reorder, True)
                return
            self._receive_video(packet)
        self._cancel_reorder_timer()

    def _ordered_video(self, packet):
        sequence = self.receiver.sequence
        if sequence is None or packet.ssrc != self.receiver.ssrc:
            self.reorder.clear()
            self._cancel_reorder_timer()
            self._receive_video(packet)
            return
        delta = (packet.sequence - sequence) & 65535
        if delta == 1:
            self._receive_video(packet)
        elif 1 < delta < 32768:
            self.reorder.setdefault(packet.sequence, packet)
        self._drain_reorder()

    def feed(self, data: bytes, channel=0):
        if self.closing or self.error and not self.error.startswith('feedback_'):
            return
        if self.recording:
            try:
                self.recording.write(channel, data)
            except OSError as error:
                self.recording_error = type(error).__name__
                with contextlib.suppress(OSError):
                    self.recording.close()
        feedback = self.feedback[channel]
        if len(data) >= 2 and 192 <= data[1] <= 223:
            if feedback:
                feedback.note_rtcp(data, time.monotonic())
            return
        try:
            packet = parse_rtp(data)
        except ValueError:
            return
        if feedback:
            if packet.ssrc != feedback.remote:
                return
            if channel:
                feedback.note(packet, time.monotonic())
        if self.decoder_errors[channel]:
            return
        if channel == 0:
            if self.live:
                self._ordered_video(packet)
            else:
                self._receive_video(packet)
        elif packet.payload_type == 101 and len(self.processes) >= 2:
            if self.audio_sequence is not None and not 0 < (packet.sequence - self.audio_sequence) & 65535 < 32768:
                return
            self.audio_sequence = packet.sequence
            self._enqueue(AccessUnit(packet.payload, packet.timestamp, True), channel)

    def _receive_video(self, packet):
        now = time.monotonic()
        if feedback := self.feedback[0]:
            feedback.note(packet, now)
        unit = self.receiver.push(packet)
        if unit is None:
            return
        self.received_video += 1
        if self.live:
            self._note_video_frame(unit, now)
        self._record_video(unit)
        self._enqueue(unit, 0)

    def _record_video(self, unit):
        if self.encoded_recording:
            record = self.encoded_recording
            try:
                if not record["started"] and unit.key:
                    record["started"] = True
                if record["started"]:
                    if record["bytes"] + len(unit.data) > 1024**3:
                        self.stop_recording()
                    else:
                        record["file"].write(unit.data)
                        record["bytes"] += len(unit.data)
            except OSError as error:
                self.recording_error = type(error).__name__
                self.stop_recording()

    def _enqueue(self, unit, channel):
        queue = self.queues[channel]
        if queue.full():
            self.queue_drops += 1
            while not queue.empty():
                queue.get_nowait()
                queue.task_done()
            if channel == 0:
                self.receiver.resync()
                return
        queue.put_nowait(unit)
        if channel == 0:
            self.last_video = time.monotonic()

    async def _input(self, channel, proc):
        try:
            while True:
                unit = await self.queues[channel].get()
                try:
                    if self.first_timestamps[channel] is None:
                        self.first_timestamps[channel] = unit.timestamp
                    ticks = (unit.timestamp - self.first_timestamps[channel]) & 0xffffffff
                    pts = ticks * 10000000 // (48000 if channel else 24000)
                    active_width = unit.width
                    if not channel and self.interface_orientation in (1, 2, 3, 4):
                        if self.direct_video:
                            active_width |= self.interface_orientation << 28
                        else:
                            self.frame_orientations[pts] = self.interface_orientation
                            if len(self.frame_orientations) > 128:
                                self.frame_orientations.popitem(last=False)
                    payload = unit.decoder_data()
                    proc.stdin.write(PACKET.pack(b"IMPK", len(payload), pts, active_width, unit.height,
                        self.width | self.panel_width << 16, self.height | self.panel_height << 16))
                    proc.stdin.write(payload)
                    await proc.stdin.drain()
                finally:
                    self.queues[channel].task_done()
        except asyncio.CancelledError:
            raise
        except Exception as error:
            self._decoder_failed(channel, "decoder_input_" + type(error).__name__)

    def _write(self, *blocks):
        with self.pipe_lock:
            try:
                self._write_blocks(self.pipe, blocks)
            except (OSError, ValueError):
                self.pipe_failed = True
                raise

    @staticmethod
    def _write_blocks(pipe, blocks):
        for data in blocks:
            remaining = memoryview(data)
            while remaining:
                count = pipe.write(remaining)
                if not count:
                    raise BrokenPipeError("Media pipe closed")
                remaining = remaining[count:]

    async def mark_reconnecting(self):
        if self.pipe and not self.closing:
            header = FRAME.pack(b'IMCD', 3, 0, 0, 0, 0)
            if self.live_video is None:
                await asyncio.to_thread(self._write, header)
            else:
                self._queue_live_video(header, b'', False)

    def _queue_live_video(self, header, pixels, is_frame):
        if self.live_video.full():
            _, _, dropped_frame = self.live_video.get_nowait()
            self.display_drops += int(dropped_frame)
        self.live_video.put_nowait((header, pixels, is_frame))

    async def _write_live_video(self):
        try:
            while True:
                header, pixels, is_frame = await self.live_video.get()
                await asyncio.to_thread(self._write, header, pixels)
                self.frames += int(is_frame)
        except (OSError, ValueError):
            pass

    async def _output(self, proc, channel=0):
        try:
            if self.direct_video and not channel:
                writing = False
                while completed := await proc.stderr.read(4096):
                    written = completed.count(b'V')
                    dropped = completed.count(b'D')
                    self.frames += written
                    self.decoded_video += written + dropped
                    self.display_drops += dropped
                    if b'X' in completed:
                        self.pipe_failed = True
                        return
                    for event in completed:
                        if event == ord('D'):
                            continue
                        if event == ord('B') and not writing:
                            writing = True
                        elif event == ord('V') and writing:
                            writing = False
                        else:
                            raise ValueError("Invalid decoder acknowledgement")
                if not self.closing and not self.finishing:
                    # An interrupted payload leaves the byte stream unframed.
                    # The owner must retire it instead of appending a new frame.
                    if writing or await proc.wait() == 3:
                        self.pipe_failed = True
                    else:
                        self._decoder_failed(channel, "decoder_output_closed")
                return
            while True:
                header = await proc.stdout.readexactly(FRAME.size)
                magic, kind, w, h, size, pts = FRAME.unpack(header)
                if magic != b"IMCD" or kind != channel + 1 or not 0 < size <= 64 * 1024 * 1024:
                    raise ValueError("Invalid decoder output")
                data = await proc.stdout.readexactly(size)
                self.decoded_video += int(kind == 1)
                if kind == 1 and (orientation := self.frame_orientations.pop(pts, None)) in (1, 2, 3, 4):
                    header = FRAME.pack(magic, 4 + orientation, w, h, size, pts)
                if kind == 1 and self.live_video is not None:
                    self._queue_live_video(header, data, True)
                elif channel and self.audio_pipe is not None:
                    try:
                        await asyncio.to_thread(self._write_blocks, self.audio_pipe, (header + data,))
                    except (OSError, ValueError) as error:
                        self.decoder_errors[1] = "audio_pipe_" + type(error).__name__
                        return
                    self.audio_frames += 1
                else:
                    await asyncio.to_thread(self._write, header + data)
                    if kind == 1:
                        self.frames += 1
                    else:
                        self.audio_frames += 1
        except asyncio.CancelledError:
            raise
        except asyncio.IncompleteReadError as error:
            if not self.closing and not (self.finishing and not error.partial):
                self._decoder_failed(channel, "decoder_output_truncated")
        except Exception as error:
            if not self.closing and not self.pipe_failed:
                self._decoder_failed(channel, "decoder_output_" + type(error).__name__)

    def _decoder_failed(self, channel, error):
        self.decoder_errors[channel] = error
        if not self.closing and not self.finishing and not self.restart_tasks[channel]:
            self.restart_tasks[channel] = asyncio.create_task(self._restart_decoder(channel))
            self.tasks.append(self.restart_tasks[channel])

    async def _restart_decoder(self, channel):
        try:
            # Bound restarts during permanently broken input, but allow later recovery.
            await asyncio.sleep(max(.1, self.restart_at[channel] + 2 - time.monotonic()))
            if self.closing or self.finishing or self.pipe_failed:
                return
            self.restart_at[channel] = time.monotonic()
            previous = self.decoder_tasks[channel]
            for task in previous:
                task.cancel()
            await asyncio.gather(*previous, return_exceptions=True)
            self.tasks[:] = [task for task in self.tasks if task not in previous and not task.done()]
            self.output_tasks[:] = [task for task in self.output_tasks if task not in previous]
            proc = self.processes[channel]
            if proc.returncode is None:
                with contextlib.suppress(ProcessLookupError):
                    proc.kill()
            await proc.wait()
            if self.direct_video and not channel and proc.returncode == 3:
                self.pipe_failed = True
                return
            queue = self.queues[channel]
            while not queue.empty():
                queue.get_nowait()
                queue.task_done()
            if not channel:
                self.receiver.resync()
                self.reorder.clear()
                self._cancel_reorder_timer()
                self.frame_orientations.clear()
                await self.mark_reconnecting()
            self.first_timestamps[channel] = None
            proc = await self._start_decoder(decoder_path(), channel)
            self.processes[channel] = proc
            output = asyncio.create_task(self._output(proc, channel))
            self.output_tasks.append(output)
            self.decoder_tasks[channel] = [asyncio.create_task(self._input(channel, proc)), output]
            self.tasks.extend(self.decoder_tasks[channel])
            self.decoder_errors[channel] = None
            self.decoder_restarts[channel] += 1
        except asyncio.CancelledError:
            raise
        except Exception as error:
            self.decoder_errors[channel] = "restart_" + type(error).__name__
            # The health monitor will repair the transport if video stays unavailable.
        finally:
            self.restart_tasks[channel] = None

    def start_recording(self, format="h265"):
        if format not in ("h265", "imrtp"):
            raise ValueError("Choose h265 or imrtp")
        if self.encoded_recording or self.recording and self.recording.file:
            raise ValueError("A recording is already running")
        root = Path(os.environ.get("LOCALAPPDATA") or Path.home() / "AppData" / "Local") / "iPhoneMirror" / "MediaCaptures"
        root.mkdir(parents=True, exist_ok=True)
        import uuid
        path = root / (time.strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:8] + "." + format)
        if format == "imrtp":
            self.recording = PacketRecording(path)
            # A recording begun mid-session needs the already negotiated codec
            # parameters even when the phone omits them from its next IRAP.
            # Seed one valid RTP AP, then preserve subsequent datagrams verbatim.
            parameters = self.receiver.parameters
            if len(parameters) == 3 and self.receiver.ssrc is not None and all(0 < len(v) <= 65535 for v in parameters.values()):
                payload = b"\x60\x01" + b"".join(struct.pack("!H", len(parameters[k])) + parameters[k] for k in (32, 33, 34))
                if len(payload) + 12 <= 65535:
                    seed = struct.pack("!BBHII", 128, 224, self.receiver.sequence or 0,
                                       self.receiver.timestamp or 0, self.receiver.ssrc) + payload
                    self.recording.write(0, seed)
        else:
            self.encoded_recording = {"file": path.open("xb"), "bytes": 0, "started": False}
        # Start at a new IRAP including the cached VPS/SPS/PPS.
        self.receiver.resync()
        self.last_pli = 0
        self.recording_path, self.recording_error = str(path), None
        return {"recording": True, "format": format, "path": str(path)}

    def stop_recording(self):
        size = self.encoded_recording["bytes"] if self.encoded_recording else (self.recording.size if self.recording else 0)
        if self.encoded_recording:
            file = self.encoded_recording["file"]
            self.encoded_recording = None
            try:
                file.close()
            except OSError as error:
                self.recording_error = type(error).__name__
        if self.recording:
            try:
                self.recording.close()
            except OSError as error:
                self.recording_error = type(error).__name__
        return {"recording": False, "path": self.recording_path, "bytes": size, "error": self.recording_error}

    def status(self):
        return {"running": not self.closing and bool(self.processes) and self.error is None and self.decoder_errors[0] is None,
                "decodedFrames": self.frames, "audioFrames": self.audio_frames,
                "packetGaps": self.receiver.gaps, "droppedFrames": self.receiver.dropped,
                "queueDrops": self.queue_drops, "waitingForKeyframe": self.receiver.wait_key,
                "error": self.error, "decoderErrors": self.decoder_errors, "decoderRestarts": self.decoder_restarts,
                "recording": bool(self.encoded_recording or self.recording and self.recording.file),
                "recordingPath": self.recording_path, "recordingError": self.recording_error}

    async def finish(self):
        self.finishing = True
        async with asyncio.timeout(15):
            await asyncio.gather(*(queue.join() for queue in self.queues[:len(self.processes)]))
            for proc in self.processes:
                proc.stdin.close()
                await proc.stdin.wait_closed()
            for proc in self.processes:
                if await proc.wait() != 0:
                    raise RuntimeError('Decoder failed while draining replay')
            await asyncio.gather(*self.output_tasks)

    async def close(self):
        if self.closing:
            return
        self.closing = True
        self.reorder.clear()
        self._cancel_reorder_timer()
        for task in self.tasks:
            task.cancel()
        for proc in self.processes:
            if proc.returncode is None:
                with contextlib.suppress(ProcessLookupError):
                    proc.kill()
        await asyncio.gather(*self.tasks, return_exceptions=True)
        await asyncio.gather(*(p.wait() for p in self.processes), return_exceptions=True)
        if self.pipe:
            self.pipe.close()
        if self.audio_pipe:
            self.audio_pipe.close()
        self.stop_recording()


async def replay(path: Path, pipe: str, speed=1.0):
    if not math.isfinite(speed) or not .1 <= speed <= 16:
        raise ValueError("Replay speed must be .1..16")
    pipeline = MediaPipeline(pipe)
    await pipeline.start(audio=True)
    try:
        start = time.monotonic()
        for micros, channel, data in read_recording(path):
            await asyncio.sleep(max(0, start + micros / 1000000 / speed - time.monotonic()))
            pipeline.feed(data, channel)
            if pipeline.error:
                raise RuntimeError(pipeline.error)
        await pipeline.finish()
        if pipeline.error:
            raise RuntimeError(pipeline.error)
        return pipeline.status()
    finally:
        await pipeline.close()
