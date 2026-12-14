using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vnc.Host;
using Vnc.Protocol;
using Vnc.Wayland;

namespace Vnc.Linux;

/// <summary>Checks on the real machine what cannot be checked anywhere else.</summary>
internal static class Diagnostics
{
    private static int _failures;

    private static void Step(string name, Func<string> check)
    {
        try
        {
            Console.WriteLine($"ok    {name}: {check()}");
        }
        catch (Exception e)
        {
            _failures++;
            Console.WriteLine($"FAIL  {name}: {e.GetType().Name}: {e.Message}");
        }
    }

    public static int SelfTest()
    {
        Console.WriteLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, " +
                          $".NET {Environment.Version}, desktop {Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "unknown"}");

        Step("password encryption", () =>
        {
            byte[] key = [23, 82, 107, 6, 35, 78, 88, 7];
            return Convert.ToHexString(VncAuth.Encrypt(key, Encoding.ASCII.GetBytes("password"))) == "DBD83CFD727A1458"
                ? "matches"
                : throw new InvalidOperationException("wrong result");
        });

        WaylandSession? session = null;
        Step("compositor", () =>
        {
            session = WaylandSession.Open(new LinuxPlatform());
            return LinuxPlatform.SocketPath();
        });
        if (session is not null)
        {
            using (session)
                CheckWayland(session);
        }

        Step("GTK interface", CheckInterface);

        Console.WriteLine(_failures == 0 ? "All checks passed." : $"{_failures} check(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>Builds both windows against a synthetic screen, so every GTK call used is made.</summary>
    private static string CheckInterface()
    {
        Ui.Initialize();
        using var server = new VncServer(
            new ServerOptions { Port = 0, LocalOnly = true, ViewOnly = true }, new TestCard(), () => new NoInput(), null);
        server.Start();
        var client = VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", server.Port, ""))
            .GetAwaiter().GetResult();

        var main = new MainWindow();
        main.Present();
        var remote = RemoteWindow.Open(client, false);
        Ui.Pump(TimeSpan.FromSeconds(1));
        main.ShowSharePage();
        Ui.Pump(TimeSpan.FromSeconds(1));
        int frames = remote.Frames;
        Ui.CloseAll();
        Ui.Pump(TimeSpan.FromMilliseconds(300));
        return frames > 0
            ? $"GTK {Gtk.gtk_get_major_version()}.{Gtk.gtk_get_minor_version()}, both windows opened and drew"
            : throw new InvalidOperationException("the viewer window drew no frame");
    }

    private sealed class TestCard : IScreenSource
    {
        public int Width => 640;
        public int Height => 400;
        public uint[] Pixels { get; } = Enumerable.Range(0, 640 * 400)
            .Select(i => (uint)((i % 640 * 255 / 640) * 0x010101)).ToArray();
        public void Capture() { }
    }

    private sealed class NoInput : IInputSink
    {
        public void Key(uint keysym, bool down) { }
        public void Pointer(int x, int y, int buttons) { }
        public void ReleaseAll() { }
    }

    private static void CheckWayland(WaylandSession session)
    {
        foreach (string name in new[]
                 {
                     "wl_shm", "wl_seat", "zwlr_screencopy_manager_v1", "zwlr_virtual_pointer_manager_v1",
                     "zwp_virtual_keyboard_manager_v1",
                 })
            Step(name, () => session.Has(name)
                ? $"version {session.Version(name)}"
                : throw new InvalidOperationException("not offered by this compositor"));
        Step("data control (clipboard)", () =>
            session.Has("ext_data_control_manager_v1") ? "ext" :
            session.Has("zwlr_data_control_manager_v1") ? "wlr" :
            throw new InvalidOperationException("not offered by this compositor"));

        foreach (var output in session.Outputs)
        {
            Step($"capture {output.Name}", () =>
            {
                using var screen = new WaylandScreen(session, output.Name);
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) screen.Capture();
                double each = clock.Elapsed.TotalMilliseconds / 10;
                string file = Path.GetFullPath($"vncsuite-capture-{output.Name}.png");
                Png.Write(file, screen.Pixels, screen.Width, screen.Height);
                return $"{screen.Width}x{screen.Height}, format 0x{screen.Format:X8}, transform {output.Transform}, " +
                       $"{each:F0} ms per frame, {screen.Pixels.Distinct().Count()} colours\n" +
                       $"      open {file} and check that it looks like the screen";
            });
        }

        Step("virtual keyboard and pointer", () =>
        {
            using var screen = new WaylandScreen(session, null);
            using var seat = new WaylandSeat(session, screen);
            var input = seat.CreateInput();
            input.Key(Keysym.ShiftL, true);
            input.Key(Keysym.ShiftL, false);
            input.Key(0xFFED, true); // Hyper_L: invisible, but forces a second keymap upload
            input.ReleaseAll();
            input.Pointer(screen.Width / 2, screen.Height / 2, 0);
            session.Connection.Roundtrip();
            return $"accepted; the pointer should now be in the middle of {screen.Output.Name}";
        });

        Step("clipboard read", () =>
        {
            var clipboard = new WaylandClipboard(session);
            session.Connection.Roundtrip();
            return clipboard.Read() is { } text ? $"{text.Length} characters on the clipboard" : "no text on the clipboard";
        });

        Step("loopback viewer", () =>
        {
            using var screen = new WaylandScreen(session, null);
            using var seat = new WaylandSeat(session, screen);
            using var server = new VncServer(
                new ServerOptions { Port = 0, LocalOnly = true, Password = "selftest", ViewOnly = true },
                screen, seat.CreateInput, null);
            server.Start();
            var clock = Stopwatch.StartNew();
            using var client = VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", server.Port, "selftest"))
                .GetAwaiter().GetResult();
            using var received = new ManualResetEventSlim();
            client.Updated += _ => received.Set();
            client.Start();
            return received.Wait(TimeSpan.FromSeconds(10))
                ? $"first frame after {clock.ElapsedMilliseconds} ms"
                : throw new TimeoutException("no frame arrived");
        });
    }

    /// <summary>Types known text into whatever window has focus, to check the virtual keyboard.</summary>
    public static int TypeTest()
    {
        const string shifted = "Hello World! (shift held)";
        const string plain = "Grüße, àèìòù € @#{}[] 123 (no shift)";
        Console.WriteLine("Click into an empty text editor. Typing starts in 6 seconds. It should read:");
        Console.WriteLine($"  {shifted}\n  {plain}");
        Thread.Sleep(6000);

        using var session = WaylandSession.Open(new LinuxPlatform());
        using var screen = new WaylandScreen(session, null);
        using var seat = new WaylandSeat(session, screen);
        var input = seat.CreateInput();

        void Tap(uint keysym)
        {
            input.Key(keysym, true);
            input.Key(keysym, false);
            Thread.Sleep(15);
        }

        foreach (char c in shifted)
        {
            bool shift = Keymap.TryFixed(c, out _, out bool needs) && needs;
            if (shift) input.Key(Keysym.ShiftL, true);
            Tap(Keysym.FromChar(c));
            if (shift) input.Key(Keysym.ShiftL, false);
        }
        Tap(Keysym.Return);
        foreach (var rune in plain.EnumerateRunes()) Tap(Keysym.FromChar(rune.Value));
        session.Connection.Roundtrip();
        Console.WriteLine("Done.");
        return 0;
    }
}
