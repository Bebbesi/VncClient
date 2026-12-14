using System.Runtime.InteropServices;

namespace Vnc.Host;

public sealed record Monitor(string Label, int Left, int Top, int Width, int Height);

/// <summary>Captures one monitor, or the whole virtual desktop, including the mouse cursor.</summary>
public sealed class GdiScreen : IScreenSelector, IDisposable
{
    private int? _monitor;
    private IReadOnlyList<Monitor> _monitors = [];
    private nint _memoryDc, _bitmap, _previous, _bits;

    public int Left { get; private set; }
    public int Top { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public uint[] Pixels { get; private set; } = [];

    public IReadOnlyList<string> Screens { get; private set; } = [];
    public int Current => _monitor is int index && index < _monitors.Count ? index : -1;
    public bool CanShowAll => true;

    /// <param name="monitor">Index into <see cref="Monitors"/>, or null for all of them.</param>
    public GdiScreen(int? monitor = null)
    {
        _monitor = monitor;
        Refresh();
    }

    public void Select(int index)
    {
        _monitor = index < 0 ? null : index;
        Refresh();
    }

    /// <summary>The monitors from left to right, which is the order they are numbered in.</summary>
    public static IReadOnlyList<Monitor> Monitors()
    {
        var found = new List<Monitor>();
        Native.EnumDisplayMonitors(0, 0, (nint _, nint _, ref Native.RECT r, nint _) =>
        {
            found.Add(new Monitor("", r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
            return true;
        }, 0);
        return found.OrderBy(m => m.Left).ThenBy(m => m.Top)
            .Select((m, i) => m with { Label = $"Display {i + 1} ({m.Width} x {m.Height})" })
            .ToArray();
    }

    private void Refresh()
    {
        int left = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        int top = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        int width = Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN);
        int height = Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN);
        var monitors = Monitors();
        if (!monitors.SequenceEqual(_monitors))
        {
            _monitors = monitors;
            Screens = monitors.Select(m => m.Label).ToArray();
        }
        if (_monitor is int index && index < monitors.Count)
            (left, top, width, height) = (monitors[index].Left, monitors[index].Top, monitors[index].Width, monitors[index].Height);

        Left = left;
        Top = top;
        if (width == Width && height == Height) return;
        if (width <= 0 || height <= 0) return;

        Release();
        nint screen = Native.GetDC(0);
        try
        {
            var header = new Native.BITMAPINFOHEADER
            {
                Size = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                Width = width,
                Height = -height, // top-down rows
                Planes = 1,
                BitCount = 32,
            };
            _memoryDc = Native.CreateCompatibleDC(screen);
            _bitmap = Native.CreateDIBSection(screen, ref header, 0, out _bits, 0, 0);
            if (_bitmap == 0) throw new InvalidOperationException("Could not allocate the capture buffer.");
            _previous = Native.SelectObject(_memoryDc, _bitmap);
            Width = width;
            Height = height;
            Pixels = new uint[width * height];
        }
        finally
        {
            Native.ReleaseDC(0, screen);
        }
    }

    public unsafe void Capture()
    {
        Refresh();
        nint screen = Native.GetDC(0);
        try
        {
            // Fails while the secure desktop is showing; the last good frame is kept.
            if (!Native.BitBlt(_memoryDc, 0, 0, Width, Height, screen, Left, Top, Native.SRCCOPY))
                return;
        }
        finally
        {
            Native.ReleaseDC(0, screen);
        }
        DrawCursor();
        Native.GdiFlush();
        new ReadOnlySpan<uint>((void*)_bits, Pixels.Length).CopyTo(Pixels);
    }

    private void DrawCursor()
    {
        var info = new Native.CURSORINFO { Size = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref info) || (info.Flags & 1) == 0 || !Native.GetIconInfo(info.Cursor, out var icon))
            return;
        Native.DrawIconEx(_memoryDc, info.Position.X - Left - icon.HotspotX, info.Position.Y - Top - icon.HotspotY,
            info.Cursor, 0, 0, 0, 0, 3);
        if (icon.Mask != 0) Native.DeleteObject(icon.Mask);
        if (icon.Color != 0) Native.DeleteObject(icon.Color);
    }

    private void Release()
    {
        if (_memoryDc == 0) return;
        Native.SelectObject(_memoryDc, _previous);
        Native.DeleteObject(_bitmap);
        Native.DeleteDC(_memoryDc);
        _memoryDc = _bitmap = 0;
        Width = Height = 0;
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~GdiScreen() => Release();
}
