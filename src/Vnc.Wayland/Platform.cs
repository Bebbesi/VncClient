namespace Vnc.Wayland;

/// <summary>A connected compositor socket, able to pass file descriptors alongside bytes.</summary>
public interface IWireTransport : IDisposable
{
    /// <param name="fd">A descriptor to pass with the data, or -1.</param>
    void Send(ReadOnlySpan<byte> data, int fd);

    /// <returns>Bytes read, or 0 once the connection is closed. Received descriptors are queued.</returns>
    int Receive(Span<byte> buffer, Queue<int> fds);
}

public interface ISharedMemory : IDisposable
{
    int Fd { get; }
    Span<byte> Bytes { get; }
}

/// <summary>The operating system services the Wayland code needs, so tests can stand in for them.</summary>
public interface IWaylandPlatform
{
    IWireTransport Connect();
    ISharedMemory CreateSharedMemory(int size);
    (int Read, int Write) CreatePipe();
    byte[] ReadToEnd(int fd, int limit, TimeSpan timeout);
    void WriteAll(int fd, ReadOnlySpan<byte> data);
    void Close(int fd);
}
