using System.Buffers.Binary;
using System.Text;

namespace Vnc.Wayland;

public sealed class WaylandException(string message) : Exception(message);

/// <summary>A descriptor argument: passed beside the message rather than inside it.</summary>
public readonly record struct Descriptor(int Fd);

/// <summary>One event from the compositor. Arguments are read in protocol order.</summary>
public sealed class WireEvent(int opcode, byte[] body, Queue<int> fds)
{
    private int _position;

    public int Opcode { get; } = opcode;

    public uint UInt()
    {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(_position));
        _position += 4;
        return value;
    }

    public int Int() => (int)UInt();

    public string String()
    {
        int length = (int)UInt(); // includes the terminating NUL
        if (length == 0) return "";
        var text = Encoding.UTF8.GetString(body, _position, length - 1);
        _position += length + 3 & ~3;
        return text;
    }

    public int Fd() => fds.TryDequeue(out int fd) ? fd : throw new WaylandException("A file descriptor was expected.");
}

/// <summary>
/// The Wayland wire protocol. Events are dispatched on a single reader thread, so handlers
/// must not block and must not call <see cref="Roundtrip"/>.
/// </summary>
public sealed class Connection : IDisposable
{
    public const uint Display = 1;
    private const uint ServerIds = 0xFF000000;

    /// <summary>Placeholder argument that <see cref="Create"/> replaces with the allocated id.</summary>
    public static readonly object NewId = new();

    private readonly IWireTransport _transport;
    private readonly object _sendLock = new();
    private readonly Dictionary<uint, (string Interface, Action<WireEvent>? Handler)> _objects = [];
    private readonly Queue<uint> _free = [];
    private readonly Queue<int> _fds = [];
    private readonly ManualResetEvent _dead = new(false);
    private uint _next = 2;
    private volatile bool _closed;

    public string? Failure { get; private set; }

    public Connection(IWireTransport transport)
    {
        _transport = transport;
        _objects[Display] = ("wl_display", OnDisplay);
        new Thread(ReadLoop) { IsBackground = true, Name = "wayland" }.Start();
    }

    /// <summary>Sends a request that creates an object, keeping ids in the order they reach the wire.</summary>
    public uint Create(string interfaceName, Action<WireEvent>? handler, uint target, int opcode, params object[] args)
    {
        lock (_sendLock)
        {
            uint id;
            lock (_objects)
            {
                if (!_free.TryDequeue(out id)) id = _next++;
                _objects[id] = (interfaceName, handler);
            }
            var copy = (object[])args.Clone();
            for (int i = 0; i < copy.Length; i++)
                if (ReferenceEquals(copy[i], NewId))
                    copy[i] = id;
            Send(target, opcode, copy);
            return id;
        }
    }

    /// <summary>Registers a handler for an object the compositor created.</summary>
    public void Adopt(uint id, string interfaceName, Action<WireEvent> handler)
    {
        lock (_objects) _objects[id] = (interfaceName, handler);
    }

    public void Send(uint target, int opcode, params object[] args)
    {
        var (message, fd) = Marshal(target, opcode, args);
        lock (_sendLock)
        {
            ThrowIfDead();
            _transport.Send(message, fd);
        }
    }

    internal static (byte[] Message, int Fd) Marshal(uint target, int opcode, object[] args)
    {
        var body = new MemoryStream();
        var writer = new BinaryWriter(body);
        int fd = -1;
        writer.Write(target);
        writer.Write(0); // size and opcode, filled in below
        foreach (var arg in args)
        {
            switch (arg)
            {
                case uint u: writer.Write(u); break;
                case int i: writer.Write(i); break;
                case Descriptor d: fd = d.Fd; break;
                case string s:
                    var bytes = Encoding.UTF8.GetBytes(s);
                    writer.Write(bytes.Length + 1);
                    writer.Write(bytes);
                    writer.Write(new byte[(bytes.Length + 1 + 3 & ~3) - bytes.Length]);
                    break;
                default:
                    throw new ArgumentException($"Unsupported argument type {arg.GetType().Name}.");
            }
        }
        var message = body.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)(message.Length << 16 | opcode));
        return (message, fd);
    }

    /// <summary>Waits for the compositor to have processed everything sent so far.</summary>
    public void Roundtrip()
    {
        using var done = new ManualResetEvent(false);
        Create("wl_callback", _ => done.Set(), Display, 0, NewId);
        if (!Wait(done, TimeSpan.FromSeconds(5)))
            throw new WaylandException("The compositor stopped responding.");
    }

    public bool Wait(WaitHandle handle, TimeSpan timeout)
    {
        int index = WaitHandle.WaitAny([handle, _dead], timeout);
        if (index == 1) ThrowIfDead();
        return index == 0;
    }

    private void ThrowIfDead()
    {
        if (Failure is not null) throw new WaylandException(Failure);
    }

    private void OnDisplay(WireEvent e)
    {
        if (e.Opcode == 0) // error
        {
            uint id = e.UInt(), code = e.UInt();
            string message = e.String();
            string name;
            lock (_objects) name = _objects.TryGetValue(id, out var o) ? o.Interface : "object";
            throw new WaylandException($"Compositor error on {name}@{id}, code {code}: {message}");
        }
        uint deleted = e.UInt();
        lock (_objects)
        {
            if (_objects.Remove(deleted) && deleted < ServerIds) _free.Enqueue(deleted);
        }
    }

    private void ReadLoop()
    {
        var buffer = new byte[1 << 16];
        int filled = 0;
        try
        {
            while (!_closed)
            {
                int n = _transport.Receive(buffer.AsSpan(filled), _fds);
                if (n <= 0) break;
                filled += n;

                int offset = 0;
                while (filled - offset >= 8)
                {
                    uint id = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset));
                    uint word = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 4));
                    int size = (int)(word >> 16);
                    if (size < 8) throw new WaylandException("Malformed message from the compositor.");
                    if (filled - offset < size) break;

                    Action<WireEvent>? handler;
                    lock (_objects) handler = _objects.TryGetValue(id, out var o) ? o.Handler : null;
                    handler?.Invoke(new WireEvent((int)(word & 0xFFFF), buffer.AsSpan(offset + 8, size - 8).ToArray(), _fds));
                    offset += size;
                }
                buffer.AsSpan(offset, filled - offset).CopyTo(buffer);
                filled -= offset;
            }
            if (!_closed) Failure = "The connection to the compositor was lost.";
        }
        catch (Exception e)
        {
            Failure = e.Message;
        }
        finally
        {
            Failure ??= "The Wayland connection is closed.";
            _dead.Set();
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _transport.Dispose();
    }
}
