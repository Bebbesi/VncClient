using Vnc.Host;
using Vnc.Protocol;
using Vnc.Wayland;

static class WaylandTests
{
    public static async Task Run(Action<string, bool> check)
    {
        CaptureFormats(check);
        Keyboard(check);
        Outputs(check);
        Hotplug(check);
        await Loopback(check);
        await Reconnect(check);
    }

    private static void CaptureFormats(Action<string, bool> check)
    {
        var formats = new (string Name, uint Format)[]
        {
            ("xrgb8888", 1), ("argb8888", 0), ("xbgr8888", 0x34324258), ("xrgb2101010", 0x30335258), ("bgr888", 0x34324742),
        };
        foreach (var (name, format) in formats)
        foreach (bool inverted in new[] { false, true })
        {
            var compositor = new FakeCompositor { Format = format, Inverted = inverted, Padding = 12 };
            using var session = WaylandSession.Open(compositor);
            using var screen = new WaylandScreen(session, null);
            bool exact = screen.Width == 64 && screen.Height == 48 &&
                         Enumerable.Range(0, 64 * 48).All(i => screen.Pixels[i] == compositor.Picture(i % 64, i / 64));
            screen.Capture(); // the second capture reuses the buffer and recycles object ids
            session.Connection.Roundtrip();
            check($"wayland capture {name}{(inverted ? " inverted" : "")}", exact && compositor.Violation is null);
        }

        // A 3x2 buffer numbered 0..5, undone for each rotation.
        var expected = new (int Transform, int Width, uint[] Pixels)[]
        {
            (1, 2, [3, 0, 4, 1, 5, 2]),
            (2, 3, [5, 4, 3, 2, 1, 0]),
            (3, 2, [2, 5, 1, 4, 0, 3]),
            (4, 3, [2, 1, 0, 5, 4, 3]),
        };
        foreach (var (transform, width, pixels) in expected)
        {
            var compositor = new FakeCompositor { Width = 3, Height = 2, Transform = transform, Picture = (x, y) => (uint)(y * 3 + x) };
            using var session = WaylandSession.Open(compositor);
            using var screen = new WaylandScreen(session, "FAKE-1");
            check($"wayland transform {transform}", screen.Width == width && screen.Pixels.SequenceEqual(pixels));
        }
    }

    private static void Outputs(Action<string, bool> check)
    {
        var compositor = new FakeCompositor { SecondOutput = true };
        using var session = WaylandSession.Open(compositor);
        using var screen = new WaylandScreen(session, "FAKE-1");
        check("outputs are numbered left to right", screen.Current == 1 && screen.Screens[0] == "FAKE-2 (32 x 24)" &&
                                                    screen.Screens.Count == 2 && !screen.CanShowAll);
        using var seat = new WaylandSeat(session, screen);
        var input = seat.CreateInput();
        input.Pointer(1, 1, 0);

        screen.Select(0);
        screen.Capture();
        session.Connection.Roundtrip();
        compositor.ClearLog();
        input.Pointer(5, 6, 0);
        session.Connection.Roundtrip();
        check("switching output changes the picture", screen.Width == 32 && screen.Height == 24 && screen.Current == 0);
        check("and the pointer follows", compositor.Log.Contains("move 5 6 32 24") && compositor.Violation is null);
    }

    private static async Task Reconnect(Action<string, bool> check)
    {
        static bool Wait(Func<bool> condition)
        {
            for (int i = 0; i < 300 && !condition(); i++) Thread.Sleep(10);
            return condition();
        }

        var compositors = new List<FakeCompositor>();
        using var desktop = new WaylandDesktop(() =>
        {
            var next = new FakeCompositor { Picture = (x, y) => (uint)(compositors.Count * 0x101010) };
            lock (compositors) compositors.Add(next);
            return next;
        }, null, _ => { });
        using var server = new VncServer(new ServerOptions { Port = 0, LocalOnly = true },
            desktop, desktop.CreateInput, desktop);
        server.Start();

        using var client = await VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", server.Port, ""));
        string? lost = null;
        client.Closed += error => lost = error ?? "closed";
        client.Start();
        check("first connection is shown", Wait(() => (client.Framebuffer[0] & 0xFFFFFF) == 0x101010));
        client.SendKey('a', true);
        check("and takes input", Wait(() => compositors[0].Log.Contains("key 30 1")));

        compositors[0].Fail();
        client.SendKey('a', false); // may arrive while the connection is down
        check("after the compositor drops it, a new one is shown",
            Wait(() => (client.Framebuffer[0] & 0xFFFFFF) == 0x202020));
        client.SendKey('b', true);
        client.SendKey('b', false);
        check("input works again", Wait(() => compositors[^1].Log.Contains("key 48 0")));
        check("the viewer stayed connected", lost is null && server.Clients.Count == 1);
    }

