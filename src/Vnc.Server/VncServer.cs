using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Vnc.Protocol;

namespace Vnc.Host;

public sealed record ServerOptions
{
    public int Port { get; init; } = 5900;
    public bool LocalOnly { get; init; }
    public string Password { get; init; } = "";
    public bool ViewOnly { get; init; }
    public string Name { get; init; } = Environment.MachineName;
}

/// <summary>Accepts viewers and shares one screen with all of them.</summary>
public sealed class VncServer : IDisposable
{
    private const int MaxClients = 8;
    private const int MaxFailures = 5;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(1);

    private readonly List<ClientSession> _sessions = [];
    private readonly Dictionary<IPAddress, (int Count, DateTime Last)> _failures = [];
    private readonly Stopwatch _sinceCapture = new();
    private readonly object _captureLock = new();
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;

    internal IScreenSource Screen { get; }
    internal Func<IInputSink> CreateInput { get; }
    internal IClipboard? Clipboard { get; }
    public ServerOptions Options { get; }
    public int Port { get; private set; }

    public event Action<string>? Log;
    public event Action? ClientsChanged;

    public VncServer(ServerOptions options, IScreenSource screen, Func<IInputSink> createInput, IClipboard? clipboard)
    {
        if (options.Password.Length == 0 && !options.LocalOnly)
            throw new ArgumentException("A password is required unless the server only accepts local connections.");
        Options = options;
        Screen = screen;
        CreateInput = createInput;
        Clipboard = clipboard;
    }

    public IReadOnlyList<string> Clients
    {
        get
        {
            lock (_sessions)
                return _sessions.Where(s => s.Ready).Select(s => s.Address).ToArray();
        }
    }

    public void Start()
    {
        if (Options.LocalOnly)
        {
            _listener = new TcpListener(IPAddress.Loopback, Options.Port);
        }
        else
        {
            _listener = new TcpListener(IPAddress.IPv6Any, Options.Port);
            _listener.Server.DualMode = true;
        }
        // A Windows socket option; elsewhere a second bind already fails on its own.
        if (OperatingSystem.IsWindows()) _listener.Server.ExclusiveAddressUse = true;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(AcceptLoop) { IsBackground = true, Name = "vnc-accept" }.Start();
        if (Clipboard is not null)
            new Thread(ClipboardLoop) { IsBackground = true, Name = "vnc-clipboard" }.Start();
        Report($"Listening on port {Port}.");
    }

    private void AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            IPAddress remote;
            try
            {
                tcp = _listener!.AcceptTcpClient();
                remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (_stop.IsCancellationRequested) return;
                Thread.Sleep(100);
                continue;
            }

            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();

            ClientSession session;
            lock (_sessions)
            {
                if (_sessions.Count >= MaxClients || IsLockedOut(remote))
                {
                    tcp.Dispose();
                    Report($"Refused {remote}.");
                    continue;
                }
                session = new ClientSession(this, tcp, remote);
                _sessions.Add(session);
            }
            session.Start();
        }
    }

    private bool IsLockedOut(IPAddress address)
    {
        lock (_failures)
            return _failures.TryGetValue(address, out var f) && f.Count >= MaxFailures && DateTime.UtcNow - f.Last < Lockout;
    }

    internal void RecordAuthentication(IPAddress address, bool success)
    {
        lock (_failures)
        {
            if (success)
            {
                _failures.Remove(address);
                return;
            }
            _failures.TryGetValue(address, out var f);
            int count = DateTime.UtcNow - f.Last < Lockout ? f.Count + 1 : 1;
            _failures[address] = (count, DateTime.UtcNow);
        }
    }

    /// <summary>Runs <paramref name="read"/> against a frame no older than one capture interval.</summary>
    internal T WithFrame<T>(Func<IScreenSource, T> read)
    {
        lock (_captureLock)
        {
            if (!_sinceCapture.IsRunning || _sinceCapture.ElapsedMilliseconds >= 25)
            {
                Screen.Capture();
                _sinceCapture.Restart();
            }
            return read(Screen);
        }
    }

    /// <summary>The screens on offer, or null if the source cannot switch. Use within <see cref="WithFrame"/>.</summary>
    internal ScreenList? Screens =>
        Screen is IScreenSelector s ? new ScreenList(s.Screens, s.Current, s.CanShowAll) : null;

    /// <summary>Switches the shared screen for every viewer.</summary>
    internal void SelectScreen(int index)
    {
        string name;
        lock (_captureLock)
        {
            if (Screen is not IScreenSelector selector || Screens?.Contains(index) != true || selector.Current == index)
                return;
            selector.Select(index);
            name = index < 0 ? "all screens" : selector.Screens[index];
            _sinceCapture.Reset();
        }
        Report($"Showing {name}.");
        ClientSession[] sessions;
        lock (_sessions) sessions = [.. _sessions];
        foreach (var session in sessions) session.Wake();
    }

    private void ClipboardLoop()
    {
        uint version = Clipboard!.Version;
        while (!_stop.Token.WaitHandle.WaitOne(400))
        {
            uint now = Clipboard.Version;
            if (now == version) continue;
            version = now;
            ClientSession[] targets;
            lock (_sessions) targets = _sessions.Where(s => s.Ready).ToArray();
            if (targets.Length == 0 || Clipboard.Read() is not { Length: > 0 } text) continue;
            foreach (var session in targets) session.SendClipboard(text);
        }
    }

    internal void DisconnectOthers(ClientSession keep)
    {
        ClientSession[] others;
        lock (_sessions) others = _sessions.Where(s => s != keep && s.Ready).ToArray();
        foreach (var s in others) s.Dispose();
    }

    public void Disconnect(string address)
    {
        ClientSession[] matches;
        lock (_sessions) matches = _sessions.Where(s => s.Address == address).ToArray();
        foreach (var s in matches) s.Dispose();
    }

    internal void Remove(ClientSession session)
    {
        lock (_sessions) _sessions.Remove(session);
        ClientsChanged?.Invoke();
    }

    internal void Announce() => ClientsChanged?.Invoke();

    internal void Report(string message) => Log?.Invoke(message);

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener?.Stop();
        ClientSession[] all;
        lock (_sessions) all = [.. _sessions];
        foreach (var s in all) s.Dispose();
        // Give each session a moment to release the keys and buttons it was holding.
        foreach (var s in all) s.Join(TimeSpan.FromSeconds(1));
    }
}
