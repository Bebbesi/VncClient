using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Vnc.Protocol;

/// <summary>
/// Encodes framebuffer rectangles for one connection. The ZRLE zlib stream lives as long
/// as the connection, so an instance must not be shared between clients.
/// </summary>
public sealed class FrameEncoder : IDisposable
{
    private readonly MemoryStream _compressed = new();
    private readonly ZLibStream _zlib;
    private readonly RfbWriter _tiles = new(1 << 16);
    private readonly uint[] _tile = new uint[64 * 64];
    private readonly Dictionary<uint, int> _palette = new(128);
    private readonly List<uint> _colors = new(128);

    public PixelConverter Converter { get; set; } = new(PixelFormat.Bgrx32);

    public FrameEncoder() => _zlib = new ZLibStream(_compressed, CompressionLevel.Fastest, leaveOpen: true);

    public void Write(RfbWriter w, uint[] frame, int stride, RfbRect r, int encoding)
    {
        w.Rect(r, encoding);
        switch (encoding)
        {
            case Encodings.Zrle: WriteZrle(w, frame, stride, r); break;
            case Encodings.Hextile: WriteHextile(w, frame, stride, r); break;
            default: WriteRaw(w, frame, stride, r); break;
        }
    }

    private void WriteRaw(RfbWriter w, uint[] frame, int stride, RfbRect r)
    {
        for (int y = r.Y; y < r.Y + r.Height; y++)
        {
            var row = frame.AsSpan(y * stride + r.X, r.Width);
            if (Converter.IsNative)
                w.Bytes(MemoryMarshal.AsBytes(row));
            else
                foreach (uint pixel in row)
                    Converter.Put(w, Converter.ToWire(pixel));
        }
    }

    private void Load(uint[] frame, int stride, int x, int y, int width, int height)
    {
        for (int row = 0; row < height; row++)
        {
            var source = frame.AsSpan((y + row) * stride + x, width);
            for (int col = 0; col < width; col++)
                _tile[row * width + col] = Converter.ToWire(source[col]);
        }
    }

    private void WriteZrle(RfbWriter w, uint[] frame, int stride, RfbRect r)
    {
        _tiles.Clear();
        for (int y = r.Y; y < r.Y + r.Height; y += 64)
        for (int x = r.X; x < r.X + r.Width; x += 64)
        {
            int width = Math.Min(64, r.X + r.Width - x);
            int height = Math.Min(64, r.Y + r.Height - y);
            Load(frame, stride, x, y, width, height);
            WriteZrleTile(width, height);
        }

        _zlib.Write(_tiles.Written);
        _zlib.Flush();
        w.U32((uint)_compressed.Length);
        w.Bytes(_compressed.GetBuffer().AsSpan(0, (int)_compressed.Length));
        _compressed.SetLength(0);
    }

    private int RunAt(ReadOnlySpan<uint> pixels, int start)
    {
        int end = start + 1;
        while (end < pixels.Length && pixels[end] == pixels[start]) end++;
        return end - start;
    }

