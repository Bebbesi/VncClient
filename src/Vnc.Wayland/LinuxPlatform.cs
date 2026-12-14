using System.Runtime.InteropServices;
using System.Text;

namespace Vnc.Wayland;

public sealed class LinuxPlatform : IWaylandPlatform
{
    private const string LibC = "libc.so.6";
    private const int AfUnix = 1, SockStream = 1, CloseOnExec = 0x80000, SolSocket = 1, ScmRights = 1;
    private const int MsgNoSignal = 0x4000, MsgCmsgCloExec = 0x40000000, ShutdownBoth = 2, Interrupted = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVector
    {
        public nint Base;
        public nint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MessageHeader
    {
        public nint Name;
        public int NameLength;
        public nint Vectors;
        public nint VectorCount;
        public nint Control;
        public nint ControlLength;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Fd;
        public short Events, Returned;
    }

    [DllImport(LibC, SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
    [DllImport(LibC, SetLastError = true)] private static extern int connect(int fd, byte[] address, int length);
    [DllImport(LibC, SetLastError = true)] private static extern nint sendmsg(int fd, ref MessageHeader message, int flags);
    [DllImport(LibC, SetLastError = true)] private static extern nint recvmsg(int fd, ref MessageHeader message, int flags);
    [DllImport(LibC)] private static extern int shutdown(int fd, int how);
    [DllImport(LibC, SetLastError = true)] private static extern int close(int fd);
    [DllImport(LibC, SetLastError = true)] private static extern int memfd_create(string name, uint flags);
    [DllImport(LibC, SetLastError = true)] private static extern int ftruncate(int fd, long length);
    [DllImport(LibC, SetLastError = true)] private static extern nint mmap(nint address, nint length, int protection, int flags, int fd, long offset);
    [DllImport(LibC)] private static extern int munmap(nint address, nint length);
    [DllImport(LibC, SetLastError = true)] private static extern int pipe2(int[] fds, int flags);
    [DllImport(LibC, SetLastError = true)] private static extern nint read(int fd, ref byte buffer, nint count);
    [DllImport(LibC, SetLastError = true)] private static extern nint write(int fd, ref byte buffer, nint count);
    [DllImport(LibC, SetLastError = true)] private static extern int poll(ref PollDescriptor fds, nuint count, int timeout);
    [DllImport(LibC)] private static extern uint getuid();

    private static WaylandException Error(string what) =>
        new($"{what} failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}.");

    /// <summary>Also finds the compositor from an SSH session, where the variables are usually unset.</summary>
    public static string SocketPath()
    {
        string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } dir
            ? dir
            : $"/run/user/{getuid()}";
        if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } name)
            return name.StartsWith('/') ? name : Path.Combine(runtime, name);

        var found = Directory.Exists(runtime)
            ? Directory.GetFileSystemEntries(runtime, "wayland-*").Where(p => !p.EndsWith(".lock")).Order().FirstOrDefault()
            : null;
        return found ?? throw new WaylandException("No Wayland compositor found. Set WAYLAND_DISPLAY and XDG_RUNTIME_DIR.");
    }

    public IWireTransport Connect()
    {
        string path = SocketPath();
        var bytes = Encoding.UTF8.GetBytes(path);
        if (bytes.Length > 107) throw new WaylandException("The Wayland socket path is too long.");
        var address = new byte[110]; // sa_family_t, then a 108 byte path
        address[0] = AfUnix;
        bytes.CopyTo(address, 2);

        int fd = socket(AfUnix, SockStream | CloseOnExec, 0);
        if (fd < 0) throw Error("socket");
        if (connect(fd, address, address.Length) != 0)
        {
            var error = Error($"Connecting to {path}");
            close(fd);
            throw error;
        }
        return new SocketTransport(fd);
    }

    public ISharedMemory CreateSharedMemory(int size) => new Mapping(size);

    public (int Read, int Write) CreatePipe()
    {
        var fds = new int[2];
        if (pipe2(fds, CloseOnExec) != 0) throw Error("pipe2");
        return (fds[0], fds[1]);
    }

