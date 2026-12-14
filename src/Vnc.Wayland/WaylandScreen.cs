using System.Runtime.InteropServices;
using Vnc.Host;

namespace Vnc.Wayland;

/// <summary>Captures one output with wlr-screencopy, including the pointer.</summary>
public sealed class WaylandScreen : IScreenSelector, IDisposable
{
    private const uint Argb8888 = 0, Xrgb8888 = 1;
    private const uint Xbgr8888 = 0x34324258, Abgr8888 = 0x34324241;
    private const uint Xrgb2101010 = 0x30335258, Argb2101010 = 0x30335241;
    private const uint Xbgr2101010 = 0x30334258, Abgr2101010 = 0x30334241;
    private const uint Rgb888 = 0x34324752, Bgr888 = 0x34324742;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private sealed class Frame : IDisposable
    {
        public readonly ManualResetEvent Described = new(false), Finished = new(false);
        public uint Format;
        public int Width, Height, Stride;
        public bool Inverted, Ready;

        public void Dispose()
        {
            Described.Dispose();
            Finished.Dispose();
        }
    }

    private readonly WaylandSession _session;
    private readonly uint _manager, _version;
    private string? _wanted;
    private ISharedMemory? _memory;
    private uint _buffer;
    private (uint Format, int Width, int Height, int Stride) _layout;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public uint[] Pixels { get; private set; } = [];

    /// <summary>The output being captured.</summary>
    public Output Output { get; private set; }

    /// <summary>The wl_shm format of the last frame, for diagnostics.</summary>
    public uint Format => _layout.Format;

    /// <param name="outputName">For example DP-1; null picks the first output.</param>
    public WaylandScreen(WaylandSession session, string? outputName)
    {
        _session = session;
        _wanted = outputName;
        _version = Math.Min(3, session.Version("zwlr_screencopy_manager_v1"));
        _manager = session.Bind("zwlr_screencopy_manager_v1", 3, null);
        _ = session.Shm;
        Output = Choose();
        if (_wanted is not null && Output.Name != _wanted)
            throw new WaylandException($"There is no output named {_wanted}.");
        Capture();
        if (Width == 0)
            throw new WaylandException($"The compositor did not deliver a picture of {Output.Name}. " +
                                       "Check that screen capture is permitted.");
    }

    /// <summary>Outputs from left to right, which is the order they are numbered in.</summary>
    private Output[] Ordered() => _session.Outputs.OrderBy(o => o.X).ThenBy(o => o.Y).ToArray();

    public IReadOnlyList<string> Screens => Ordered().Select(o => o.ToString()).ToArray();
    public int Current => Array.IndexOf(Ordered(), Output);
    public bool CanShowAll => false;

    public void Select(int index)
    {
        var outputs = Ordered();
        if (index < 0 || index >= outputs.Length) return;
        Output = outputs[index];
        _wanted = Output.Name;
    }

    private Output Choose()
    {
        var outputs = _session.Outputs;
        return outputs.FirstOrDefault(o => o.Name == _wanted) ?? outputs.FirstOrDefault()
               ?? throw new WaylandException("The compositor has no outputs.");
    }

    public void Capture()
    {
        var outputs = _session.Outputs;
        if (outputs.Count == 0) return; // every monitor unplugged: keep the last picture
        if (!outputs.Contains(Output)) Output = Choose();

        var connection = _session.Connection;
        var frame = new Frame();
        uint id = connection.Create("zwlr_screencopy_frame_v1", e =>
        {
            switch (e.Opcode)
            {
                case 0: // buffer
                    frame.Format = e.UInt();
                    frame.Width = e.Int();
                    frame.Height = e.Int();
                    frame.Stride = e.Int();
                    if (_version < 3) frame.Described.Set();
                    break;
                case 1:
                    frame.Inverted = (e.UInt() & 1) != 0;
                    break;
                case 2:
                    frame.Ready = true;
                    frame.Finished.Set();
                    break;
                case 3: // failed
                    frame.Described.Set();
                    frame.Finished.Set();
                    break;
                case 6: // buffer_done
                    frame.Described.Set();
                    break;
            }
        }, _manager, 0, Connection.NewId, 1 /* with cursor */, Output.Id);

        try
        {
            // A failed or slow frame leaves the previous picture in place.
            if (!connection.Wait(frame.Described, Timeout) || frame.Width <= 0 || frame.Height <= 0) return;
            Allocate(frame);
            connection.Send(id, 0, _buffer);
            if (!connection.Wait(frame.Finished, Timeout) || !frame.Ready) return;
            Convert(frame);
        }
        finally
        {
            connection.Send(id, 1);
        }
    }

