using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Vnc.Wayland;

/// <summary>
/// Just enough of a wlroots-style compositor to run the Wayland code without Linux. It enforces
/// the rules a real one would kill the client for: object ids in order and exact argument sizes.
/// </summary>
sealed class FakeCompositor : IWaylandPlatform, IWireTransport
{
    private sealed class Memory(FakeCompositor owner, int fd, int size) : ISharedMemory
    {
        public readonly byte[] Data = new byte[size];
        public int Fd => fd;
        public Span<byte> Bytes => Data;
        public void Dispose() => owner._memories.TryRemove(fd, out _);
    }

    private sealed class Pipe
    {
        public readonly MemoryStream Data = new();
        public readonly ManualResetEvent Closed = new(false);
    }

    private static readonly (string Interface, uint Version)[] Globals =
    [
        ("wl_shm", 1), ("wl_seat", 7), ("wl_output", 4), ("zwlr_screencopy_manager_v1", 3),
        ("zwp_virtual_keyboard_manager_v1", 1), ("zwlr_virtual_pointer_manager_v1", 2), ("zwlr_data_control_manager_v1", 2),
    ];

    private readonly BlockingCollection<(byte[] Data, int[] Fds)> _events = [];
    private readonly ConcurrentDictionary<int, Memory> _memories = new();
    private readonly ConcurrentDictionary<int, Pipe> _pipes = new();
    private readonly Dictionary<uint, string> _objects = new() { [1] = "wl_display" };
    private readonly Dictionary<uint, byte[]> _pools = [];
    private readonly Dictionary<uint, (byte[] Memory, int Width, int Height, int Stride)> _buffers = [];
    private readonly Dictionary<uint, List<string>> _sources = [];
    private readonly List<string> _log = [];
    private byte[] _leftover = [];
    private uint _highest = 1, _serverId = 0xFF000000, _device, _selectionSource;
    private int _fd = 100;
    private string _external = "";

    public int Width = 64, Height = 48, Transform, Padding;
    public bool SecondOutput; // 32 x 24, to the left of the first
    public bool HoldDescription; // until DescribeSecond is called
    private uint _registry, _held;
    private readonly Dictionary<uint, int> _outputs = []; // wl_output object to its index
    private int _capturing;
    public uint Format = 1;
    public bool Inverted;
    public Func<int, int, uint> Picture = (x, y) => (uint)(x * 4 << 16 | y * 5 << 8 | (x + y));
    public string Keymap = "";
    public int KeymapUploads;
    public string? Violation;

    public string[] Log
    {
        get { lock (_log) return _log.ToArray(); }
    }

    public void ClearLog()
    {
        lock (_log) _log.Clear();
    }

    private void Note(string line)
    {
        lock (_log) _log.Add(line);
    }

    // Platform

    public IWireTransport Connect() => this;

    public ISharedMemory CreateSharedMemory(int size)
    {
        int fd = Interlocked.Increment(ref _fd);
        return _memories[fd] = new Memory(this, fd, size);
    }

    public (int Read, int Write) CreatePipe()
    {
        int fd = Interlocked.Add(ref _fd, 2);
        _pipes[fd - 1] = _pipes[fd] = new Pipe();
        return (fd - 1, fd);
    }

    public byte[] ReadToEnd(int fd, int limit, TimeSpan timeout)
    {
        var pipe = _pipes[fd];
        pipe.Closed.WaitOne(timeout);
        lock (pipe) return pipe.Data.ToArray();
    }

    public void WriteAll(int fd, ReadOnlySpan<byte> data)
    {
        var pipe = _pipes[fd];
        lock (pipe) pipe.Data.Write(data);
    }

    public void Close(int fd)
    {
        if (_pipes.TryGetValue(fd, out var pipe) && fd % 2 == _pipes.Where(p => p.Value == pipe).Max(p => p.Key) % 2)
            pipe.Closed.Set();
    }

    // Transport

    public int Receive(Span<byte> buffer, Queue<int> fds)
    {
        if (_leftover.Length == 0)
        {
            if (!_events.TryTake(out var next, Timeout.Infinite)) return 0;
            foreach (int fd in next.Fds) fds.Enqueue(fd);
            _leftover = next.Data;
        }
        int n = Math.Min(buffer.Length, _leftover.Length);
        _leftover.AsSpan(0, n).CopyTo(buffer);
        _leftover = _leftover[n..];
        return n;
    }

    public void Dispose() => _events.CompleteAdding();

    private void Emit(uint id, int opcode, params object[] args) => Emit(id, opcode, [], args);

