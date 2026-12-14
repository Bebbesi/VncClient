using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Vnc.Host;
using Vnc.Protocol;

namespace Vnc.App;

public partial class App : Application
{
    private VncServer? _headless;
    private GdiScreen? _headlessScreen;
    private Mutex? _running; // tells the uninstaller that the program is open

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        _running = new Mutex(false, "VncSuite.Running");

        var args = e.Args;
        // A windowed program has no console; borrow the caller's so that messages are visible.
        if (args.Length > 0) AttachConsole(-1);
        string? Option(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        string password = Option("--password") ?? Environment.GetEnvironmentVariable("VNC_PASSWORD") ?? "";

        try
        {
            if (args.Contains("--serve"))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                int? monitor = int.TryParse(Option("--screen"), out int n) ? n - 1 : null;
                _headlessScreen = new GdiScreen(monitor);
                var screen = _headlessScreen;
                _headless = new VncServer(new ServerOptions
                {
                    Port = int.TryParse(Option("--port"), out int port) ? port : 5900,
                    Password = password,
                    LocalOnly = args.Contains("--local"),
                    ViewOnly = args.Contains("--view-only"),
                }, screen, () => new WindowsInput(screen), new WindowsClipboard());
                _headless.Log += Console.WriteLine;
                _headless.Start();
            }
            else if (Option("--connect") is { } address)
            {
                if (!VncAddress.TryParse(address, out var host, out int port))
                    throw new ArgumentException($"Not a valid address: {address}");
                var client = await VncClient.ConnectAsync(new VncClientOptions(host, port, password));
                RemoteWindow.Open(client, args.Contains("--view-only"));
            }
            else
            {
                var window = new MainWindow();
                if (args.Contains("--share")) window.ShowSharePage();
                window.Show();
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            if (!args.Contains("--serve"))
                MessageBox.Show(error.Message, "VNC", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.AppendAllText(Path.Combine(Settings.Folder, "error.log"), $"{DateTime.Now:s} {e.Exception}\n");
        }
        catch (IOException) { }
        MessageBox.Show(e.Exception.Message, "VNC", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _headless?.Dispose();
        _headlessScreen?.Dispose();
        base.OnExit(e);
    }
}
