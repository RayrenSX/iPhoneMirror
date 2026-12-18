// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace IPhoneMirror.App.Services;

// Seekless Matroska, one raw NV12 track and one absolute microsecond
// timestamp per accepted Present, consumed by the bundled FFmpeg.
internal sealed class PreviewRecordingMatroska(Stream stream, uint width, uint height)
{
    private readonly byte[] _prefix = new byte[64];
    private long _last = -1;

    internal Task StartAsync(CancellationToken token)
    {
        using var header = new MemoryStream();
        Element(header, 0x1A45DFA3, Build(ebml =>
        {
            UInt(ebml, 0x4286, 1);
            UInt(ebml, 0x42F7, 1);
            UInt(ebml, 0x42F2, 4);
            UInt(ebml, 0x42F3, 8);
            Element(ebml, 0x4282, Encoding.ASCII.GetBytes("matroska"));
            UInt(ebml, 0x4287, 4);
            UInt(ebml, 0x4285, 2);
        }));
        header.Write(new byte[] {0x18,0x53,0x80,0x67,0x01,0xff,0xff,0xff,0xff,0xff,0xff,0xff});
        Element(header, 0x1549A966, Build(info =>
        {
            UInt(info, 0x2AD7B1, 1000); // one tick = one microsecond
            Element(info, 0x4D80, Encoding.ASCII.GetBytes("Mirract"));
            Element(info, 0x5741, Encoding.ASCII.GetBytes("Mirract"));
        }));
        Element(header, 0x1654AE6B, Build(tracks =>
            Element(tracks, 0xAE, Build(track =>
            {
                UInt(track, 0xD7, 1);
                UInt(track, 0x73C5, 1);
                UInt(track, 0x83, 1);
                UInt(track, 0x9C, 0);
                Element(track, 0x86, Encoding.ASCII.GetBytes("V_MS/VFW/FOURCC"));
                var format = new byte[40];
                BinaryPrimitives.WriteUInt32LittleEndian(format, 40);
                BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(4), width);
                BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(8), height);
                BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(12), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(14), 12);
                Encoding.ASCII.GetBytes("NV12", format.AsSpan(16));
                BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(20), checked(width * height * 3 / 2));
                Element(track, 0x63A2, format);
                Element(track, 0xE0, Build(video =>
                {
                    UInt(video, 0xB0, width);
                    UInt(video, 0xBA, height);
                }));
            }))));
        return stream.WriteAsync(header.ToArray().AsMemory(), token).AsTask();
    }

    internal async Task WriteAsync(long timestampUs, byte[] pixels, CancellationToken token,
        long? endUs = null)
    {
        if (timestampUs <= _last || endUs < timestampUs || pixels.Length != checked(width*height*3/2))
            throw new InvalidDataException("Invalid preview record frame timestamp or size.");
        _last = timestampUs;
        var block = checked((ulong)pixels.Length + 4);
        var element = 1UL + (ulong)SizeWidth(block) + block;
        // The final sample has no following PTS. Give it a BlockDuration
        // through Stop without inventing an extra presentation.
        var group = element + 10UL;
        var cluster = 10UL + (endUs.HasValue ? 1UL + (ulong)SizeWidth(group) + group : element);
        var n = WriteId(_prefix, 0x1F43B675);
        n += WriteSize(_prefix.AsSpan(n), cluster);
        _prefix[n++] = 0xe7;
        _prefix[n++] = 0x88;
        BinaryPrimitives.WriteInt64BigEndian(_prefix.AsSpan(n), timestampUs);
        n += sizeof(long);
        if (endUs is long end)
        {
            _prefix[n++] = 0xa0; // BlockGroup
            n += WriteSize(_prefix.AsSpan(n), group);
            _prefix[n++] = 0x9b; // BlockDuration
            _prefix[n++] = 0x88;
            BinaryPrimitives.WriteInt64BigEndian(_prefix.AsSpan(n), Math.Max(1, end - timestampUs));
            n += sizeof(long);
        }
        _prefix[n++] = endUs.HasValue ? (byte)0xa1 : (byte)0xa3;
        n += WriteSize(_prefix.AsSpan(n), block);
        _prefix[n++] = 0x81;
        _prefix[n++] = 0;
        _prefix[n++] = 0;
        _prefix[n++] = endUs.HasValue ? (byte)0 : (byte)0x80;
        await stream.WriteAsync(_prefix.AsMemory(0, n), token);
        await stream.WriteAsync(pixels.AsMemory(), token);
    }

    private static byte[] Build(Action<MemoryStream> write)
    {
        using var buffer = new MemoryStream();
        write(buffer);
        return buffer.ToArray();
    }

    private static void UInt(Stream stream, uint id, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        var n = WriteId(bytes, value);
        Element(stream, id, bytes[..n]);
    }

    private static void Element(Stream stream, uint id, ReadOnlySpan<byte> value)
    {
        Span<byte> bytes = stackalloc byte[12];
        var n = WriteId(bytes, id);
        n += WriteSize(bytes[n..], (ulong)value.Length);
        stream.Write(bytes[..n]);
        stream.Write(value);
    }

    private static int WriteId(Span<byte> target, uint value)
    {
        var n = value <= 0xff ? 1 : value <= 0xffff ? 2 : value <= 0xffffff ? 3 : 4;
        for (var k = n-1; k >= 0; --k) { target[k] = (byte)value; value >>= 8; }
        return n;
    }

    private static int SizeWidth(ulong size)
    {
        for (var n = 1; n < 9; ++n)
            if (size < (1UL << (7*n))-1) return n;
        throw new ArgumentOutOfRangeException(nameof(size));
    }

    private static int WriteSize(Span<byte> target, ulong size)
    {
        var n = SizeWidth(size);
        for (var k = n-1; k >= 0; --k) { target[k] = (byte)size; size >>= 8; }
        target[0] |= (byte)(0x80 >> (n-1));
        return n;
    }
}
