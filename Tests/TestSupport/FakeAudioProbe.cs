using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

using Flower.Services;

namespace Flower.Tests.TestSupport;

// Decodes the two kinds of file these suites make without FFmpeg: the PCM a
// WAV really holds, whatever its header says, and an MP3's frames
// (SyntheticMp3). Tags are no part of either, as with a real decoder.
public sealed class FakeAudioProbe : IAudioProbe
{
    public bool CanDecode { get; set; } = true;

    public DecodedAudio? Decode(string path)
    {
        if (!CanDecode)
            return null;

        var bytes = File.ReadAllBytes(path);
        var (audio, perSecond) = bytes.AsSpan().StartsWith("RIFF"u8) ? Wav(bytes) : SyntheticMp3.Audio(bytes);
        return new DecodedAudio(
            TimeSpan.FromSeconds(perSecond == 0 ? 0 : (double)audio.Length / perSecond),
            Convert.ToHexStringLower(SHA256.HashData(audio.Span)));
    }

    private static (ReadOnlyMemory<byte> Audio, int PerSecond) Wav(byte[] bytes)
    {
        var perSecond = 0;
        for (var at = 12; at + 8 <= bytes.Length;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 4));
            var body = at + 8;
            if (bytes.AsSpan(at, 4).SequenceEqual("fmt "u8))
                perSecond = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(body + 8));
            if (bytes.AsSpan(at, 4).SequenceEqual("data"u8))
                return (bytes.AsMemory(body, Math.Min(size, bytes.Length - body)), perSecond);
            at = body + size + (size & 1);
        }

        return (default, 0);
    }
}

// Silent constant-bitrate MP3 frames: enough for TagLib to read a length and
// a bitrate off, and to tag.
public static class SyntheticMp3
{
    // MPEG-1 Layer III, 44.1 kHz stereo, by bitrate index.
    private static readonly int[] Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];

    public static string Create(
        string root, string relativePath, string title, TimeSpan duration, int bitrate = 128,
        string artist = "Artist", string album = "Album")
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var frame = new byte[144 * bitrate * 1000 / 44100];
        new byte[] { 0xFF, 0xFB, (byte)(Array.IndexOf(Bitrates, bitrate) << 4), 0x00 }.CopyTo(frame, 0);
        using (var stream = File.Create(path))
        {
            for (var frames = duration.TotalSeconds * 44100 / 1152; frames > 0; frames--)
                stream.Write(frame);
        }

        using var file = TagLib.File.Create(path);
        file.Tag.Title = title;
        file.Tag.Performers = [artist];
        file.Tag.Album = album;
        file.Save();
        return path;
    }

    public static (ReadOnlyMemory<byte> Audio, int PerSecond) Audio(byte[] bytes)
    {
        var start = 0;
        if (bytes.Length > 10 && bytes.AsSpan().StartsWith("ID3"u8))
            start = 10 + (bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9]);
        var end = bytes.Length > 128 && bytes.AsSpan(bytes.Length - 128).StartsWith("TAG"u8) ? bytes.Length - 128 : bytes.Length;
        while (start < end && bytes[start] == 0)
            start++;
        if (start + 4 > end || bytes[start] != 0xFF)
            return (default, 0);
        return (bytes.AsMemory(start, end - start), Bitrates[bytes[start + 2] >> 4] * 125);
    }
}