    private void Emit(uint id, int opcode, int[] fds, params object[] args)
    {
        var body = new MemoryStream();
        var w = new BinaryWriter(body);
        w.Write(id);
        w.Write(0);
        foreach (var arg in args)
        {
            if (arg is string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                w.Write(bytes.Length + 1);
                w.Write(bytes);
                w.Write(new byte[(bytes.Length + 4 & ~3) - bytes.Length]);
            }
            else w.Write(arg is int i ? i : (int)(uint)arg);
        }
        var message = body.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), message.Length << 16 | opcode);
        if (!_events.IsAddingCompleted) _events.Add((message, fds));
    }

    private void Delete(uint id)
    {
        _objects.Remove(id);
        Emit(1u, 1, id);
    }

    public void Send(ReadOnlySpan<byte> data, int fd)
    {
        lock (_objects)
        {
            var body = data.ToArray();
            int position = 8;
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(body);
            int word = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
            if (word >>> 16 != body.Length || body.Length % 4 != 0) Violation = "bad message size";
            int opcode = word & 0xFFFF;

            uint U()
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(position));
                position += 4;
                return v;
            }
            string S()
            {
                int length = (int)U();
                string s = Encoding.UTF8.GetString(body, position, length - 1);
                position += length + 3 & ~3;
                return s;
            }
            uint New(string name)
            {
                uint n = U();
                if (n != _highest + 1 && (n > _highest || _objects.ContainsKey(n))) Violation = $"bad new id {n}";
                _highest = Math.Max(_highest, n);
                _objects[n] = name;
                return n;
            }

            if (!_objects.TryGetValue(id, out var kind))
            {
                Violation = $"request on unknown object {id}";
                return;
            }
            Handle(id, kind, opcode, fd, U, S, New);
            if (position != body.Length) Violation = $"{kind} request {opcode} has the wrong size";
        }
    }

    private void Handle(uint id, string kind, int opcode, int fd, Func<uint> u, Func<string> s, Func<string, uint> create)
    {
        switch (kind, opcode)
        {
            case ("wl_display", 0):
                uint callback = create("wl_callback");
                Emit(callback, 0, 0u);
                Delete(callback);
                break;
            case ("wl_display", 1):
                uint registry = _registry = create("wl_registry");
                for (int i = 0; i < Globals.Length; i++)
                    Emit(registry, 0, (uint)(i + 1), Globals[i].Interface, Globals[i].Version);
                if (SecondOutput) Emit(registry, 0, 100u, "wl_output", 4u);
                break;
            case ("wl_registry", 0):
                uint global = u();
                string name = s();
                u();
                uint bound = create(name);
                if (name == "wl_output" && global == 100 && HoldDescription)
                {
                    _outputs[bound] = 1;
                    _held = bound;
                }
                else if (name == "wl_output")
                {
                    int index = _outputs[bound] = global == 100 ? 1 : 0;
                    Emit(bound, 0, index == 1 ? -32 : 0, 0, 300, 200, 0, "make", "model", Transform);
                    Emit(bound, 1, 1u, index == 1 ? 32 : Width, index == 1 ? 24 : Height, 60000);
                    Emit(bound, 4, index == 1 ? "FAKE-2" : "FAKE-1");
                    Emit(bound, 2);
                }
                break;
            case ("wl_shm", 0):
                uint pool = create("wl_shm_pool");
                u(); // size
                _pools[pool] = _memories[fd].Data;
                break;
            case ("wl_shm_pool", 0):
                uint buffer = create("wl_buffer");
                u();
                _buffers[buffer] = (_pools[id], (int)u(), (int)u(), (int)u());
                u();
                break;
            case ("wl_shm_pool", 1) or ("wl_buffer", 0):
                Delete(id);
                break;
            case ("zwlr_screencopy_manager_v1", 0):
                uint frame = create("frame");
                u();
                _capturing = _outputs[u()];
                Emit(frame, 0, Format, _capturing == 1 ? 32 : Width, _capturing == 1 ? 24 : Height,
                    _capturing == 1 ? 32 * 4 : Stride);
                Emit(frame, 6);
                break;
            case ("frame", 0):
                Draw(_buffers[u()]);
                Emit(id, 1, Inverted ? 1u : 0u);
                Emit(id, 2, 0u, 0u, 0u);
                break;
            case ("frame", 1):
                Delete(id);
                break;
            case ("zwp_virtual_keyboard_manager_v1", 0):
                u();
                create("keyboard");
                break;
            case ("keyboard", 0):
                u();
                int size = (int)u();
                Keymap = Encoding.ASCII.GetString(_memories[fd].Data, 0, size - 1);
                KeymapUploads++;
                break;
            case ("keyboard", 1):
                u();
                Note($"key {u()} {u()}");
                break;
            case ("keyboard", 2):
                Note($"mods {u()} {u()} {u()} {u()}");
                break;
            case ("keyboard", 3):
                Delete(id);
                break;
            case ("zwlr_virtual_pointer_manager_v1", 0):
                u();
                create("pointer");
                break;
            case ("zwlr_virtual_pointer_manager_v1", 2):
                u();
                u();
                create("pointer");
                break;
            case ("pointer", 1):
                u();
                Note($"move {u()} {u()} {u()} {u()}");
                break;
            case ("pointer", 2):
                u();
                Note($"button {u()} {u()}");
                break;
            case ("pointer", 4):
                Note("frame");
                break;
            case ("pointer", 5):
                u();
                break;
            case ("pointer", 7):
                u();
                Note($"wheel {u()} {(int)u()} {(int)u()}");
                break;
            case ("pointer", 8):
                Delete(id);
                break;
            case ("zwlr_data_control_manager_v1", 0):
                _sources[create("source")] = [];
                break;
            case ("zwlr_data_control_manager_v1", 1):
                _device = create("device");
                u();
                break;
            case ("source", 0):
                _sources[id].Add(s());
                break;
            case ("source", 1):
                Delete(id);
                break;
            case ("device", 0):
                _selectionSource = u();
                Offer(_sources[_selectionSource]);
                break;
            case ("offer", 0):
                s();
                WriteAll(fd, Encoding.UTF8.GetBytes(_external));
                break;
            case ("offer", 1):
                _objects.Remove(id);
                break;
            default:
                Violation = $"unexpected request {opcode} on {kind}";
                break;
        }
    }

    private int Stride => Width * (Format is 0x34324752 or 0x34324742 ? 3 : 4) + Padding;

    private void Draw((byte[] Memory, int Width, int Height, int Stride) b)
    {
        for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            uint rgb = Picture(x, Inverted ? b.Height - 1 - y : y);
            byte red = (byte)(rgb >> 16), green = (byte)(rgb >> 8), blue = (byte)rgb;
            int at = y * b.Stride;
            var target = b.Memory.AsSpan();
            switch (Format)
            {
                case 0x34324742: // BGR888: red first in memory
                    (b.Memory[at + x * 3], b.Memory[at + x * 3 + 1], b.Memory[at + x * 3 + 2]) = (red, green, blue);
                    break;
                case 0x34324258: // XBGR8888
                    BinaryPrimitives.WriteUInt32LittleEndian(target[(at + x * 4)..], 0xFF000000u | (uint)(blue << 16 | green << 8 | red));
                    break;
                case 0x30335258: // XRGB2101010
                    BinaryPrimitives.WriteUInt32LittleEndian(target[(at + x * 4)..], (uint)(red << 22 | green << 12 | blue << 2));
                    break;
                default:
                    BinaryPrimitives.WriteUInt32LittleEndian(target[(at + x * 4)..], 0xFF000000u | rgb);
                    break;
            }
        }
    }

    /// <summary>Drops the client the way a compositor does: with a fatal protocol error.</summary>
    public void Fail()
    {
        lock (_objects) Emit(1u, 0, 1u, 0u, "invalid output");
    }

    // Monitors plugged in and out

    public void PlugSecond()
    {
        lock (_objects) Emit(_registry, 0, 100u, "wl_output", 4u);
    }

    public void DescribeSecond()
    {
        lock (_objects)
        {
            Emit(_held, 0, -32, 0, 300, 200, 0, "make", "model", 0);
            Emit(_held, 1, 1u, 32, 24, 60000);
            Emit(_held, 4, "FAKE-2");
            Emit(_held, 2);
        }
    }

    public void UnplugSecond()
    {
        lock (_objects) Emit(_registry, 1, 100u);
    }

    // Clipboard activity from "another program"

    private void Offer(IEnumerable<string> types)
    {
        uint offer = _serverId++;
        _objects[offer] = "offer";
        Emit(_device, 0, offer);
        foreach (var type in types) Emit(offer, 0, type);
        Emit(_device, 1, offer);
    }

    public void CopyExternally(string text)
    {
        lock (_objects)
        {
            _external = text;
            Offer(["text/plain;charset=utf-8"]);
        }
    }

    public string PasteExternally()
    {
        var (read, write) = CreatePipe();
        lock (_objects) Emit(_selectionSource, 0, [write], "text/plain;charset=utf-8");
        return Encoding.UTF8.GetString(ReadToEnd(read, 1 << 20, TimeSpan.FromSeconds(3)));
    }
}
