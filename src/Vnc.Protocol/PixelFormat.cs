using System.Buffers.Binary;

namespace Vnc.Protocol;

public sealed record PixelFormat(
    byte BitsPerPixel, byte Depth, bool BigEndian, bool TrueColor,
    ushort RedMax, ushort GreenMax, ushort BlueMax,
    byte RedShift, byte GreenShift, byte BlueShift)
{
    public static readonly PixelFormat Bgrx32 = new(32, 24, false, true, 255, 255, 255, 16, 8, 0);
    public static readonly PixelFormat Rgb565 = new(16, 16, false, true, 31, 63, 31, 11, 5, 0);
    public static readonly PixelFormat Bgr233 = new(8, 8, false, true, 7, 7, 3, 0, 3, 6);

    public int BytesPerPixel => BitsPerPixel / 8;

    public void Write(Span<byte> d)
    {
        d[..16].Clear();
        d[0] = BitsPerPixel;
        d[1] = Depth;
        d[2] = BigEndian ? (byte)1 : (byte)0;
        d[3] = TrueColor ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(d[4..], RedMax);
        BinaryPrimitives.WriteUInt16BigEndian(d[6..], GreenMax);
        BinaryPrimitives.WriteUInt16BigEndian(d[8..], BlueMax);
        d[10] = RedShift;
        d[11] = GreenShift;
        d[12] = BlueShift;
    }

    public static PixelFormat Read(ReadOnlySpan<byte> d)
    {
        var f = new PixelFormat(d[0], d[1], d[2] != 0, d[3] != 0,
            BinaryPrimitives.ReadUInt16BigEndian(d[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(d[6..]),
            BinaryPrimitives.ReadUInt16BigEndian(d[8..]),
            d[10], d[11], d[12]);
        if (f.BitsPerPixel is not (8 or 16 or 32))
            throw new InvalidDataException($"Unsupported pixel size: {f.BitsPerPixel} bits.");
        if (f.TrueColor && (f.RedMax == 0 || f.GreenMax == 0 || f.BlueMax == 0 ||
                            f.RedShift >= f.BitsPerPixel || f.GreenShift >= f.BitsPerPixel || f.BlueShift >= f.BitsPerPixel))
            throw new InvalidDataException("Invalid true-colour pixel format.");
        return f;
    }
}

/// <summary>Converts between the internal 0x00RRGGBB layout and a negotiated wire format.</summary>
public sealed class PixelConverter
{
    private readonly uint[] _red = new uint[256], _green = new uint[256], _blue = new uint[256];
    private readonly bool _compactHigh;

    public PixelFormat Format { get; }
    public bool IsNative { get; }

    /// <summary>Size of a ZRLE CPIXEL: three bytes for most 32-bit formats.</summary>
    public int CompactSize { get; }

    public PixelConverter(PixelFormat format)
    {
        Format = format;
        IsNative = format with { Depth = 24 } == PixelFormat.Bgrx32;
        for (uint i = 0; i < 256; i++)
        {
            _red[i] = (i * format.RedMax + 127) / 255 << format.RedShift;
            _green[i] = (i * format.GreenMax + 127) / 255 << format.GreenShift;
            _blue[i] = (i * format.BlueMax + 127) / 255 << format.BlueShift;
        }

        CompactSize = format.BytesPerPixel;
        if (format.BitsPerPixel == 32 && format.Depth <= 24)
        {
            ulong mask = (ulong)format.RedMax << format.RedShift
                       | (ulong)format.GreenMax << format.GreenShift
                       | (ulong)format.BlueMax << format.BlueShift;
            if (mask <= 0x00FFFFFF)
                CompactSize = 3;
            else if ((mask & 0xFF) == 0 && mask <= 0xFFFFFFFF)
            {
                CompactSize = 3;
                _compactHigh = true;
            }
        }
    }

    public uint ToWire(uint rgb) => _red[rgb >> 16 & 0xFF] | _green[rgb >> 8 & 0xFF] | _blue[rgb & 0xFF];

    public uint FromWire(uint value)
    {
        var f = Format;
        uint r = (value >> f.RedShift & f.RedMax) * 255 / f.RedMax;
        uint g = (value >> f.GreenShift & f.GreenMax) * 255 / f.GreenMax;
        uint b = (value >> f.BlueShift & f.BlueMax) * 255 / f.BlueMax;
        return r << 16 | g << 8 | b;
    }

    public void Put(RfbWriter w, uint value)
    {
        switch (Format.BytesPerPixel)
        {
            case 1:
                w.U8((int)value);
                break;
            case 2:
                if (Format.BigEndian) BinaryPrimitives.WriteUInt16BigEndian(w.Take(2), (ushort)value);
                else BinaryPrimitives.WriteUInt16LittleEndian(w.Take(2), (ushort)value);
                break;
            default:
                if (Format.BigEndian) BinaryPrimitives.WriteUInt32BigEndian(w.Take(4), value);
                else BinaryPrimitives.WriteUInt32LittleEndian(w.Take(4), value);
                break;
        }
    }

    public uint Get(ReadOnlySpan<byte> s) => Format.BytesPerPixel switch
    {
        1 => s[0],
        2 => Format.BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s),
        _ => Format.BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s),
    };

    public void PutCompact(RfbWriter w, uint value)
    {
        if (CompactSize != 3)
        {
            Put(w, value);
            return;
        }
        if (_compactHigh) value >>= 8;
        var d = w.Take(3);
        if (Format.BigEndian)
        {
            d[0] = (byte)(value >> 16);
            d[1] = (byte)(value >> 8);
            d[2] = (byte)value;
        }
        else
        {
            d[0] = (byte)value;
            d[1] = (byte)(value >> 8);
            d[2] = (byte)(value >> 16);
        }
    }

    public uint GetCompact(ReadOnlySpan<byte> s)
    {
        if (CompactSize != 3) return Get(s);
        uint value = Format.BigEndian
            ? (uint)(s[0] << 16 | s[1] << 8 | s[2])
            : (uint)(s[0] | s[1] << 8 | s[2] << 16);
        return _compactHigh ? value << 8 : value;
    }
}
