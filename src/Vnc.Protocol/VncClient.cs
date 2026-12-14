using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace Vnc.Protocol;

public sealed class VncException(string message) : Exception(message);

public sealed record VncClientOptions(string Host, int Port, string Password)
{
    public PixelFormat Format { get; init; } = PixelFormat.Bgrx32;

    public int[] Encodings { get; init; } =
    [
        Protocol.Encodings.Zrle, Protocol.Encodings.CopyRect, Protocol.Encodings.Hextile,
        Protocol.Encodings.Raw, Protocol.Encodings.DesktopSize, Protocol.Encodings.ScreenList,
    ];
}

/// <summary>
/// RFB client. Events are raised on the receive thread; the framebuffer is stable for as long
/// as the handler runs, and the next update is not requested until it returns.
/// </summary>
public sealed class VncClient : IDisposable
{
    private const int MaxDimension = 16384;
    private const long MaxPixels = 64L << 20;

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly RfbReader _reader;
    private readonly FrameDecoder _decoder;
    private readonly BlockingCollection<byte[]> _outgoing = new(4096);
    private volatile bool _closed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public string Name { get; private set; } = "";
    public uint[] Framebuffer { get; private set; } = [];

    /// <summary>The host's screens, or null when it cannot switch between them.</summary>
    public ScreenList? Screens { get; private set; }

    public event Action<IReadOnlyList<RfbRect>>? Updated;
    public event Action? Resized;
    public event Action? ScreensChanged;
    public event Action<string>? ClipboardReceived;
    public event Action? Bell;
    public event Action<string?>? Closed;

