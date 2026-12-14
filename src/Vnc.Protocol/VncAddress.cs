using System.Net;
using System.Net.Sockets;

namespace Vnc.Protocol;

/// <summary>Parses the address forms VNC users type: host, host:display, host::port and [v6]:display.</summary>
public static class VncAddress
{
    public static bool TryParse(string text, out string host, out int port)
    {
        text = text.Trim();
        host = text;
        port = 5900;
        string tail = "";

        if (text.StartsWith('['))
        {
            int end = text.IndexOf(']');
            if (end < 0) return false;
            host = text[1..end];
            tail = text[(end + 1)..];
        }
        else if (!(IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6))
        {
            int colon = text.IndexOf(':');
            if (colon >= 0)
            {
                host = text[..colon];
                tail = text[colon..];
            }
        }

        if (tail.Length > 0)
        {
            bool literal = tail.StartsWith("::");
            if (!tail.StartsWith(':') || !int.TryParse(tail.AsSpan(literal ? 2 : 1), out int number) || number < 0)
                return false;
            // A small number after a single colon is a display, as in other viewers.
            port = !literal && number < 100 ? 5900 + number : number;
        }
        return host.Length > 0 && !host.Any(char.IsWhiteSpace) && port is > 0 and <= 65535;
    }
}
