using System.Diagnostics;
using System.Runtime.InteropServices;
using Vnc.Host;
using Vnc.Protocol;

/// <summary>
/// Exercises real screen capture and input injection. Injected events are intercepted by
/// low-level hooks before any application sees them, so nothing is typed or clicked.
/// </summary>
static class RealDesktop
{
    private delegate nint HookProc(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Window;
        public uint Message;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    [DllImport("user32.dll")] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, int thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg message, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);

    public static async Task<int> Run()
    {
        SetProcessDpiAwarenessContext(-4);
        using var screen = new GdiScreen();
        using var server = new VncServer(new ServerOptions { Port = 0, LocalOnly = true }, screen,
            () => new WindowsInput(screen), null);
        server.Start();

        var clock = Stopwatch.StartNew();
        using var client = await VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", server.Port, ""));
        var first = new TaskCompletionSource<(int Colors, long Milliseconds)>();
        client.Updated += _ => first.TrySetResult((client.Framebuffer.Distinct().Count(), clock.ElapsedMilliseconds));
        client.Start();
        var (colors, elapsed) = await first.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Console.WriteLine($"capture: {client.Width}x{client.Height}, {colors} distinct colours, first frame after {elapsed} ms");

        Profile(screen);
        bool switching = await CheckSwitching(client);

        bool clipboardWorks = CheckClipboard();

        var events = CheckInput(screen);
        foreach (var line in events) Console.WriteLine("  " + line);
        return colors > 1 && clipboardWorks && switching ? 0 : 1;
    }

    public static async Task<int> RunScreens()
    {
        SetProcessDpiAwarenessContext(-4);
        using var screen = new GdiScreen();
        using var server = new VncServer(new ServerOptions { Port = 0, LocalOnly = true, ViewOnly = true }, screen,
            () => new WindowsInput(screen), null);
        server.Start();
        using var client = await VncClient.ConnectAsync(new VncClientOptions("127.0.0.1", server.Port, ""));
        client.Start();
        for (int i = 0; i < 500 && client.Screens is null; i++) await Task.Delay(10);
        Console.WriteLine($"all: {client.Width}x{client.Height}; {string.Join(", ", client.Screens?.Names ?? [])}");
        return await CheckSwitching(client) ? 0 : 1;
    }

    /// <summary>Switches through this PC's monitors and checks the size the viewer ends up with.</summary>
    private static async Task<bool> CheckSwitching(VncClient client)
    {
        var monitors = GdiScreen.Monitors();
        if (monitors.Count < 2)
        {
            Console.WriteLine("screen switching: skipped, only one monitor");
            return true;
        }
        var all = (client.Width, client.Height);
        bool ok = client.Screens is { } list && list.Names.Count == monitors.Count && list.Current == -1 && list.HasAll;
        foreach (int index in Enumerable.Range(0, monitors.Count).Append(-1))
        {
            var wanted = index < 0 ? all : (monitors[index].Width, monitors[index].Height);
            var clock = Stopwatch.StartNew();
            client.SelectScreen(index);
            while (clock.ElapsedMilliseconds < 5000 && (client.Screens?.Current != index || (client.Width, client.Height) != wanted))
                await Task.Delay(10);
            bool switched = client.Screens?.Current == index && (client.Width, client.Height) == wanted;
            Console.WriteLine($"screen {(index < 0 ? "all" : index + 1)}: {client.Width}x{client.Height} " +
                              $"after {clock.ElapsedMilliseconds} ms {(switched ? "" : "FAILED")}");
            ok &= switched;
        }
        return ok;
    }

    private static bool CheckClipboard()
    {
        var clipboard = new WindowsClipboard();
        string? previous = clipboard.Read();
        if (previous is null)
        {
            Console.WriteLine("clipboard: skipped, it does not currently hold text");
            return true;
        }
        uint version = clipboard.Version;
        clipboard.Write("vnc-test\nsecond line");
        bool ok = clipboard.Read() == "vnc-test\r\nsecond line" && clipboard.Version != version;
        clipboard.Write(previous);
        Console.WriteLine($"clipboard: {(ok ? "round trip works" : "FAILED")}");
        return ok;
    }

    private static void Profile(GdiScreen screen)
    {
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 10; i++) screen.Capture();
        double capture = clock.Elapsed.TotalMilliseconds / 10;

        foreach (var (name, id) in new[] { ("zrle", Encodings.Zrle), ("hextile", Encodings.Hextile), ("raw", Encodings.Raw) })
        {
            using var encoder = new FrameEncoder();
            using var decoder = new FrameDecoder(PixelFormat.Bgrx32);
            var message = new RfbWriter();
            var whole = new RfbRect(0, 0, screen.Width, screen.Height);
            clock.Restart();
            encoder.Write(message, screen.Pixels, screen.Width, whole, id);
            double encode = clock.Elapsed.TotalMilliseconds;
            var data = message.ToArray();
            var target = new uint[screen.Width * screen.Height];
            clock.Restart();
            decoder.Decode(new RfbReader(new MemoryStream(data, 12, data.Length - 12)), id, whole, target, screen.Width);
            Console.WriteLine($"{name}: capture {capture:F0} ms, encode {encode:F0} ms, decode {clock.Elapsed.TotalMilliseconds:F0} ms, {data.Length / 1024} KiB");
        }
    }

    private static List<string> CheckInput(GdiScreen screen)
    {
        var seen = new List<string>();
        nint Record(int code, nint message, nint data, bool mouse)
        {
            // Both hook structures keep the extra-info tag at a different offset.
            nint extra = Marshal.ReadIntPtr(data, mouse ? 24 : 16);
            if (code >= 0 && extra == WindowsInput.Marker)
            {
                seen.Add(mouse
                    ? $"mouse 0x{message:X} at {Marshal.ReadInt32(data)},{Marshal.ReadInt32(data, 4)}"
                    : $"key 0x{message:X} vk=0x{Marshal.ReadInt32(data):X2} scan=0x{Marshal.ReadInt32(data, 4):X} flags=0x{Marshal.ReadInt32(data, 8):X2}");
                return 1;
            }
            return CallNextHookEx(0, code, message, data);
        }

        HookProc keys = (c, m, d) => Record(c, m, d, false), mouse = (c, m, d) => Record(c, m, d, true);
        nint module = GetModuleHandle(null);
        nint keyHook = SetWindowsHookEx(13, keys, module, 0), mouseHook = SetWindowsHookEx(14, mouse, module, 0);
        if (keyHook == 0 || mouseHook == 0) throw new InvalidOperationException("Could not install the test hooks.");
        try
        {
            var input = new WindowsInput(screen);
            var worker = new Thread(() =>
            {
                foreach (uint keysym in new uint[] { 'a', 0x20AC, Keysym.Return, 0xFF51, Keysym.ControlL, 'c' })
                    input.Key(keysym, true);
                input.ReleaseAll();
                input.Pointer(100, 100, 0);
                input.Pointer(100, 100, 8);
                input.Pointer(100, 100, 0);
            });
            worker.Start();
            var until = Stopwatch.StartNew();
            while (until.ElapsedMilliseconds < 1500)
            {
                PeekMessage(out _, 0, 0, 0, 1);
                Thread.Sleep(1);
            }
            worker.Join();
        }
        finally
        {
            UnhookWindowsHookEx(keyHook);
            UnhookWindowsHookEx(mouseHook);
            GC.KeepAlive(keys);
            GC.KeepAlive(mouse);
        }
        return seen;
    }
}
