using System.Buffers.Binary;

namespace IPhoneMirror.App.Services;

// ETW exposes raw HCI events. Forward only the selected link's negotiated SBC media.
internal sealed class BluetoothA2dpSbcReceiver(byte[] targetAddress, Action<byte[]> onAudio)
{
    private readonly Dictionary<(bool Incoming, byte Identifier), ushort> _pendingAvdtp = new();
    private readonly HashSet<(bool Incoming, ushort Cid)> _avdtp = [];
    private readonly Dictionary<bool, Fragment> _fragments = new();
    private ushort? _handle;
    private ushort? _lastSequence;
    private ushort? _mediaCid;
    private uint? _ssrc;

    public void Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
            return;
        byte type = data[3];
        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (declared > data.Length - 8)
            return;
        ReadOnlySpan<byte> packet = data.Slice(8, (int)declared);
        if (type == 2)
        {
            ReadEvent(packet);
            return;
        }
        if (type is not (3 or 4) || _handle is null || packet.Length < 4)
            return;
        bool incoming = type == 3;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        if ((flags & 0x0fff) != _handle || BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]) != packet.Length - 4)
            return;
        int boundary = (flags >> 12) & 3;
        if (boundary == 1)
        {
            if (_fragments.TryGetValue(incoming, out Fragment? fragment) && fragment.Append(packet[4..]))
            {
                _fragments.Remove(incoming);
                ReadL2Cap(incoming, fragment.Cid, fragment.Payload);
            }
            return;
        }
        _fragments.Remove(incoming);
        if (packet.Length < 8)
            return;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]);
        if (length == packet.Length - 8)
            ReadL2Cap(incoming, cid, packet[8..]);
        else if (length > packet.Length - 8 && length <= 4096)
        {
            var fragment = new Fragment(cid, length);
            fragment.Append(packet[8..]);
            _fragments[incoming] = fragment;
        }
    }

    private void ReadEvent(ReadOnlySpan<byte> packet)
    {
        if (packet.Length >= 13 && packet[0] == 0x03 && packet[2] == 0 &&
            packet.Slice(5, 6).SequenceEqual(targetAddress))
        {
            ResetChannels();
            _handle = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(packet[3..]) & 0x0fff);
        }
        if (packet.Length >= 6 && packet[0] == 0x05 &&
            (BinaryPrimitives.ReadUInt16LittleEndian(packet[3..]) & 0x0fff) == _handle)
        {
            _handle = null;
            ResetChannels();
        }
    }

    private void ResetChannels()
    {
        _fragments.Clear();
        _pendingAvdtp.Clear();
        _avdtp.Clear();
        _mediaCid = null;
        _lastSequence = null;
        _ssrc = null;
    }

    private void ReadL2Cap(bool incoming, ushort cid, ReadOnlySpan<byte> payload)
    {
        if (cid == 1)
        {
            for (int offset = 0; offset + 4 <= payload.Length;)
            {
                var command = payload[offset..];
                int length = BinaryPrimitives.ReadUInt16LittleEndian(command[2..]);
                if (length > command.Length - 4)
                    break;
                if (command[0] == 2 && length == 4 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(command[4..]) == 0x0019)
                    _pendingAvdtp[(incoming, command[1])] = BinaryPrimitives.ReadUInt16LittleEndian(command[6..]);
                if (command[0] == 3 && length == 8 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(command[8..]) == 0 &&
                    _pendingAvdtp.Remove((!incoming, command[1]), out ushort requesterCid) &&
                    requesterCid == BinaryPrimitives.ReadUInt16LittleEndian(command[6..]))
                {
                    var responderCid = BinaryPrimitives.ReadUInt16LittleEndian(command[4..]);
                    _avdtp.Add((incoming, requesterCid));
                    _avdtp.Add((!incoming, responderCid));
                }
                offset += 4 + length;
            }
            return;
        }
        if (!_avdtp.Contains((incoming, cid)))
            return;
        if (cid != _mediaCid && payload.Length is >= 2 and <= 20 &&
            (payload[0] & 0x0f) == 0 && (payload[1] & 0x3f) is 7 or 8 or 10)
        {
            _lastSequence = null;
            _ssrc = null;
            if ((payload[1] & 0x3f) != 7)
                _mediaCid = null;
            return;
        }
        if (incoming && (_mediaCid is null || _mediaCid == cid))
            ReadRtpSbc(cid, payload);
    }

    private void ReadRtpSbc(ushort cid, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 17 || (packet[0] >> 6) != 2 || (packet[1] & 0x7f) < 96)
            return;
        int header = 12 + (packet[0] & 15) * 4;
        if ((packet[0] & 0x10) != 0)
        {
            if (header + 4 > packet.Length)
                return;
            header += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(header + 2)..]) * 4;
        }
        int padding = (packet[0] & 0x20) != 0 ? packet[^1] : 0;
        if (header + 4 >= packet.Length - padding)
            return;
        byte info = packet[header];
        if ((info & 0xf0) != 0 || (info & 15) == 0)
            return;
        int count = info & 15;
        var audio = packet[(header + 1)..(packet.Length - padding)];
        if (!IsSbc(audio, count))
            return;
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        if (_ssrc is not null && _ssrc != ssrc)
        {
            _lastSequence = null;
        }
        _ssrc = ssrc;
        _mediaCid = cid;
        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (_lastSequence is ushort prev)
        {
            ushort advance = unchecked((ushort)(sequence - prev));
            if (advance == 0 || advance > 0x8000)
                return;
        }
        _lastSequence = sequence;
        onAudio(audio.ToArray());
    }

    private static bool IsSbc(ReadOnlySpan<byte> data, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!TryReadFrame(data, out var length, out _)) return false;
            data = data[length..];
        }
        return data.IsEmpty;
    }

    internal static double GetDuration(ReadOnlySpan<byte> data)
    {
        double seconds = 0;
        while (TryReadFrame(data, out var length, out var duration))
        {
            seconds += duration;
            data = data[length..];
        }
        return seconds;
    }

    private static bool TryReadFrame(ReadOnlySpan<byte> data, out int length, out double duration)
    {
        length = 0;
        duration = 0;
        if (data.Length < 4 || data[0] != 0x9c) return false;
        int blocks = (((data[1] >> 4) & 3) + 1) * 4;
        int mode = (data[1] >> 2) & 3;
        int channels = mode == 0 ? 1 : 2;
        int bands = (data[1] & 1) == 0 ? 4 : 8;
        int bitpool = data[2];
        if (bitpool < 2 || bitpool > (mode < 2 ? 16 : 32) * bands) return false;
        int audioBits = (mode == 3 ? bands : 0) + blocks * bitpool * (mode == 1 ? 2 : 1);
        length = 4 + bands * channels / 2 + (audioBits + 7) / 8;
        duration = (double)(blocks * bands) / ((data[1] >> 6) switch
        {
            0 => 16000, 1 => 32000, 2 => 44100, _ => 48000,
        });
        return length <= data.Length;
    }

    private sealed class Fragment(ushort cid, int length)
    {
        private int _used;
        public ushort Cid { get; } = cid;
        public byte[] Payload { get; } = new byte[length];
        public bool Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > Payload.Length - _used)
                return false;
            bytes.CopyTo(Payload.AsSpan(_used));
            _used += bytes.Length;
            return _used == Payload.Length;
        }
    }
}