    public byte[] ReadToEnd(int fd, int limit, TimeSpan timeout)
    {
        var result = new MemoryStream();
        var chunk = new byte[4096];
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (result.Length < limit)
        {
            var descriptor = new PollDescriptor { Fd = fd, Events = 1 };
            int wait = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (poll(ref descriptor, 1, wait) <= 0) break;
            nint n = read(fd, ref chunk[0], chunk.Length);
            if (n <= 0) break;
            result.Write(chunk, 0, (int)n);
        }
        return result.ToArray();
    }

    public void WriteAll(int fd, ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        for (int sent = 0; sent < copy.Length;)
        {
            nint n = write(fd, ref copy[sent], copy.Length - sent);
            if (n <= 0)
            {
                if (Marshal.GetLastPInvokeError() == Interrupted) continue;
                return; // the reader went away
            }
            sent += (int)n;
        }
    }

    public void Close(int fd) => close(fd);

    private sealed class Mapping : ISharedMemory
    {
        private nint _address;
        private readonly int _size;

        public int Fd { get; }

        public Mapping(int size)
        {
            _size = size;
            Fd = memfd_create("vncsuite", 1 /* close on exec */);
            if (Fd < 0) throw Error("memfd_create");
            if (ftruncate(Fd, size) != 0 || (_address = mmap(0, size, 3 /* read, write */, 1 /* shared */, Fd, 0)) == -1)
            {
                var error = Error("Mapping shared memory");
                close(Fd);
                throw error;
            }
        }

        public unsafe Span<byte> Bytes => _address != 0 ? new Span<byte>((void*)_address, _size) : default;

        public void Dispose()
        {
            if (_address == 0) return;
            munmap(_address, _size);
            close(Fd);
            _address = 0;
        }
    }

    private sealed class SocketTransport(int fd) : IWireTransport
    {
        // struct cmsghdr { size_t len; int level; int type; } followed by the descriptors.
        private const int ControlHeader = 16, ControlSpace = 24, ReceiveControl = 16 + 4 * 28;

        private bool _closed;

        public unsafe void Send(ReadOnlySpan<byte> data, int passed)
        {
            byte* control = stackalloc byte[ControlSpace];
            int sent = 0;
            fixed (byte* start = data)
            {
                while (sent < data.Length)
                {
                    var vector = new IoVector { Base = (nint)(start + sent), Length = data.Length - sent };
                    var message = new MessageHeader { Vectors = (nint)(&vector), VectorCount = 1 };
                    if (passed >= 0 && sent == 0)
                    {
                        *(nint*)control = ControlHeader + sizeof(int);
                        *(int*)(control + 8) = SolSocket;
                        *(int*)(control + 12) = ScmRights;
                        *(int*)(control + ControlHeader) = passed;
                        message.Control = (nint)control;
                        message.ControlLength = ControlSpace;
                    }
                    nint n = sendmsg(fd, ref message, MsgNoSignal);
                    if (n < 0)
                    {
                        if (Marshal.GetLastPInvokeError() == Interrupted) continue;
                        throw Error("sendmsg");
                    }
                    sent += (int)n;
                }
            }
        }

        public unsafe int Receive(Span<byte> buffer, Queue<int> fds)
        {
            byte* control = stackalloc byte[ReceiveControl];
            fixed (byte* start = buffer)
            {
                while (true)
                {
                    var vector = new IoVector { Base = (nint)start, Length = buffer.Length };
                    var message = new MessageHeader
                    {
                        Vectors = (nint)(&vector), VectorCount = 1,
                        Control = (nint)control, ControlLength = ReceiveControl,
                    };
                    nint n = recvmsg(fd, ref message, MsgCmsgCloExec);
                    if (n < 0)
                    {
                        if (Marshal.GetLastPInvokeError() == Interrupted) continue;
                        return 0;
                    }

                    nint used = message.ControlLength;
                    for (nint offset = 0; offset + ControlHeader <= used;)
                    {
                        nint length = *(nint*)(control + offset);
                        if (length < ControlHeader) break;
                        if (*(int*)(control + offset + 8) == SolSocket && *(int*)(control + offset + 12) == ScmRights)
                            for (nint i = ControlHeader; i + sizeof(int) <= length; i += sizeof(int))
                                fds.Enqueue(*(int*)(control + offset + i));
                        offset += (length + 7) & ~(nint)7;
                    }
                    return (int)n;
                }
            }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            shutdown(fd, ShutdownBoth); // wakes a blocked receive
            close(fd);
        }
    }
}
