using System.IO;
using System.Windows.Input;

namespace Vnc.App;

/// <summary>A small dot shown over the remote desktop, which already draws the remote pointer.</summary>
internal static class DotCursor
{
    public static Cursor Create()
    {
        const int size = 32, center = 16;
        var stream = new MemoryStream();
        var w = new BinaryWriter(stream);
        int image = 40 + size * size * 4 + size * 4;

        w.Write((short)0); w.Write((short)2); w.Write((short)1);
        w.Write((byte)size); w.Write((byte)size); w.Write((short)0);
        w.Write((short)center); w.Write((short)center);
        w.Write(image); w.Write(22);

        w.Write(40); w.Write(size); w.Write(size * 2);
        w.Write((short)1); w.Write((short)32);
        w.Write(new byte[24]);
        for (int y = size - 1; y >= 0; y--)
        for (int x = 0; x < size; x++)
        {
            int dx = Math.Abs(x - center), dy = Math.Abs(y - center);
            int d = Math.Max(dx, dy);
            w.Write(d <= 1 ? 0xFFFFFFFFu : d == 2 ? 0xFF000000u : 0u);
        }
        w.Write(new byte[size * 4]);

        stream.Position = 0;
        return new Cursor(stream);
    }
}
