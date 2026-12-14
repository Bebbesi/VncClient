using System.Text;
using Vnc.Host;

namespace Vnc.Wayland;

/// <summary>The clipboard through data-control, which works without a focused window.</summary>
public sealed class WaylandClipboard : IClipboard
{
    private const int Limit = 1 << 20;
    private static readonly string[] TextTypes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING", "TEXT"];

    private readonly WaylandSession _session;
    private readonly uint _manager, _device;
    private readonly string _ownType = $"application/x-vncsuite-{Environment.ProcessId}";
    private readonly object _lock = new();
    private readonly Dictionary<uint, List<string>> _offers = [];
    private uint _offer;     // the current selection, when another program owns it
    private string? _own;    // the current selection, when this program owns it
    private int _version;

    public uint Version => (uint)Volatile.Read(ref _version);

    public WaylandClipboard(WaylandSession session)
    {
        _session = session;
        string manager = session.Has("ext_data_control_manager_v1")
            ? "ext_data_control_manager_v1"
            : "zwlr_data_control_manager_v1";
        _manager = session.Bind(manager, 1, null);
        _device = session.Connection.Create("data_control_device", OnDevice, _manager, 1, Connection.NewId, session.Seat);
        session.Connection.Roundtrip();
    }

    private void OnDevice(WireEvent e)
    {
        switch (e.Opcode)
        {
            case 0: // data_offer: its types follow as events on the new object
                uint offer = e.UInt();
                var types = new List<string>();
                lock (_lock) _offers[offer] = types;
                _session.Connection.Adopt(offer, "data_control_offer", o =>
                {
                    if (o.Opcode != 0) return;
                    lock (_lock) types.Add(o.String());
                });
                break;
            case 1: // selection
                Select(e.UInt());
                break;
            case 3: // primary selection: not shared
                uint primary = e.UInt();
                if (primary != 0) Discard(primary);
                break;
        }
    }

    private void Select(uint offer)
    {
        uint previous;
        lock (_lock)
        {
            previous = _offer;
            _offer = 0;
            if (offer != 0 && _offers.TryGetValue(offer, out var types))
            {
                // Our own selection comes back as an offer; reading it would deadlock and echo.
                if (!types.Contains(_ownType))
                {
                    _offer = offer;
                    _own = null;
                    if (types.Any(TextTypes.Contains)) Interlocked.Increment(ref _version);
                }
            }
        }
        if (previous != 0 && previous != offer) Discard(previous);
        if (offer != 0 && offer != _offer) Discard(offer);
    }

    private void Discard(uint offer)
    {
        lock (_lock)
            if (!_offers.Remove(offer))
                return;
        _session.Connection.Send(offer, 1);
    }

    public string? Read()
    {
        uint offer;
        string? type;
        lock (_lock)
        {
            if (_own is not null) return _own;
            offer = _offer;
            type = offer != 0 && _offers.TryGetValue(offer, out var types)
                ? TextTypes.FirstOrDefault(types.Contains)
                : null;
        }
        if (type is null || _session.Connection.Failure is not null) return null;

        var platform = _session.Platform;
        var (read, write) = platform.CreatePipe();
        try
        {
            try
            {
                _session.Connection.Send(offer, 0, type, new Descriptor(write));
            }
            finally
            {
                platform.Close(write);
            }
            return Encoding.UTF8.GetString(platform.ReadToEnd(read, Limit, TimeSpan.FromSeconds(2)));
        }
        finally
        {
            platform.Close(read);
        }
    }

    public void Write(string text)
    {
        if (_session.Connection.Failure is not null) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        var connection = _session.Connection;
        uint source = 0;
        source = connection.Create("data_control_source", e =>
        {
            if (e.Opcode == 0) // send
            {
                e.String();
                int fd = e.Fd();
                // A slow reader must not stall the dispatch thread.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    _session.Platform.WriteAll(fd, bytes);
                    _session.Platform.Close(fd);
                });
            }
            else if (e.Opcode == 1) // cancelled: something else was copied
            {
                connection.Send(source, 1);
            }
        }, _manager, 0, Connection.NewId);

        foreach (string type in TextTypes.Append(_ownType))
            connection.Send(source, 0, type);
        lock (_lock) _own = text;
        connection.Send(_device, 0, source);
    }
}
