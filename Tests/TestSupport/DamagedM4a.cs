using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Flower.Tests.TestSupport;

// An m4a TagLib reads but refuses to save, the way real ones are found: stray
// bytes after the audio, which read as a box longer than the file.
public static class DamagedM4a
{
    public static string CreateFile(string directory, string name = "damaged.m4a")
    {
        using var bytes = new MemoryStream();
        bytes.Write(Box("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0M4A mp42")));
        // A time scale, without which the length reads as not a number.
        var header = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), 1000);
        bytes.Write(Box("moov", Box("mvhd", header)));
        bytes.Write(Box("mdat", new byte[64]));
        bytes.Write([0xCB, 0x88, 0x00, 0x00, 0x4B, 0xE2, 0x6E, 0xB2]);
        bytes.Write(new byte[32]);

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    private static byte[] Box(string type, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4));
        body.CopyTo(box, 8);
        return box;
    }
}