    private void Allocate(Frame frame)
    {
        var layout = (frame.Format, frame.Width, frame.Height, frame.Stride);
        if (_memory is not null && layout == _layout) return;
        ReleaseBuffer();

        if (frame.Width > 16384 || frame.Height > 16384 || frame.Stride < frame.Width * BytesPerPixel(frame.Format))
            throw new WaylandException("The compositor described an impossible buffer.");
        int size = frame.Stride * frame.Height;
        _memory = _session.Platform.CreateSharedMemory(size);
        var connection = _session.Connection;
        uint pool = connection.Create("wl_shm_pool", null, _session.Shm, 0,
            Connection.NewId, new Descriptor(_memory.Fd), size);
        _buffer = connection.Create("wl_buffer", null, pool, 0,
            Connection.NewId, 0, frame.Width, frame.Height, frame.Stride, frame.Format);
        connection.Send(pool, 1); // the buffer keeps the memory alive
        _layout = layout;
    }

    private void ReleaseBuffer()
    {
        if (_memory is null) return;
        if (_session.Connection.Failure is null) _session.Connection.Send(_buffer, 0);
        _memory.Dispose();
        _memory = null;
    }

    private static int BytesPerPixel(uint format) => format switch
    {
        Argb8888 or Xrgb8888 or Xbgr8888 or Abgr8888 or Xrgb2101010 or Argb2101010 or Xbgr2101010 or Abgr2101010 => 4,
        Rgb888 or Bgr888 => 3,
        _ => throw new WaylandException($"Unsupported screen pixel format 0x{format:X8}."),
    };

    private void Convert(Frame frame)
    {
        var (width, height) = (frame.Width, frame.Height);
        bool sideways = (Output.Transform & 1) != 0;
        var size = sideways ? (height, width) : (width, height);
        if (size != (Width, Height))
        {
            (Width, Height) = size;
            Pixels = new uint[Width * Height];
        }

        ReadOnlySpan<byte> bytes = _memory!.Bytes;
        int transform = Output.Transform;
        var row = new uint[width];
        for (int y = 0; y < height; y++)
        {
            int source = frame.Inverted ? height - 1 - y : y;
            ReadRow(bytes.Slice(source * frame.Stride, width * BytesPerPixel(frame.Format)), frame.Format, row);
            if (transform == 0)
                row.CopyTo(Pixels.AsSpan(y * Width, width));
            else
                for (int x = 0; x < width; x++)
                {
                    var (tx, ty) = Place(transform, x, y, width, height);
                    Pixels[ty * Width + tx] = row[x];
                }
        }
    }

    /// <summary>
    /// Where a buffer pixel belongs on screen. The buffer holds the picture as the panel scans it
    /// out, so the output transform is undone here.
    /// </summary>
    internal static (int X, int Y) Place(int transform, int x, int y, int width, int height) => transform switch
    {
        1 => (height - 1 - y, x),
        2 => (width - 1 - x, height - 1 - y),
        3 => (y, width - 1 - x),
        4 => (width - 1 - x, y),
        5 => (y, x),
        6 => (x, height - 1 - y),
        7 => (height - 1 - y, width - 1 - x),
        _ => (x, y),
    };

    private static void ReadRow(ReadOnlySpan<byte> bytes, uint format, uint[] row)
    {
        if (format is Rgb888 or Bgr888)
        {
            for (int x = 0; x < row.Length; x++)
            {
                uint a = bytes[x * 3], g = bytes[x * 3 + 1], c = bytes[x * 3 + 2];
                row[x] = format == Rgb888 ? c << 16 | g << 8 | a : a << 16 | g << 8 | c;
            }
            return;
        }

        var words = MemoryMarshal.Cast<byte, uint>(bytes);
        switch (format)
        {
            case Argb8888 or Xrgb8888:
                for (int x = 0; x < row.Length; x++) row[x] = words[x] & 0x00FFFFFF;
                break;
            case Abgr8888 or Xbgr8888:
                for (int x = 0; x < row.Length; x++)
                {
                    uint v = words[x];
                    row[x] = (v & 0xFF) << 16 | v & 0xFF00 | v >> 16 & 0xFF;
                }
                break;
            case Argb2101010 or Xrgb2101010:
                for (int x = 0; x < row.Length; x++)
                {
                    uint v = words[x];
                    row[x] = (v >> 22 & 0xFF) << 16 | (v >> 12 & 0xFF) << 8 | v >> 2 & 0xFF;
                }
                break;
            default:
                for (int x = 0; x < row.Length; x++)
                {
                    uint v = words[x];
                    row[x] = (v >> 2 & 0xFF) << 16 | (v >> 12 & 0xFF) << 8 | v >> 22 & 0xFF;
                }
                break;
        }
    }

    public void Dispose() => ReleaseBuffer();
}
