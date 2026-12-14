using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Vnc.Protocol;

namespace Vnc.Host;

/// <summary>One connected viewer: a thread reading its messages and a thread sending updates.</summary>
internal sealed class ClientSession : IDisposable
{
    private const int TileSize = 64;

    private readonly VncServer _server;
    private readonly TcpClient _tcp;
    private readonly IPAddress _remote;
    private readonly IInputSink _input;
    private readonly Thread _thread;
    private readonly object _writeLock = new();
    private readonly object _stateLock = new();
    private readonly AutoResetEvent _requested = new(false);
    private NetworkStream _stream = null!;
    private RfbReader _reader = null!;
    private volatile bool _closed;

    // Guarded by _stateLock.
    private bool _pending;
    private RfbRect _region;
    private RfbRect? _refresh;
    private PixelConverter _converter = new(PixelFormat.Bgrx32);
    private bool _sendColorMap;
    private bool _canResize;
    private bool _canSwitch;
    private int _encoding = Encodings.Raw;

    // Owned by the sender thread: what the viewer currently has on screen.
    private uint[] _shadow = [];
    private int _width, _height;
    private ScreenList? _screens; // as last described to the viewer

    public string Address { get; }
    public bool Ready { get; private set; }

    public ClientSession(VncServer server, TcpClient tcp, IPAddress remote)
    {
        _server = server;
        _tcp = tcp;
        _remote = remote;
        Address = $"{remote}:{((IPEndPoint)tcp.Client.RemoteEndPoint!).Port}";
        _input = server.CreateInput();
        _thread = new Thread(Run) { IsBackground = true, Name = $"vnc-client {Address}" };
    }

    public void Start() => _thread.Start();

    public void Join(TimeSpan timeout) => _thread.Join(timeout);

    public void Wake() => _requested.Set();

    private void Run()
    {
        Thread? sender = null;
        try
        {
            _tcp.NoDelay = true;
            _tcp.ReceiveTimeout = 15000;
            _tcp.SendTimeout = 20000;
            _stream = _tcp.GetStream();
            _reader = new RfbReader(new BufferedStream(_stream, 8192));
            if (!Handshake()) return;
            _tcp.ReceiveTimeout = 0;
            Ready = true;
            _server.Report($"{Address} connected.");
            _server.Announce();

            sender = new Thread(SendLoop) { IsBackground = true, Name = $"vnc-send {Address}" };
            sender.Start();
            while (!_closed) HandleMessage();
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            // The viewer went away.
        }
        catch (Exception e)
        {
            _server.Report($"{Address}: {e.Message}");
        }
        finally
        {
            Dispose();
            sender?.Join();
            _input.ReleaseAll();
            if (Ready) _server.Report($"{Address} disconnected.");
            _server.Remove(this);
        }
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        lock (_writeLock) _stream.Write(data);
    }

    private bool Handshake()
    {
        Write("RFB 003.008\n"u8);
        var reply = Encoding.ASCII.GetString(_reader.Bytes(12));
        if (!reply.StartsWith("RFB 003.") || !int.TryParse(reply.AsSpan(8, 3), out int minor))
            return false;
        int version = minor >= 8 ? 8 : minor == 7 ? 7 : 3;

        string password = _server.Options.Password;
        int security = password.Length == 0 ? 1 : 2;
        if (version == 3)
        {
            Write(new RfbWriter().U32((uint)security).Written);
        }
        else
        {
            Write([1, (byte)security]);
            if (_reader.U8() != security) return false;
        }

        bool accepted = true;
        if (security == 2)
        {
            var challenge = RandomNumberGenerator.GetBytes(16);
            Write(challenge);
            var response = _reader.Bytes(16);
            accepted = CryptographicOperations.FixedTimeEquals(response, VncAuth.Respond(password, challenge));
            _server.RecordAuthentication(_remote, accepted);
        }

        if (version == 8 || security == 2)
        {
            var result = new RfbWriter().U32(accepted ? 0u : 1u);
            if (!accepted && version == 8) result.Text("Wrong password.");
            Write(result.Written);
        }
        if (!accepted)
        {
            _server.Report($"{Address} gave a wrong password.");
            return false;
        }

        if (_reader.U8() == 0) _server.DisconnectOthers(this);

        (_width, _height) = _server.WithFrame(s => (s.Width, s.Height));
        _shadow = new uint[_width * _height];
        _refresh = new RfbRect(0, 0, _width, _height);
        var init = new RfbWriter().U16(_width).U16(_height);
        PixelFormat.Bgrx32.Write(init.Take(16));
        init.Text(_server.Options.Name);
        Write(init.Written);
        return true;
    }

