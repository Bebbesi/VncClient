using System.Net.Sockets;
using System.Text;
using Vnc.Host;
using Vnc.Protocol;

if (args is ["--real"]) return await RealDesktop.Run();
if (args is ["--real-screens"]) return await RealDesktop.RunScreens(); // capture only, no input or clipboard

// Serves the synthetic desktop, for trying a viewer without sharing a real screen.
if (args is ["--demo", var demoPort])
{
    using var demo = new VncServer(new ServerOptions { Port = int.Parse(demoPort), LocalOnly = true, Name = "demo" },
        new FakeScreens(), () => new FakeInput(), null);
    demo.Start();
    Thread.Sleep(Timeout.Infinite);
}

int failures = 0, passed = 0;

void Check(string name, bool ok)
{
    if (ok) passed++;
    else
    {
        failures++;
        Console.WriteLine($"FAIL {name}");
    }
}

// Known answer: the stored form of "password" produced by vncpasswd.
byte[] fixedKey = [23, 82, 107, 6, 35, 78, 88, 7];
Check("DES matches vncpasswd",
    Convert.ToHexString(VncAuth.Encrypt(fixedKey, Encoding.ASCII.GetBytes("password"))) == "DBD83CFD727A1458");

// The managed DES must agree with the platform's, block for block.
{
    var random = new Random(1);
    int mismatches = 0;
    for (int i = 0; i < 2000; i++)
    {
        var key = new byte[8];
        var block = new byte[16];
        random.NextBytes(key);
        random.NextBytes(block);
        using var des = System.Security.Cryptography.DES.Create();
        var mirrored = key.Select(b => (byte)Enumerable.Range(0, 8).Sum(bit => (b >> bit & 1) << (7 - bit))).ToArray();
        if (System.Security.Cryptography.DES.IsWeakKey(mirrored)) continue;
        des.Key = mirrored;
        if (!des.EncryptEcb(block, System.Security.Cryptography.PaddingMode.None).SequenceEqual(VncAuth.Encrypt(key, block)))
            mismatches++;
    }
    Check("managed DES matches the platform", mismatches == 0);
}

await WaylandTests.Run(Check);
await ScreenTests.Run(Check);

var screen = new FakeScreen(211, 137);
var input = new FakeInput();
var clipboard = new FakeClipboard();
using var server = new VncServer(new ServerOptions { Port = 0, LocalOnly = true, Password = "s3cret!" },
    screen, () => input, clipboard);
server.Start();

var formats = new (string Name, PixelFormat Format)[]
{
    ("bgrx32", PixelFormat.Bgrx32),
    ("rgb565", PixelFormat.Rgb565),
    ("bgr233", PixelFormat.Bgr233),
    ("rgb565-be", PixelFormat.Rgb565 with { BigEndian = true }),
    ("32-be", PixelFormat.Bgrx32 with { BigEndian = true }),
    ("32-high", PixelFormat.Bgrx32 with { RedShift = 24, GreenShift = 16, BlueShift = 8 }),
    ("32-high-be", PixelFormat.Bgrx32 with { BigEndian = true, RedShift = 24, GreenShift = 16, BlueShift = 8 }),
};
var encodings = new (string Name, int Id)[] { ("raw", Encodings.Raw), ("hextile", Encodings.Hextile), ("zrle", Encodings.Zrle) };

foreach (var (formatName, format) in formats)
foreach (var (encodingName, encoding) in encodings)
{
    string label = $"{formatName}/{encodingName}";
    screen.Reset(211, 137);
    using var session = await Session.Open(server.Port, "s3cret!", format, encoding);
    Check($"{label} first frame", session.WaitForMatch(screen));
    screen.Scribble(seed: 7);
    Check($"{label} incremental", session.WaitForMatch(screen));
    screen.Reset(320, 90);
    Check($"{label} resize", session.WaitForMatch(screen));
}

