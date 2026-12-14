using System.Text;

namespace Vnc.Protocol;

/// <summary>RFB security type 2: DES challenge/response keyed by the password.</summary>
public static class VncAuth
{
    public static byte[] Respond(string password, ReadOnlySpan<byte> challenge)
    {
        var bytes = Encoding.Latin1.GetBytes(password);
        var key = new byte[8];
        bytes.AsSpan(0, Math.Min(8, bytes.Length)).CopyTo(key);
        return Encrypt(key, challenge);
    }

    /// <summary>DES-ECB with each key byte bit-reversed, as every VNC implementation does.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        var mirrored = new byte[8];
        for (int i = 0; i < 8; i++)
        {
            int b = key[i], r = 0;
            for (int bit = 0; bit < 8; bit++)
                r |= (b >> bit & 1) << (7 - bit);
            mirrored[i] = (byte)r;
        }

        return Des.Encrypt(mirrored, data);
    }
}
