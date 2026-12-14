namespace Vnc.Wayland;

public sealed class Output
{
    internal uint Global, Version;
    internal volatile bool Described;
    public uint Id { get; internal set; }
    public string Name { get; internal set; } = "";
    public string Description { get; internal set; } = "";
    public int ModeWidth { get; internal set; }
    public int ModeHeight { get; internal set; }
    public int Transform { get; internal set; }
    public int X { get; internal set; }
    public int Y { get; internal set; }

    public override string ToString() => $"{Name} ({ModeWidth} x {ModeHeight})";
}

/// <summary>A compositor connection with its globals and outputs.</summary>
public sealed class WaylandSession : IDisposable
{
    private readonly Dictionary<string, (uint Name, uint Version)> _globals = [];
    private readonly List<Output> _outputs = [];
    private readonly uint _registry;
    private uint _shm, _seat;

    public IWaylandPlatform Platform { get; }
    public Connection Connection { get; }

    public IReadOnlyCollection<string> Globals
    {
        get { lock (_globals) return _globals.Keys.ToArray(); }
    }

    public IReadOnlyList<Output> Outputs
    {
        get { lock (_outputs) return _outputs.Where(o => o.Described).ToArray(); }
    }

    public uint Shm => _shm != 0 ? _shm : _shm = Bind("wl_shm", 1, null);
    public uint Seat => _seat != 0 ? _seat : _seat = Bind("wl_seat", 1, null);

    private WaylandSession(IWaylandPlatform platform)
    {
        Platform = platform;
        Connection = new Connection(platform.Connect());
        _registry = Connection.Create("wl_registry", OnRegistry, Connection.Display, 1, Connection.NewId);
    }

    public static WaylandSession Open(IWaylandPlatform platform)
    {
        var session = new WaylandSession(platform);
        try
        {
            session.Connection.Roundtrip(); // globals
            foreach (var output in session.Announced()) session.BindOutput(output);
            session.Connection.Roundtrip(); // output descriptions
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private Output[] Announced()
    {
        lock (_outputs) return _outputs.ToArray();
    }

    private void OnRegistry(WireEvent e)
    {
        if (e.Opcode == 0)
        {
            uint name = e.UInt();
            string interfaceName = e.String();
            uint version = e.UInt();
            if (interfaceName == "wl_output")
            {
                var output = new Output { Global = name, Version = Math.Min(4, version) };
                lock (_outputs) _outputs.Add(output);
                if (_opened) BindOutput(output); // plugged in later
            }
            else
            {
                lock (_globals) _globals.TryAdd(interfaceName, (name, version));
            }
        }
        else
        {
            uint name = e.UInt();
            lock (_outputs) _outputs.RemoveAll(o => o.Global == name);
        }
    }

    private bool _opened;

    private void BindOutput(Output output)
    {
        _opened = true;
        output.Id = Connection.Create("wl_output", e =>
        {
            switch (e.Opcode)
            {
                case 0: // geometry
                    output.X = e.Int();
                    output.Y = e.Int();
                    e.Int();
                    e.Int();
                    e.Int();
                    e.String();
                    e.String();
                    output.Transform = e.Int();
                    break;
                case 1: // mode
                    bool current = (e.UInt() & 1) != 0;
                    int width = e.Int(), height = e.Int();
                    if (current) (output.ModeWidth, output.ModeHeight) = (width, height);
                    if (output.Version < 2) output.Described = true; // no "done" event before version 2
                    break;
                case 2: // done: everything about the output has arrived
                    output.Described = true;
                    break;
                case 4:
                    output.Name = e.String();
                    break;
                case 5:
                    output.Description = e.String();
                    break;
            }
        }, _registry, 0, output.Global, "wl_output", output.Version, Connection.NewId);
    }

    public bool Has(string interfaceName)
    {
        lock (_globals) return _globals.ContainsKey(interfaceName);
    }

    public uint Version(string interfaceName)
    {
        lock (_globals) return _globals.TryGetValue(interfaceName, out var g) ? g.Version : 0;
    }

    public uint Bind(string interfaceName, uint maxVersion, Action<WireEvent>? handler)
    {
        (uint Name, uint Version) global;
        lock (_globals)
        {
            if (!_globals.TryGetValue(interfaceName, out global))
                throw new WaylandException($"This compositor does not offer {interfaceName}.");
        }
        uint version = Math.Min(maxVersion, global.Version);
        return Connection.Create(interfaceName, handler, _registry, 0, global.Name, interfaceName, version, Connection.NewId);
    }

    public void Dispose() => Connection.Dispose();
}