screen.Reset(211, 137);
Wait(() => server.Clients.Count == 0);
using (var session = await Session.Open(server.Port, "s3cret!", PixelFormat.Bgrx32, Encodings.Zrle))
{
    var client = session.Client;
    string? received = null;
    client.ClipboardReceived += t => received = t;
    client.SendKey('a', true);
    client.SendKey('a', false);
    client.SendPointer(12, 34, 1);
    client.SendClipboard("from viewer");
    Check("key events arrive", Wait(() => input.Log.Contains("key 97 True") && input.Log.Contains("key 97 False")));
    Check("pointer arrives", Wait(() => input.Log.Contains("pointer 12 34 1")));
    Check("viewer clipboard arrives", Wait(() => clipboard.Read() == "from viewer"));

    Thread.Sleep(600);
    clipboard.Write("from host");
    Check("host clipboard arrives", Wait(() => received == "from host"));
    Check("client is listed", server.Clients.Count == 1);
}
Check("held input released on disconnect", Wait(() => input.Released > 0 && server.Clients.Count == 0));

foreach (var version in new[] { "003.003", "003.007" })
{
    using var tcp = new TcpClient("127.0.0.1", server.Port);
    var stream = tcp.GetStream();
    var reader = new RfbReader(stream);
    reader.Bytes(12);
    stream.Write(Encoding.ASCII.GetBytes($"RFB {version}\n"));
    if (version == "003.003")
    {
        Check("3.3 security type", reader.U32() == 2);
    }
    else
    {
        Check("3.7 security list", reader.U8() == 1 && reader.U8() == 2);
        stream.WriteByte(2);
    }
    stream.Write(VncAuth.Respond("s3cret!", reader.Bytes(16)));
    Check($"{version} authenticates", reader.U32() == 0);
    stream.WriteByte(1);
    Check($"{version} init", reader.U16() == 211 && reader.U16() == 137);
}

async Task<string> Failure(string password)
{
    try
    {
        using var s = await Session.Open(server.Port, password, PixelFormat.Bgrx32, Encodings.Raw);
        return "";
    }
    catch (Exception e)
    {
        return e.Message;
    }
}

Check("wrong password is rejected", await Failure("nope") == "Wrong password.");
Check("missing password is reported", await Failure("") == "This server requires a password.");
for (int i = 0; i < 5; i++) await Failure("nope");
Check("repeated failures lock the address out", await Failure("s3cret!") != "");

bool refused = false;
try { _ = new VncServer(new ServerOptions(), screen, () => input, null); }
catch (ArgumentException) { refused = true; }
Check("network server refuses an empty password", refused);

// CopyRect is decode-only here, so drive the decoder directly, including an overlapping copy.
{
    var frame = Enumerable.Range(0, 64).Select(i => (uint)i).ToArray();
    using var decoder = new FrameDecoder(PixelFormat.Bgrx32);
    var data = new RfbWriter().U16(0).U16(0).ToArray();
    decoder.Decode(new RfbReader(new MemoryStream(data)), Encodings.CopyRect, new RfbRect(0, 1, 8, 6), frame, 8);
    Check("CopyRect overlap", Enumerable.Range(8, 48).All(i => frame[i] == (uint)(i - 8)));
}

foreach (var (text, host, port) in new[]
{
    ("pc", "pc", 5900), ("pc:1", "pc", 5901), ("pc:5902", "pc", 5902), ("pc::80", "pc", 80),
    ("fe80::1", "fe80::1", 5900), ("[::1]:2", "::1", 5902), (" 10.0.0.5 ", "10.0.0.5", 5900),
})
    Check($"address {text}", VncAddress.TryParse(text, out var h, out var p) && h == host && p == port);
foreach (var bad in new[] { "", "pc:x", "pc:70000", "[::1", "a b" })
    Check($"address rejects '{bad}'", !VncAddress.TryParse(bad, out _, out _));

Console.WriteLine($"{passed} passed, {failures} failed");
return failures == 0 ? 0 : 1;

static bool Wait(Func<bool> condition)
{
    for (int i = 0; i < 300; i++)
    {
        if (condition()) return true;
        Thread.Sleep(10);
    }
    return false;
}

sealed class Session : IDisposable
{
    private readonly object _lock = new();
    private uint[] _copy = [];
    private int _width, _height;
    private string? _error;

