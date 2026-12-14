using Vnc.Host;
using Vnc.Protocol;

/// <summary>Three screens of different sizes, each a flat colour.</summary>
sealed class FakeScreens : IScreenSelector
{
    private static readonly (int Width, int Height, uint Colour)[] All = [(320, 200, 0xC03030), (200, 300, 0x30C030), (320, 200, 0x3030C0)];

    public IReadOnlyList<string> Screens { get; } = ["left", "middle", "right"];
    public int Current { get; private set; }
    public bool CanShowAll => false;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public uint[] Pixels { get; private set; } = [];

    public FakeScreens() => Capture();

    public void Select(int index) => Current = index;

    public void Capture()
    {
        var (width, height, colour) = All[Current];
        if (width * height != Pixels.Length || width != Width) Pixels = new uint[width * height];
        (Width, Height) = (width, height);
        Array.Fill(Pixels, colour);
    }
}

static class ScreenTests
{
    public static async Task Run(Action<string, bool> check)
    {
        Shortcuts(check);
        await Switching(check);
    }

    private static void Shortcuts(Action<string, bool> check)
    {
        var log = new List<string>();
        int screens = 2;
        var keys = new ScreenShortcuts((sym, down) => log.Add($"{(down ? "+" : "-")}{sym:X}"), () => screens,
            i => log.Add($"screen {i}"));

        const uint one = '1', two = '2', three = '3', e = 'e';
        string Type(params (uint Sym, bool Down)[] events)
        {
            log.Clear();
            foreach (var (sym, down) in events)
                keys.Key(sym, down, sym is >= '1' and <= '9' ? (int)sym - '0' : 0);
            return string.Join(" ", log);
        }
        var super = Keysym.SuperL;

        check("super+2 switches and the host sees nothing",
            Type((super, true), (two, true), (two, false), (super, false)) == "screen 1");
        check("super held: switch twice",
            Type((super, true), (two, true), (two, false), (one, true), (one, true), (one, false), (super, false)) == "screen 1 screen 0");
        check("super alone still reaches the host", Type((super, true), (super, true), (super, false)) == "+FFEB -FFEB");
        check("super with a letter reaches the host",
            Type((super, true), (e, true), (e, false), (super, false)) == "+FFEB +65 -65 -FFEB");
        check("a number without a screen reaches the host",
            Type((super, true), (three, true), (three, false), (super, false)) == "+FFEB +33 -33 -FFEB");
        check("super+shift+1 reaches the host",
            Type((super, true), (Keysym.ShiftL, true), (one, true), (one, false), (Keysym.ShiftL, false), (super, false))
            == "+FFEB +FFE1 +31 -31 -FFE1 -FFEB");
        check("a digit released after super stays swallowed",
            Type((super, true), (two, true), (super, false), (two, false)) == "screen 1");
        check("a plain digit is typed", Type((two, true), (two, false)) == "+32 -32");

        log.Clear();
        keys.Key(super, true);
        keys.Flush();
        keys.Key(super, false);
        check("a click sends the held super key first", string.Join(" ", log) == "+FFEB -FFEB");

        log.Clear();
        keys.Key(super, true);
        keys.Cancel();
        keys.Key(super, false);
        check("losing focus sends nothing for a held super key", log.Count == 0);

        screens = 1;
        check("with one screen nothing is held back",
            Type((super, true), (one, true), (one, false), (super, false)) == "+FFEB +31 -31 -FFEB");
    }

    private static async Task Switching(Action<string, bool> check)
    {
        static bool Wait(Func<bool> condition)
        {
            for (int i = 0; i < 300 && !condition(); i++) Thread.Sleep(10);
            return condition();
        }
        static bool Shows(VncClient c, int width, int height, uint colour) =>
            c.Width == width && c.Height == height && c.Framebuffer.All(p => (p & 0xFFFFFF) == colour);

        var screens = new FakeScreens();
        using var server = new VncServer(new ServerOptions { Port = 0, LocalOnly = true }, screens, () => new FakeInput(), null);
        server.Start();

        async Task<VncClient> Connect(int port, int[]? encodings = null)
        {
            var options = new VncClientOptions("127.0.0.1", port, "");
            var client = await VncClient.ConnectAsync(encodings is null ? options : options with { Encodings = encodings });
            client.Start();
            return client;
        }

        using var first = await Connect(server.Port);
        using var second = await Connect(server.Port);
        using var plain = await Connect(server.Port, [Encodings.Zrle, Encodings.DesktopSize]);

        check("viewer learns the screens", Wait(() => first.Screens is { Names.Count: 3, Current: 0, HasAll: false }) &&
                                           first.Screens!.Names[1] == "middle");
        check("first screen is shown", Wait(() => Shows(first, 320, 200, 0xC03030)));
        first.SelectScreen(1);
        check("switching changes size and picture", Wait(() => Shows(first, 200, 300, 0x30C030)));
        check("every viewer follows", Wait(() => Shows(second, 200, 300, 0x30C030) && second.Screens!.Current == 1));
        first.SelectScreen(2);
        check("switching again", Wait(() => Shows(first, 320, 200, 0x3030C0) && first.Screens!.Current == 2));
        first.SelectScreen(0);
        check("switching between screens of the same size", Wait(() => Shows(first, 320, 200, 0xC03030)));
        first.SelectScreen(7);
        first.SelectScreen(-1);
        check("other viewers are sent plain RFB", Wait(() => Shows(plain, 320, 200, 0xC03030)) && plain.Screens is null);

        using var single = new VncServer(new ServerOptions { Port = 0, LocalOnly = true }, new FakeScreen(64, 48),
            () => new FakeInput(), null);
        single.Start();
        using var other = await Connect(single.Port);
        string? lost = null;
        other.Closed += error => lost = error;
        check("a host that cannot switch says nothing", Wait(() => other.Framebuffer.Any(p => p != 0)) && other.Screens is null);
        other.SelectScreen(1);
        Thread.Sleep(200);
        check("and is not sent a switch request", lost is null);
    }
}
