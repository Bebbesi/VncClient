using System.Buffers.Binary;
using System.Text;

namespace Vnc.Protocol;

public static class Encodings
{
    public const int Raw = 0;
    public const int CopyRect = 1;
    public const int Hextile = 5;
    public const int Zrle = 16;
    public const int DesktopSize = -223;

    /// <summary>Private to VncSuite, see <see cref="Protocol.ScreenList"/>.</summary>
    public const int ScreenList = 0x564E4353;
}

public readonly record struct RfbRect(int X, int Y, int Width, int Height);

/// <summary>Big-endian reads over a network stream.</summary>
public sealed class RfbReader(Stream stream)
{
    private readonly byte[] _scratch = new byte[8];

    public byte U8()
    {
        stream.ReadExactly(_scratch, 0, 1);
        return _scratch[0];
    }

    public ushort U16()
    {
        stream.ReadExactly(_scratch, 0, 2);
        return BinaryPrimitives.ReadUInt16BigEndian(_scratch);
    }

    public uint U32()
    {
        stream.ReadExactly(_scratch, 0, 4);
        return BinaryPrimitives.ReadUInt32BigEndian(_scratch);
    }

    public int S32() => (int)U32();

    public void Fill(Span<byte> target) => stream.ReadExactly(target);

    public byte[] Bytes(int count)
    {
        var data = new byte[count];
        stream.ReadExactly(data);
        return data;
    }

    public void Skip(long count)
    {
        var sink = new byte[4096];
        while (count > 0)
        {
            int step = (int)Math.Min(count, sink.Length);
            stream.ReadExactly(sink, 0, step);
            count -= step;
        }
    }

    /// <summary>Reads a u32-length-prefixed Latin-1 string, discarding anything past the limit.</summary>
    public string Text(int limit = 1 << 20)
    {
        uint length = U32();
        int keep = (int)Math.Min(length, (uint)limit);
        var text = Encoding.Latin1.GetString(Bytes(keep));
        Skip(length - (uint)keep);
        return text;
    }
}

/// <summary>Growable big-endian message buffer.</summary>
public sealed class RfbWriter(int capacity = 64)
{
    private byte[] _data = new byte[Math.Max(capacity, 16)];

    public int Length { get; private set; }
    public ReadOnlySpan<byte> Written => _data.AsSpan(0, Length);

    public void Clear() => Length = 0;

    public Span<byte> Take(int count)
    {
        if (Length + count > _data.Length)
            Array.Resize(ref _data, Math.Max(_data.Length * 2, Length + count));
        var span = _data.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public RfbWriter U8(int value) { Take(1)[0] = (byte)value; return this; }
    public RfbWriter U16(int value) { BinaryPrimitives.WriteUInt16BigEndian(Take(2), (ushort)value); return this; }
    public RfbWriter U32(uint value) { BinaryPrimitives.WriteUInt32BigEndian(Take(4), value); return this; }
    public RfbWriter S32(int value) => U32((uint)value);
    public RfbWriter Bytes(ReadOnlySpan<byte> value) { value.CopyTo(Take(value.Length)); return this; }

    public RfbWriter Text(string value)
    {
        var bytes = Encoding.Latin1.GetBytes(value);
        return U32((uint)bytes.Length).Bytes(bytes);
    }

    public RfbWriter Rect(RfbRect r, int encoding) => U16(r.X).U16(r.Y).U16(r.Width).U16(r.Height).S32(encoding);

    public byte[] ToArray() => Written.ToArray();
}