    private static void Hotplug(Action<string, bool> check)
    {
        var compositor = new FakeCompositor { HoldDescription = true };
        using var session = WaylandSession.Open(compositor);
        using var screen = new WaylandScreen(session, null);
        using var seat = new WaylandSeat(session, screen);
        var input = seat.CreateInput();

        void Settle()
        {
            session.Connection.Roundtrip();
            session.Connection.Roundtrip();
        }

        compositor.PlugSecond();
        Settle();
        check("a monitor is not listed before it is described", screen.Screens.Count == 1);
        compositor.DescribeSecond();
        Settle();
        check("then it is", screen.Screens.Count == 2 && screen.Current == 1);

        screen.Select(0);
        screen.Capture();
        input.Pointer(1, 1, 0);
        compositor.UnplugSecond();
        Settle();
        screen.Capture();
        Settle();
        compositor.ClearLog();
        input.Pointer(5, 6, 0);
        Settle();
        check("unplugging the shown monitor falls back to another",
            screen.Screens.Count == 1 && screen.Width == 64 && screen.Current == 0);
        check("with the pointer on it", compositor.Log.Contains("move 5 6 64 48") &&
                                        compositor.Violation is null && session.Connection.Failure is null);
    }

    private static void Keyboard(Action<string, bool> check)
    {
        var compositor = new FakeCompositor();
        using var session = WaylandSession.Open(compositor);
        using var screen = new WaylandScreen(session, null);
        using var seat = new WaylandSeat(session, screen);
        var input = seat.CreateInput();

        string[] Type(params (uint Sym, bool Down)[] events)
        {
            session.Connection.Roundtrip();
            compositor.ClearLog();
            foreach (var (sym, down) in events) input.Key(sym, down);
            session.Connection.Roundtrip();
            return compositor.Log;
        }

        check("key a uses the physical key", Type(('a', true), ('a', false)).SequenceEqual(["key 30 1", "key 30 0"]));
        check("shift+A uses shift and the physical key",
            Type((Keysym.ShiftL, true), ('A', true), ('A', false), (Keysym.ShiftL, false))
                .SequenceEqual(["key 42 1", "mods 1 0 0 0", "key 30 1", "key 30 0", "key 42 0", "mods 0 0 0 0"]));
        check("ctrl+c uses the physical key",
            Type((Keysym.ControlL, true), ('c', true), ('c', false), (Keysym.ControlL, false))
                .SequenceEqual(["key 29 1", "mods 4 0 0 0", "key 46 1", "key 46 0", "key 29 0", "mods 0 0 0 0"]));
        check("function and editing keys", Type((0xFFBE, true), (0xFFFF, true), (0xFE20, true), (0xFFBE, false), (0xFFFF, false), (0xFE20, false))
            .Where(l => l.EndsWith(" 1")).SequenceEqual(["key 59 1", "key 111 1", "key 15 1"]));

        int uploads = compositor.KeymapUploads;
        var capital = Type(('A', true), ('A', false));
        check("a capital without shift gets its own key",
            compositor.KeymapUploads == uploads + 1 && capital.Contains("key 89 1") && compositor.Keymap.Contains("key <I97> { [ 0x41 ] };"));
        var euro = Type((Keysym.EuroSign, true), (Keysym.EuroSign, false), (Keysym.EuroSign, true), (Keysym.EuroSign, false));
        check("a new keysym is uploaded once", compositor.KeymapUploads == uploads + 2 && euro.Count(l => l == "key 95 1") == 2);

        input.Key(Keysym.ControlL, true);
        input.Key(Keysym.AltR, true);
        var altGr = Type(('@', true), ('@', false));
        int tap = Array.FindIndex(altGr, l => l.StartsWith("key ") && l.EndsWith(" 1"));
        check("ctrl+alt around a symbol is read as AltGr",
            tap > 0 && altGr[tap - 1] == "mods 0 0 0 0" && altGr[tap] != "key 3 1" && altGr[tap + 2] == "mods 12 0 0 0");
        check("ctrl+alt+t stays a shortcut", Type(('t', true), ('t', false)).SequenceEqual(["key 20 1", "key 20 0"]));
        input.Key(Keysym.AltR, false);
        input.Key(Keysym.ControlL, false);

        input.Key(0xE9, true);
        for (uint i = 0; i < 200; i++)
        {
            input.Key(0x01000400 + i, true);
            input.Key(0x01000400 + i, false);
        }
        var held = Type((0xE9, false));
        check("recycling spare keys spares the held one", held.Contains("key 124 0"));
        compositor.ClearLog();
        for (uint i = 0; i < 40; i++)
        {
            input.Key(0x01000600 + i, true);
            input.Key(0x01000600 + i, false);
        }
        session.Connection.Roundtrip();
        check("other characters stay off keys that shortcuts use",
            compositor.Log.Where(l => l.StartsWith("key ")).All(l => Keymap.Spares.Contains(int.Parse(l.Split(' ')[1]))));
        for (uint i = 0; i < 20; i++) input.Key(0x01000700 + i, true); // more than there are spare keys
        input.ReleaseAll();
        session.Connection.Roundtrip();
        check("running out of spare keys drops the key", session.Connection.Failure is null && compositor.Violation is null);
        check("keymap stays within X11 limits",
            compositor.Keymap.Split("<I").Skip(1).All(s => int.Parse(s[..s.IndexOf('>')]) is >= 9 and <= 255));

        input.Key(Keysym.ShiftL, true);
        input.Pointer(5, 6, 1);
        session.Connection.Roundtrip();
        compositor.ClearLog();
        input.ReleaseAll();
        session.Connection.Roundtrip();
        check("release all lifts keys and buttons", compositor.Log.Contains("key 42 0") && compositor.Log.Contains("button 272 0"));
        check("keyboard requests were valid", compositor.Violation is null);
    }