    private void HandleMessage()
    {
        int type = _reader.U8();
        switch (type)
        {
            case 0: // SetPixelFormat
            {
                _reader.Skip(3);
                var format = PixelFormat.Read(_reader.Bytes(16));
                bool mapped = !format.TrueColor;
                if (mapped && format.BitsPerPixel != 8)
                    throw new InvalidDataException("Colour-mapped formats are only supported at 8 bits.");
                lock (_stateLock)
                {
                    _converter = new PixelConverter(mapped ? PixelFormat.Bgr233 : format);
                    _sendColorMap = mapped;
                }
                break;
            }
            case 2: // SetEncodings
            {
                _reader.Skip(1);
                int count = _reader.U16();
                bool canResize = false, canSwitch = false;
                int? preferred = null;
                for (int i = 0; i < count; i++)
                {
                    int e = _reader.S32();
                    canResize |= e == Encodings.DesktopSize;
                    canSwitch |= e == Encodings.ScreenList;
                    if (e is Encodings.Zrle or Encodings.Hextile or Encodings.Raw) preferred ??= e;
                }
                lock (_stateLock)
                {
                    _canResize = canResize;
                    _canSwitch = canSwitch;
                    _encoding = preferred ?? Encodings.Raw;
                }
                break;
            }
            case 3: // FramebufferUpdateRequest
            {
                bool incremental = _reader.U8() != 0;
                var r = new RfbRect(_reader.U16(), _reader.U16(), _reader.U16(), _reader.U16());
                lock (_stateLock)
                {
                    _region = _pending ? Union(_region, r) : r;
                    _pending = true;
                    if (!incremental) _refresh = _refresh is { } old ? Union(old, r) : r;
                }
                _requested.Set();
                break;
            }
            case 4: // KeyEvent
            {
                bool down = _reader.U8() != 0;
                _reader.Skip(2);
                uint keysym = _reader.U32();
                if (!_server.Options.ViewOnly) _input.Key(keysym, down);
                _requested.Set();
                break;
            }
            case 5: // PointerEvent
            {
                int buttons = _reader.U8(), x = _reader.U16(), y = _reader.U16();
                if (!_server.Options.ViewOnly) _input.Pointer(x, y, buttons);
                _requested.Set();
                break;
            }
            case 6: // ClientCutText
            {
                _reader.Skip(3);
                string text = _reader.Text();
                if (!_server.Options.ViewOnly && text.Length > 0) _server.Clipboard?.Write(text);
                break;
            }
            case ScreenList.SelectMessage:
            {
                int index = ScreenList.ReadSelection(_reader.U8());
                _reader.Skip(2);
                _server.SelectScreen(index);
                _requested.Set();
                break;
            }
            default:
                throw new InvalidDataException($"Unknown message type {type}.");
        }
    }

    public void SendClipboard(string text)
    {
        try
        {
            Write(new RfbWriter().U8(3).U8(0).U16(0).Text(text.Replace("\r\n", "\n")).Written);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Dispose();
        }
    }

    private void SendLoop()
    {
        using var encoder = new FrameEncoder();
        var message = new RfbWriter(1 << 16);
        try
        {
            while (!_closed)
            {
                if (!_requested.WaitOne(100) && !IsPending()) continue;
                // While nothing changes, look less and less often. Input wakes the wait early.
                int delay = 15;
                while (!_closed && IsPending() && !TrySendUpdate(encoder, message))
                    delay = _requested.WaitOne(delay) ? 15 : Math.Min(delay * 3 / 2, 100);
            }
        }
        catch (Exception e)
        {
            if (!_closed && e is not (IOException or SocketException or ObjectDisposedException))
                _server.Report($"{Address}: {e.Message}");
            Dispose();
        }
    }

    private bool IsPending()
    {
        lock (_stateLock) return _pending;
    }

