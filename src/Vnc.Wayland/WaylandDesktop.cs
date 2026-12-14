using Vnc.Host;

namespace Vnc.Wayland;

/// <summary>
/// Screen, input and clipboard of one compositor connection, replaced when the compositor drops it.
/// That happens for instance when the monitor being captured is unplugged: a capture request already
/// on its way then names an output that no longer exists, which is a fatal protocol error. Viewers
/// stay connected through it.
/// </summary>
public sealed class WaylandDesktop : IScreenSelector, IClipboard, IDisposable
{
    private const int RetryMilliseconds = 500;

    private sealed record Link(WaylandSession Session, WaylandScreen Screen, WaylandSeat Seat, WaylandClipboard? Clipboard)
    {
        public bool Lost => Session.Connection.Failure is not null;

        public void Dispose()
        {
            Seat.Dispose();
            Screen.Dispose();
            Session.Dispose();
        }
    }

    private readonly Func<IWaylandPlatform> _platform;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private volatile Link _link;
    private uint _clipboardBase;
    private long _lastAttempt;
    private long? _failedSince;
    private bool _disposed;

    public WaylandDesktop(Func<IWaylandPlatform> platform, string? output, Action<string> log)
    {
        _platform = platform;
        _log = log;
        _link = Open(output, log);
    }

    private Link Open(string? output, Action<string>? log)
    {
        var session = WaylandSession.Open(_platform());
        WaylandScreen? screen = null;
        WaylandSeat? seat = null;
        try
        {
            screen = new WaylandScreen(session, output);
            seat = new WaylandSeat(session, screen);
            WaylandClipboard? clipboard = null;
            try
            {
                clipboard = new WaylandClipboard(session);
            }
            catch (WaylandException e)
            {
                log?.Invoke($"Clipboard sharing is off: {e.Message}");
            }
            return new Link(session, screen, seat, clipboard);
        }
        catch
        {
            seat?.Dispose();
            screen?.Dispose();
            session.Dispose();
            throw;
        }
    }

    /// <summary>How long the compositor has been unreachable; zero while all is well.</summary>
    public TimeSpan Unreachable
    {
        get
        {
            lock (_gate)
            {
                Recover();
                return _failedSince is { } since ? TimeSpan.FromMilliseconds(Environment.TickCount64 - since) : default;
            }
        }
    }

    private void Recover()
    {
        var old = _link;
        if (_disposed || !old.Lost) return;
        long now = Environment.TickCount64;
        if (_failedSince is null)
        {
            _failedSince = now;
            _log($"Lost the compositor connection ({old.Session.Connection.Failure}); reconnecting.");
        }
        else if (now - _lastAttempt < RetryMilliseconds)
        {
            return;
        }
        _lastAttempt = now;

        try
        {
            Link next;
            try
            {
                next = Open(old.Screen.Output.Name, null);
            }
            catch (WaylandException)
            {
                next = Open(null, null); // that monitor is gone
            }
            _clipboardBase += (old.Clipboard?.Version ?? 0) + 1;
            _link = next;
            old.Dispose();
            _failedSince = null;
            _log($"Reconnected; showing {next.Screen.Output}.");
        }
        catch (Exception e) when (e is WaylandException or IOException)
        {
            // Tried again on the next capture.
        }
    }

    // Screen. The server calls these under its capture lock.

    public int Width => _link.Screen.Width;
    public int Height => _link.Screen.Height;
    public uint[] Pixels => _link.Screen.Pixels;
    public IReadOnlyList<string> Screens => _link.Screen.Screens;
    public int Current => _link.Screen.Current;
    public bool CanShowAll => false;
    public string OutputName => _link.Screen.Output.Name;
    public Output Output => _link.Screen.Output;

    public void Select(int index) => _link.Screen.Select(index);

    public void Capture()
    {
        lock (_gate)
        {
            Recover();
            if (_link.Lost) return; // the last picture stays up meanwhile
            try
            {
                _link.Screen.Capture();
            }
            catch (WaylandException) when (_link.Lost)
            {
                Recover();
            }
        }
    }

    // Clipboard

    public uint Version
    {
        get
        {
            lock (_gate) return _clipboardBase + (_link.Clipboard?.Version ?? 0);
        }
    }

    public string? Read()
    {
        var link = _link;
        try
        {
            return link.Clipboard?.Read();
        }
        catch (WaylandException) when (link.Lost)
        {
            return null;
        }
    }

    public void Write(string text)
    {
        var link = _link;
        try
        {
            link.Clipboard?.Write(text);
        }
        catch (WaylandException) when (link.Lost) { }
    }

    // Input

    public IInputSink CreateInput() => new Input(this);

    /// <summary>One viewer's input, following the connection. Events during an outage are dropped.</summary>
    private sealed class Input(WaylandDesktop desktop) : IInputSink
    {
        private readonly object _lock = new();
        private Link? _link;
        private IInputSink? _sink;

        private void Send(Action<IInputSink> action)
        {
            lock (_lock)
            {
                var link = desktop._link;
                if (link != _link)
                {
                    _link = link;
                    _sink = link.Seat.CreateInput();
                }
                if (link.Lost) return;
                try
                {
                    action(_sink!);
                }
                catch (WaylandException) when (link.Lost) { }
            }
        }

        public void Key(uint keysym, bool down) => Send(s => s.Key(keysym, down));
        public void Pointer(int x, int y, int buttons) => Send(s => s.Pointer(x, y, buttons));
        public void ReleaseAll() => Send(s => s.ReleaseAll());
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _link.Dispose();
        }
    }
}
