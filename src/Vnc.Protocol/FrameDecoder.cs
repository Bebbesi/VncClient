using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Vnc.Protocol;

/// <summary>Decodes server rectangles into a 0x00RRGGBB framebuffer.</summary>
public sealed class FrameDecoder : IDisposable
{
    private readonly PixelConverter _converter;
    private readonly ChunkStream _chunks = new();
    private readonly ZLibStream _zlib;
    private readonly uint[] _palette = new uint[128];
    private readonly uint[] _tile = new uint[64 * 64];
    private readonly byte[] _buffer = new byte[4];
    private readonly byte[] _inflated = new byte[1 << 16];
    private int _inflatedStart, _inflatedEnd;

    public FrameDecoder(PixelFormat format)
    {
        _converter = new PixelConverter(format);
        _zlib = new ZLibStream(_chunks, CompressionMode.Decompress);
    }

    public void Decode(RfbReader reader, int encoding, RfbRect r, uint[] frame, int stride)
    {
        switch (encoding)
        {
            case Encodings.Raw: Raw(reader, r, frame, stride); break;
            case Encodings.CopyRect: CopyRect(reader, r, frame, stride); break;
            case Encodings.Hextile: Hextile(reader, r, frame, stride); break;
            case Encodings.Zrle: Zrle(reader, r, frame, stride); break;
            default: throw new InvalidDataException($"Server used an encoding that was not requested ({encoding}).");
        }
    }

    private void Raw(RfbReader reader, RfbRect r, uint[] frame, int stride)
    {
        int bpp = _converter.Format.BytesPerPixel;
        var line = _converter.IsNative ? null : new byte[r.Width * bpp];
        for (int y = r.Y; y < r.Y + r.Height; y++)
        {
            var row = frame.AsSpan(y * stride + r.X, r.Width);
            if (line is null)
            {
                reader.Fill(MemoryMarshal.AsBytes(row));
                continue;
            }
            reader.Fill(line);
            for (int x = 0; x < r.Width; x++)
                row[x] = _converter.FromWire(_converter.Get(line.AsSpan(x * bpp)));
        }
    }

    private static void CopyRect(RfbReader reader, RfbRect r, uint[] frame, int stride)
    {
        int sx = reader.U16(), sy = reader.U16();
        if (sx + r.Width > stride || (sy + r.Height) * stride > frame.Length)
            throw new InvalidDataException("CopyRect source is outside the framebuffer.");
        // Walk away from the overlap so that rows are read before they are overwritten.
        bool backwards = sy < r.Y;
        for (int i = 0; i < r.Height; i++)
        {
            int row = backwards ? r.Height - 1 - i : i;
            frame.AsSpan((sy + row) * stride + sx, r.Width).CopyTo(frame.AsSpan((r.Y + row) * stride + r.X, r.Width));
        }
    }

    private static void Fill(uint[] frame, int stride, int x, int y, int width, int height, uint color)
    {
        for (int row = y; row < y + height; row++)
            frame.AsSpan(row * stride + x, width).Fill(color);
    }

    private uint Pixel(RfbReader reader)
    {
        var span = _buffer.AsSpan(0, _converter.Format.BytesPerPixel);
        reader.Fill(span);
        return _converter.FromWire(_converter.Get(span));
    }

    private void Hextile(RfbReader reader, RfbRect r, uint[] frame, int stride)
    {
        uint background = 0, foreground = 0;
        for (int ty = r.Y; ty < r.Y + r.Height; ty += 16)
        for (int tx = r.X; tx < r.X + r.Width; tx += 16)
        {
            int width = Math.Min(16, r.X + r.Width - tx);
            int height = Math.Min(16, r.Y + r.Height - ty);
            int flags = reader.U8();
            if ((flags & 1) != 0)
            {
                Raw(reader, new RfbRect(tx, ty, width, height), frame, stride);
                continue;
            }
            if ((flags & 2) != 0) background = Pixel(reader);
            if ((flags & 4) != 0) foreground = Pixel(reader);
            Fill(frame, stride, tx, ty, width, height, background);
            if ((flags & 8) == 0) continue;

            for (int n = reader.U8(); n > 0; n--)
            {
                uint color = (flags & 16) != 0 ? Pixel(reader) : foreground;
                int xy = reader.U8(), wh = reader.U8();
                int x = xy >> 4, y = xy & 15, w = (wh >> 4) + 1, h = (wh & 15) + 1;
                if (x + w > width || y + h > height)
                    throw new InvalidDataException("Hextile subrectangle is outside its tile.");
                Fill(frame, stride, tx + x, ty + y, w, h, color);
            }
        }
    }