    private static async Task Loopback(Action<string, bool> check)
    {
        var compositor = new FakeCompositor { Width = 320, Height = 200 };
        using var session = WaylandSession.Open(compositor);
        using var screen = new WaylandScreen(session, null);
        using var seat = new WaylandSeat(session, screen);
        var clipboard = new WaylandClipboard(session);
        using var server = new VncServer(new ServerOptions { Port = 0, LocalOnly = true, Password = "pw" },
            screen, seat.CreateInput, clipboard);
        server.Start();

        using var client = await VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", server.Port, "pw"));
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? received = null;
        client.Updated += _ => first.TrySetResult(Enumerable.Range(0, 320 * 200)
            .All(i => (client.Framebuffer[i] & 0xFFFFFF) == (compositor.Picture(i % 320, i / 320) & 0xFFFFFF)));
        client.ClipboardReceived += t => received = t;
        client.Start();
        check("wayland loopback frame", await first.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        bool Wait(Func<bool> condition)
        {
            for (int i = 0; i < 300 && !condition(); i++) Thread.Sleep(10);
            return condition();
        }

        compositor.ClearLog();
        client.SendPointer(10, 20, 0);
        client.SendPointer(10, 20, 4);
        client.SendPointer(10, 20, 0);
        client.SendPointer(10, 20, 8);
        check("wayland pointer", Wait(() => compositor.Log.Contains("wheel 0 -3840 -1")) &&
                                 compositor.Log.Contains("move 10 20 320 200") && compositor.Log.Contains("button 273 1") &&
                                 compositor.Log.Contains("button 273 0"));

        client.SendClipboard("caffè from viewer");
        Thread.Sleep(200);
        check("another program can paste the viewer's text", compositor.PasteExternally() == "caffè from viewer");
        check("our own selection is not echoed", received is null);
        compositor.CopyExternally("copied on host");
        check("host clipboard reaches the viewer", Wait(() => received == "copied on host"));
        check("loopback requests were valid", compositor.Violation is null && session.Connection.Failure is null);
    }
}