    private VncClient(TcpClient tcp, VncClientOptions options)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _reader = new RfbReader(new BufferedStream(_stream, 1 << 16));
        _decoder = new FrameDecoder(options.Format);
    }

    public static async Task<VncClient> ConnectAsync(VncClientOptions options, CancellationToken cancel = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await tcp.ConnectAsync(options.Host, options.Port, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new VncException($"No answer from {options.Host} on port {options.Port}.");
            }

            tcp.ReceiveTimeout = tcp.SendTimeout = 15000;
            using var abort = cancel.Register(tcp.Dispose);
            var client = new VncClient(tcp, options);
            await Task.Run(() => client.Handshake(options), cancel).ConfigureAwait(false);
            tcp.ReceiveTimeout = 0;
            return client;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private void Handshake(VncClientOptions options)
    {
        var banner = Encoding.ASCII.GetString(_reader.Bytes(12));
        if (!banner.StartsWith("RFB ") || !int.TryParse(banner.AsSpan(4, 3), out int major) ||
            !int.TryParse(banner.AsSpan(8, 3), out int minor) || major < 3)
            throw new VncException("The other end is not a VNC server.");
        int version = major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
        _stream.Write(Encoding.ASCII.GetBytes($"RFB 003.00{version}\n"));

        int security;
        if (version == 3)
        {
            security = (int)_reader.U32();
            if (security == 0) throw new VncException(_reader.Text(4096));
        }
        else
        {
            int count = _reader.U8();
            if (count == 0) throw new VncException(_reader.Text(4096));
            var offered = _reader.Bytes(count);
            bool none = offered.Contains((byte)1), vnc = offered.Contains((byte)2);
            security = vnc && (options.Password.Length > 0 || !none) ? 2 : none ? 1 : 0;
            if (security == 0)
                throw new VncException("The server only offers authentication methods that are not supported.");
            _stream.WriteByte((byte)security);
        }

        if (security == 2)
        {
            if (options.Password.Length == 0) throw new VncException("This server requires a password.");
            _stream.Write(VncAuth.Respond(options.Password, _reader.Bytes(16)));
        }
        else if (security != 1)
        {
            throw new VncException($"Unsupported authentication type {security}.");
        }

        if ((version == 8 || security == 2) && _reader.U32() != 0)
            throw new VncException(version == 8 ? _reader.Text(4096) : "Authentication failed.");

        _stream.WriteByte(1); // shared session

        int width = _reader.U16(), height = _reader.U16();
        _reader.Skip(16); // server's native format; ours is set below
        Name = _reader.Text(1024);
        Allocate(width, height);

        var setup = new RfbWriter();
        setup.U8(0).U8(0).U8(0).U8(0);
        options.Format.Write(setup.Take(16));
        setup.U8(2).U8(0).U16(options.Encodings.Length);
        foreach (int encoding in options.Encodings) setup.S32(encoding);
        _stream.Write(setup.Written);
        _stream.Write(UpdateRequest(incremental: false));
    }

    private void Allocate(int width, int height)
    {
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension || (long)width * height > MaxPixels)
            throw new VncException($"Unreasonable desktop size {width}x{height}.");
        Width = width;
        Height = height;
        Framebuffer = new uint[width * height];
    }

    public void Start()
    {
        new Thread(ReceiveLoop) { IsBackground = true, Name = "vnc-receive" }.Start();
        new Thread(SendLoop) { IsBackground = true, Name = "vnc-send" }.Start();
    }

    private void SendLoop()
    {
        try
        {
            foreach (var message in _outgoing.GetConsumingEnumerable())
                _stream.Write(message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
        {
            _tcp.Dispose(); // wakes the receive loop, which reports the loss
        }
    }

    private void ReceiveLoop()
    {
        string? error = null;
        try
        {
            while (!_closed)
                HandleMessage();
        }
        catch (Exception e)
        {
            if (!_closed)
                error = e is IOException or EndOfStreamException or SocketException or ObjectDisposedException
                    ? "The connection was closed by the server."
                    : e.Message;
        }
        finally
        {
            Dispose();
            _decoder.Dispose();
            Closed?.Invoke(error);
        }
    }

    private void HandleMessage()
    {
        int type = _reader.U8();
        switch (type)
        {
            case 0:
                ReadUpdate();
                break;
            case 1: // colour map: never used with a true-colour format, but must be consumed
                _reader.Skip(3);
                _reader.Skip(_reader.U16() * 6L);
                break;
            case 2:
                Bell?.Invoke();
                break;
            case 3:
                _reader.Skip(3);
                ClipboardReceived?.Invoke(_reader.Text());
                break;
            default:
                throw new VncException($"Unknown message from server ({type}).");
        }
    }

    private void ReadUpdate()
    {
        _reader.Skip(1);
        int count = _reader.U16();
        var changed = new List<RfbRect>(Math.Min(count, 1024));
        bool resized = false;
        for (int i = 0; i < count; i++)
        {
            var r = new RfbRect(_reader.U16(), _reader.U16(), _reader.U16(), _reader.U16());
            int encoding = _reader.S32();
            if (encoding == Protocol.Encodings.DesktopSize)
            {
                Allocate(r.Width, r.Height);
                changed.Clear();
                resized = true;
                Resized?.Invoke();
                continue;
            }
            if (encoding == Protocol.Encodings.ScreenList)
            {
                Screens = ScreenList.Read(_reader, r);
                ScreensChanged?.Invoke();
                continue;
            }
            if (r.X + r.Width > Width || r.Y + r.Height > Height)
                throw new VncException("The server sent a rectangle outside the desktop.");
            _decoder.Decode(_reader, encoding, r, Framebuffer, Width);
            changed.Add(r);
        }
        if (changed.Count > 0) Updated?.Invoke(changed);
        Send(UpdateRequest(incremental: !resized));
    }

    private byte[] UpdateRequest(bool incremental) =>
        new RfbWriter(10).U8(3).U8(incremental ? 1 : 0).U16(0).U16(0).U16(Width).U16(Height).ToArray();

    private void Send(byte[] message)
    {
        if (_closed) return;
        try
        {
            // A full queue means the server stopped reading; drop rather than block the caller.
            _outgoing.TryAdd(message);
        }
        catch (InvalidOperationException) { }
    }

    public void SendKey(uint keysym, bool down) =>
        Send(new RfbWriter(8).U8(4).U8(down ? 1 : 0).U16(0).U32(keysym).ToArray());

    public void SendPointer(int x, int y, int buttons) => Send(new RfbWriter(6)
        .U8(5).U8(buttons).U16(Math.Clamp(x, 0, Width - 1)).U16(Math.Clamp(y, 0, Height - 1)).ToArray());

    public void SendClipboard(string text) =>
        Send(new RfbWriter(8 + text.Length).U8(6).U8(0).U16(0).Text(text.Replace("\r\n", "\n")).ToArray());

    /// <summary>Asks the host to show another screen; -1 for all. Ignored if it cannot.</summary>
    public void SelectScreen(int index)
    {
        if (Screens?.Contains(index) == true) Send(ScreenList.Select(index));
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _outgoing.CompleteAdding();
        _tcp.Dispose();
    }
}