    private void WriteZrleTile(int width, int height)
    {
        int count = width * height, size = Converter.CompactSize;
        ReadOnlySpan<uint> pixels = _tile.AsSpan(0, count);

        _palette.Clear();
        _colors.Clear();
        bool usePalette = true;
        int plainRle = 0, paletteRle = 0;
        for (int i = 0; i < count;)
        {
            uint color = pixels[i];
            int run = RunAt(pixels, i);
            i += run;
            plainRle += size + (run - 1) / 255 + 1;
            paletteRle += run == 1 ? 1 : 2 + (run - 1) / 255;
            if (usePalette && !_palette.ContainsKey(color))
            {
                if (_colors.Count == 127) usePalette = false;
                else
                {
                    _palette[color] = _colors.Count;
                    _colors.Add(color);
                }
            }
        }

        if (usePalette && _colors.Count == 1)
        {
            _tiles.U8(1);
            Converter.PutCompact(_tiles, _colors[0]);
            return;
        }

        int bits = _colors.Count <= 2 ? 1 : _colors.Count <= 4 ? 2 : 4;
        int raw = count * size;
        int packed = usePalette && _colors.Count <= 16
            ? _colors.Count * size + (width * bits + 7) / 8 * height
            : int.MaxValue;
        int indexed = usePalette ? _colors.Count * size + paletteRle : int.MaxValue;
        int best = Math.Min(Math.Min(raw, plainRle), Math.Min(packed, indexed));

        if (best == packed)
        {
            _tiles.U8(_colors.Count);
            foreach (uint c in _colors) Converter.PutCompact(_tiles, c);
            for (int y = 0; y < height; y++)
            {
                int acc = 0, filled = 0;
                for (int x = 0; x < width; x++)
                {
                    acc = acc << bits | _palette[pixels[y * width + x]];
                    filled += bits;
                    if (filled == 8)
                    {
                        _tiles.U8(acc);
                        acc = filled = 0;
                    }
                }
                if (filled > 0) _tiles.U8(acc << (8 - filled));
            }
        }
        else if (best == indexed)
        {
            _tiles.U8(128 + _colors.Count);
            foreach (uint c in _colors) Converter.PutCompact(_tiles, c);
            for (int i = 0; i < count;)
            {
                int index = _palette[pixels[i]];
                int run = RunAt(pixels, i);
                i += run;
                if (run == 1) _tiles.U8(index);
                else
                {
                    _tiles.U8(index | 128);
                    WriteRunLength(run);
                }
            }
        }
        else if (best == plainRle)
        {
            _tiles.U8(128);
            for (int i = 0; i < count;)
            {
                int run = RunAt(pixels, i);
                Converter.PutCompact(_tiles, pixels[i]);
                WriteRunLength(run);
                i += run;
            }
        }
        else
        {
            _tiles.U8(0);
            foreach (uint c in pixels) Converter.PutCompact(_tiles, c);
        }
    }

    private void WriteRunLength(int run)
    {
        for (run -= 1; run >= 255; run -= 255)
            _tiles.U8(255);
        _tiles.U8(run);
    }

    private void WriteHextile(RfbWriter w, uint[] frame, int stride, RfbRect r)
    {
        const int Raw = 1, Background = 2, Foreground = 4, AnySubrects = 8, Coloured = 16;
        Span<bool> covered = stackalloc bool[256];
        var subrects = new List<(uint Color, int X, int Y, int W, int H)>(256);

        for (int ty = r.Y; ty < r.Y + r.Height; ty += 16)
        for (int tx = r.X; tx < r.X + r.Width; tx += 16)
        {
            int width = Math.Min(16, r.X + r.Width - tx);
            int height = Math.Min(16, r.Y + r.Height - ty);
            Load(frame, stride, tx, ty, width, height);

            uint background = _tile[0];
            covered.Clear();
            subrects.Clear();
            uint? single = null;
            bool mixed = false;

            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                uint color = _tile[y * width + x];
                if (color == background || covered[y * width + x]) continue;

                int w2 = 1;
                while (x + w2 < width && !covered[y * width + x + w2] && _tile[y * width + x + w2] == color) w2++;
                int h2 = 1;
                while (y + h2 < height && RowMatches((y + h2) * width + x, w2, color, covered)) h2++;
                for (int yy = y; yy < y + h2; yy++)
                    covered.Slice(yy * width + x, w2).Fill(true);

                single ??= color;
                mixed |= single != color;
                subrects.Add((color, x, y, w2, h2));
            }

            int bpp = Converter.Format.BytesPerPixel;
            int encoded = bpp + 1 + subrects.Count * (mixed ? bpp + 2 : 2);
            if (subrects.Count > 255 || encoded >= width * height * bpp)
            {
                w.U8(Raw);
                for (int i = 0; i < width * height; i++) Converter.Put(w, _tile[i]);
                continue;
            }

            int flags = Background;
            if (subrects.Count > 0) flags |= AnySubrects | (mixed ? Coloured : Foreground);
            w.U8(flags);
            Converter.Put(w, background);
            if (subrects.Count == 0) continue;
            if (!mixed) Converter.Put(w, single!.Value);
            w.U8(subrects.Count);
            foreach (var s in subrects)
            {
                if (mixed) Converter.Put(w, s.Color);
                w.U8(s.X << 4 | s.Y);
                w.U8((s.W - 1) << 4 | (s.H - 1));
            }
        }
    }

    private bool RowMatches(int start, int length, uint color, ReadOnlySpan<bool> covered)
    {
        for (int i = start; i < start + length; i++)
            if (covered[i] || _tile[i] != color)
                return false;
        return true;
    }

    public void Dispose()
    {
        _zlib.Dispose();
        _compressed.Dispose();
    }
}