    // Inflating in blocks matters: a zlib call per pixel is two orders of magnitude slower.
    private ReadOnlySpan<byte> ZBytes(int count)
    {
        if (_inflatedEnd - _inflatedStart < count)
        {
            _inflated.AsSpan(_inflatedStart, _inflatedEnd - _inflatedStart).CopyTo(_inflated);
            _inflatedEnd -= _inflatedStart;
            _inflatedStart = 0;
            while (_inflatedEnd < count)
            {
                int n = _zlib.Read(_inflated, _inflatedEnd, _inflated.Length - _inflatedEnd);
                if (n == 0) throw new InvalidDataException("ZRLE data ended early.");
                _inflatedEnd += n;
            }
        }
        _inflatedStart += count;
        return _inflated.AsSpan(_inflatedStart - count, count);
    }

    private int ZByte() => ZBytes(1)[0];

    private uint ZPixel() => Expand(ZBytes(_converter.CompactSize));

    private uint Expand(ReadOnlySpan<byte> pixel)
    {
        uint value = _converter.GetCompact(pixel);
        return _converter.IsNative ? value : _converter.FromWire(value);
    }

    private int ZRunLength()
    {
        int length = 1, b;
        do
        {
            b = ZByte();
            length += b;
            if (length > 64 * 64) throw new InvalidDataException("ZRLE run is longer than a tile.");
        } while (b == 255);
        return length;
    }

    private void Zrle(RfbReader reader, RfbRect r, uint[] frame, int stride)
    {
        uint length = reader.U32();
        if (length > 64 << 20) throw new InvalidDataException("ZRLE block is implausibly large.");
        _chunks.Append(reader.Bytes((int)length));

        for (int ty = r.Y; ty < r.Y + r.Height; ty += 64)
        for (int tx = r.X; tx < r.X + r.Width; tx += 64)
        {
            int width = Math.Min(64, r.X + r.Width - tx);
            int height = Math.Min(64, r.Y + r.Height - ty);
            ZrleTile(width, height);
            for (int row = 0; row < height; row++)
                _tile.AsSpan(row * width, width).CopyTo(frame.AsSpan((ty + row) * stride + tx, width));
        }
    }

    private void ZrleTile(int width, int height)
    {
        int count = width * height;
        int type = ZByte();
        bool rle = (type & 128) != 0;
        int colors = type & 127;

        for (int i = 0; i < colors; i++) _palette[i] = ZPixel();

        if (!rle && colors == 0)
        {
            int size = _converter.CompactSize;
            var data = ZBytes(count * size);
            for (int i = 0; i < count; i++)
                _tile[i] = Expand(data.Slice(i * size, size));
        }
        else if (!rle && colors == 1)
        {
            _tile.AsSpan(0, count).Fill(_palette[0]);
        }
        else if (!rle)
        {
            if (colors > 16) throw new InvalidDataException("Invalid ZRLE tile type.");
            int bits = colors <= 2 ? 1 : colors <= 4 ? 2 : 4;
            for (int y = 0; y < height; y++)
            {
                int acc = 0, left = 0;
                for (int x = 0; x < width; x++)
                {
                    if (left == 0)
                    {
                        acc = ZByte();
                        left = 8;
                    }
                    left -= bits;
                    _tile[y * width + x] = _palette[acc >> left & ((1 << bits) - 1)];
                }
            }
        }
        else
        {
            for (int i = 0; i < count;)
            {
                uint color;
                int run;
                if (colors == 0)
                {
                    color = ZPixel();
                    run = ZRunLength();
                }
                else
                {
                    int index = ZByte();
                    color = _palette[index & 127];
                    run = (index & 128) != 0 ? ZRunLength() : 1;
                }
                if (run > count - i) throw new InvalidDataException("ZRLE run overflows its tile.");
                _tile.AsSpan(i, run).Fill(color);
                i += run;
            }
        }
    }

    public void Dispose() => _zlib.Dispose();

    /// <summary>Feeds successive compressed blocks to one long-lived inflater.</summary>
    private sealed class ChunkStream : Stream
    {
        private byte[] _data = [];
        private int _position;

        public void Append(byte[] block)
        {
            int left = _data.Length - _position;
            if (left > 0)
            {
                var merged = new byte[left + block.Length];
                _data.AsSpan(_position).CopyTo(merged);
                block.CopyTo(merged, left);
                block = merged;
            }
            _data = block;
            _position = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, _data.Length - _position);
            _data.AsSpan(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
