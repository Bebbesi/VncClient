using System.Runtime.InteropServices;
using Vnc.Host;
using Vnc.Linux;
using Vnc.Protocol;

const string usage = """
    vncsuite                          open the app
    vncsuite --share                  open on the sharing page
    vncsuite --connect HOST[::PORT]   connect straight away   [--view-only]
    vncsuite --serve                  share without a window  [--port N] [--output NAME] [--view-only] [--local]
    vncsuite --outputs                list the screens that can be shared
    vncsuite --selftest               check that this system can be shared
    vncsuite --typetest               type sample text, to check the virtual keyboard

    Pass a password with --password, or set VNC_PASSWORD to keep it out of the process list.
    """;

string? Option(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

var known = new[] { "--share", "--connect", "--serve", "--outputs", "--selftest", "--typetest", "--view-only", "--local", "--port", "--output", "--password" };
var valued = new[] { "--connect", "--port", "--output", "--password" };
for (int i = 0; i < args.Length; i++)
{
    if (!known.Contains(args[i]))
    {
        Console.Error.WriteLine(usage);
        return args[i] is "--help" or "-h" ? 0 : 2;
    }
    if (valued.Contains(args[i])) i++;
}

string password = Option("--password") ?? Environment.GetEnvironmentVariable("VNC_PASSWORD") ?? "";

try
{
    if (args.Contains("--selftest")) return Diagnostics.SelfTest();
    if (args.Contains("--typetest")) return Diagnostics.TypeTest();
    if (args.Contains("--outputs"))
    {
        foreach (var output in LinuxHost.Outputs())
            Console.WriteLine($"{output.Name}\t{output.ModeWidth}x{output.ModeHeight}\t{output.Description}");
        return 0;
    }

    // Serving needs no display toolkit, so that it works from SSH and service files.
    if (args.Contains("--serve"))
    {
        var options = new ServerOptions
        {
            Port = int.TryParse(Option("--port"), out int port) ? port : 5900,
            Password = password,
            LocalOnly = args.Contains("--local"),
            ViewOnly = args.Contains("--view-only"),
        };
        using var stop = new ManualResetEventSlim();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Set();
        }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

        using var host = LinuxHost.Start(options, Option("--output"), Console.WriteLine);
        while (!stop.Wait(1000))
        {
            if (host.Failure is { } failure)
            {
                Console.Error.WriteLine(failure);
                return 1;
            }
        }
        return 0;
    }

    Ui.Initialize();
    if (Option("--connect") is { } address)
    {
        if (!VncAddress.TryParse(address, out var target, out int port))
            throw new ArgumentException($"Not a valid address: {address}");
        // No await here: GTK must stay on the thread that initialised it.
        var client = VncClient.ConnectAsync(new VncClientOptions(target, port, password)).GetAwaiter().GetResult();
        RemoteWindow.Open(client, args.Contains("--view-only"));
        Ui.Run();
    }
    else
    {
        var window = new MainWindow();
        if (args.Contains("--share")) window.ShowSharePage();
        window.Present();
        Ui.Run();
    }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e is DllNotFoundException
        ? $"A required system library is missing (GTK 4 is needed for the app): {e.Message}"
        : e.Message);
    return 1;
}