    private bool TrySendUpdate(FrameEncoder encoder, RfbWriter message)
    {
        RfbRect region;
        RfbRect? refresh;
        int encoding;
        bool colorMap, canResize, canSwitch;
        lock (_stateLock)
        {
            region = _region;
            refresh = _refresh;
            _refresh = null;
            encoder.Converter = _converter;
            encoding = _encoding;
            colorMap = _sendColorMap;
            _sendColorMap = false;
            canResize = _canResize;
            canSwitch = _canSwitch;
            _pending = false;
        }

        bool resized = false;
        ScreenList? screens = null;
        var dirty = _server.WithFrame(screen =>
        {
            if (canSwitch && _server.Screens is { } list && !list.SameAs(_screens))
                screens = _screens = list;
            if (canResize && (screen.Width != _width || screen.Height != _height))
            {
                (_width, _height) = (screen.Width, screen.Height);
                _shadow = new uint[_width * _height];
                resized = true;
                return new List<RfbRect>();
            }
            return CollectChanges(screen, region, refresh);
        });

        if (!resized && dirty.Count == 0 && screens is null)
        {
            lock (_stateLock)
            {
                if (!_pending) _region = region;
                _pending = true;
                _sendColorMap |= colorMap;
            }
            return false;
        }

        message.Clear();
        if (colorMap) WriteColorMap(message);
        message.U8(0).U8(0).U16((resized ? 1 : dirty.Count) + (screens is null ? 0 : 1));
        screens?.Write(message);
        if (resized)
        {
            message.Rect(new RfbRect(0, 0, _width, _height), Encodings.DesktopSize);
            lock (_stateLock) _refresh = new RfbRect(0, 0, _width, _height);
        }
        else
        {
            foreach (var r in dirty) encoder.Write(message, _shadow, _width, r, encoding);
        }
        Write(message.Written);
        return true;
    }

    /// <summary>Copies changed areas into the shadow buffer and returns them as rectangles.</summary>
    private List<RfbRect> CollectChanges(IScreenSource screen, RfbRect region, RfbRect? refresh)
    {
        var rects = new List<RfbRect>();
        var bounds = new RfbRect(0, 0, Math.Min(_width, screen.Width), Math.Min(_height, screen.Height));

        if (refresh is { } full && Intersect(full, bounds) is { } f)
        {
            Copy(screen, f);
            rects.Add(f);
            return rects;
        }

        if (Intersect(region, bounds) is not { } area) return rects;
        var source = screen.Pixels;
        for (int y = area.Y; y < area.Y + area.Height; y += TileSize)
        {
            int h = Math.Min(TileSize, area.Y + area.Height - y);
            int runStart = -1;
            for (int x = area.X; ; x += TileSize)
            {
                bool changed = false;
                if (x < area.X + area.Width)
                {
                    int w = Math.Min(TileSize, area.X + area.Width - x);
                    for (int row = y; row < y + h && !changed; row++)
                        changed = !source.AsSpan(row * screen.Width + x, w).SequenceEqual(_shadow.AsSpan(row * _width + x, w));
                }
                if (changed)
                {
                    if (runStart < 0) runStart = x;
                }
                else if (runStart >= 0)
                {
                    var r = new RfbRect(runStart, y, Math.Min(x, area.X + area.Width) - runStart, h);
                    Copy(screen, r);
                    Merge(rects, r);
                    runStart = -1;
                }
                if (x >= area.X + area.Width) break;
            }
        }
        return rects;
    }

    private void Copy(IScreenSource screen, RfbRect r)
    {
        for (int y = r.Y; y < r.Y + r.Height; y++)
            screen.Pixels.AsSpan(y * screen.Width + r.X, r.Width).CopyTo(_shadow.AsSpan(y * _width + r.X, r.Width));
    }

    private static void Merge(List<RfbRect> rects, RfbRect next)
    {
        for (int i = rects.Count - 1; i >= 0; i--)
        {
            var r = rects[i];
            if (r.X == next.X && r.Width == next.Width && r.Y + r.Height == next.Y)
            {
                rects[i] = r with { Height = r.Height + next.Height };
                return;
            }
        }
        rects.Add(next);
    }

    private static RfbRect Union(RfbRect a, RfbRect b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new RfbRect(x, y,
            Math.Max(a.X + a.Width, b.X + b.Width) - x,
            Math.Max(a.Y + a.Height, b.Y + b.Height) - y);
    }

    private static RfbRect? Intersect(RfbRect a, RfbRect b)
    {
        int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        int w = Math.Min(a.X + a.Width, b.X + b.Width) - x;
        int h = Math.Min(a.Y + a.Height, b.Y + b.Height) - y;
        return w > 0 && h > 0 ? new RfbRect(x, y, w, h) : null;
    }

    private static void WriteColorMap(RfbWriter w)
    {
        w.U8(1).U8(0).U16(0).U16(256);
        for (int i = 0; i < 256; i++)
            w.U16((i & 7) * 65535 / 7).U16((i >> 3 & 7) * 65535 / 7).U16((i >> 6 & 3) * 65535 / 3);
    }

    public void Dispose()
    {
        _closed = true;
        _requested.Set();
        _tcp.Dispose();
    }
}