    public required VncClient Client { get; init; }
    public required PixelConverter Converter { get; init; }

    public static async Task<Session> Open(int port, string password, PixelFormat format, int encoding)
    {
        var client = await VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", port, password)
        {
            Format = format,
            Encodings = [encoding, Encodings.DesktopSize],
        });
        var session = new Session { Client = client, Converter = new PixelConverter(format) };
        client.Updated += _ =>
        {
            lock (session._lock)
                (session._copy, session._width, session._height) = ((uint[])client.Framebuffer.Clone(), client.Width, client.Height);
        };
        client.Closed += error => session._error = error;
        client.Start();
        return session;
    }

    public bool WaitForMatch(FakeScreen screen)
    {
        for (int i = 0; i < 300; i++)
        {
            lock (_lock)
            {
                if (_width == screen.WantedWidth && _height == screen.WantedHeight && screen.Matches(_copy, Converter))
                    return true;
            }
            if (_error is not null)
            {
                Console.WriteLine("  client error: " + _error);
                return false;
            }
            Thread.Sleep(10);
        }
        return false;
    }

    public void Dispose() => Client.Dispose();
}

/// <summary>A synthetic desktop mixing flat areas, small palettes, runs and noise.</summary>
sealed class FakeScreen : IScreenSource
{
    private readonly object _lock = new();
    private uint[] _wanted = [];
    private int _wantedWidth, _wantedHeight;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public uint[] Pixels { get; private set; } = [];

    public FakeScreen(int width, int height)
    {
        Reset(width, height);
        Capture();
    }

    public void Reset(int width, int height)
    {
        var random = new Random(width);
        var next = new uint[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            next[y * width + x] = ((x / 64 + y / 64 * 3) % 6) switch
            {
                0 => 0x202020u,
                1 => (x + y) % 5 == 0 ? 0xFFFFFFu : 0x101010u,
                2 => (uint)(x / 9 % 7) * 0x241810u,
                3 => (uint)random.Next(0x1000000),
                4 => (uint)(y % 40) * 0x060606u,
                _ => (uint)random.Next(40) * 0x050301u,
            };
        }
        lock (_lock) (_wanted, _wantedWidth, _wantedHeight) = (next, width, height);
    }

    public void Scribble(int seed)
    {
        var random = new Random(seed);
        lock (_lock)
        {
            for (int i = 0; i < 400; i++)
                _wanted[random.Next(_wanted.Length)] = (uint)random.Next(0x1000000);
        }
    }

    public void Capture()
    {
        lock (_lock)
        {
            if (Pixels.Length != _wanted.Length || Width != _wantedWidth)
                Pixels = new uint[_wanted.Length];
            (Width, Height) = (_wantedWidth, _wantedHeight);
            _wanted.CopyTo(Pixels, 0);
        }
    }

    public bool Matches(uint[] received, PixelConverter converter)
    {
        lock (_lock)
        {
            if (received.Length != _wanted.Length) return false;
            for (int i = 0; i < received.Length; i++)
                if ((received[i] & 0xFFFFFF) != converter.FromWire(converter.ToWire(_wanted[i])))
                    return false;
            return true;
        }
    }

    public int WantedWidth => _wantedWidth;
    public int WantedHeight => _wantedHeight;
}

sealed class FakeInput : IInputSink
{
    private readonly List<string> _log = [];
    public int Released;

    public IReadOnlyList<string> Log
    {
        get { lock (_log) return _log.ToArray(); }
    }

    private void Add(string line)
    {
        lock (_log) _log.Add(line);
    }

    public void Key(uint keysym, bool down) => Add($"key {keysym} {down}");
    public void Pointer(int x, int y, int buttons) => Add($"pointer {x} {y} {buttons}");
    public void ReleaseAll() => Released++;
}

sealed class FakeClipboard : IClipboard
{
    private string _text = "";
    private uint _version;

    public uint Version => Volatile.Read(ref _version);
    public string? Read() => _text;

    public void Write(string text)
    {
        _text = text;
        Interlocked.Increment(ref _version);
    }
}
