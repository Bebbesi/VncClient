using Vnc.Host;
using Vnc.Wayland;

namespace Vnc.Linux;

/// <summary>Everything that shares this computer: the compositor side and the server.</summary>
internal sealed class LinuxHost : IDisposable
{
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(10);

    private readonly WaylandDesktop _desktop;

    public VncServer Server { get; }
    public string OutputName => _desktop.OutputName;

    /// <summary>Set once the compositor has stayed unreachable for a while.</summary>
    public string? Failure => _desktop.Unreachable > GiveUp ? "The compositor is gone." : null;

    private LinuxHost(WaylandDesktop desktop, VncServer server)
    {
        _desktop = desktop;
        Server = server;
    }

    public static IReadOnlyList<Output> Outputs()
    {
        using var session = WaylandSession.Open(new LinuxPlatform());
        return session.Outputs;
    }

    public static LinuxHost Start(ServerOptions options, string? output, Action<string> log)
    {
        var desktop = new WaylandDesktop(() => new LinuxPlatform(), output, log);
        VncServer? server = null;
        try
        {
            server = new VncServer(options, desktop, desktop.CreateInput, desktop);
            server.Log += log;
            server.Start();
            log($"Sharing output {desktop.Output}.");
            return new LinuxHost(desktop, server);
        }
        catch
        {
            server?.Dispose();
            desktop.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Server.Dispose(); // joins the client threads, which release their keys
        _desktop.Dispose();
    }
}
