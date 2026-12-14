using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Vnc.Linux;

/// <summary>Writes 0x00RRGGBB pixels as an RGB PNG, so a captured frame can be inspected.</summary>
internal static class Png
{
    public static void Write(string path, uint[] pixels, int width, int height)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bits per channel
        header[9] = 2; // RGB

        var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    uint p = pixels[y * width + x];
                    (row[1 + x * 3], row[2 + x * 3], row[3 + x * 3]) = ((byte)(p >> 16), (byte)(p >> 8), (byte)p);
                }
                zlib.Write(row);
            }
        }

        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", data.ToArray());
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream file, string type, byte[] body)
    {
        var tagged = new byte[4 + body.Length];
        Encoding.ASCII.GetBytes(type, tagged);
        body.CopyTo(tagged, 4);

        var number = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
        file.Write(number);
        file.Write(tagged);

        uint crc = 0xFFFFFFFF;
        foreach (byte b in tagged)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        file.Write(number);
    }
}
