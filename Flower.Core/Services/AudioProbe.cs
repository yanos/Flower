using System;
using System.IO;
using System.Security.Cryptography;

using FFAudio;

namespace Flower.Services;

// What decoding a whole file found: how much of it plays, and a hash of the
// samples, which tags and artwork do not touch. Length zero is a file that
// does not decode at all.
public sealed record DecodedAudio(TimeSpan Length, string SampleHash);

// The seam is for tests, which have no FFmpeg (see Tests/README.md).
public interface IAudioProbe
{
    // Null where this host cannot decode, which says nothing about the file.
    DecodedAudio? Decode(string path);
}

// The container's own idea of its length is no evidence that the audio is
// there: a FLAC, a WAV or a VBR MP3 cut in half still reports the whole.
public sealed class FfmpegAudioProbe : IAudioProbe
{
    public DecodedAudio? Decode(string path)
    {
        if (!Decoder.IsAvailable)
            return null;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        AudioFormat format = default;
        try
        {
            using var decoder = Decoder.OpenPath(path);
            format = decoder.Format;
            // The same samples at another rate or layout are not the same audio.
            hash.AppendData(BitConverter.GetBytes(format.SampleRate));
            hash.AppendData(BitConverter.GetBytes(format.Channels));

            var buffer = new byte[256 * 1024];
            int read;
            while ((read = decoder.Read(buffer)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                bytes += read;
            }
        }
        catch (Exception ex) when (ex is DecodeException or InvalidDataException)
        {
            // Whatever decoded before the damage is how much plays.
        }

        var seconds = bytes == 0 ? 0 : (double)bytes / format.BytesPerFrame / format.SampleRate;
        return new DecodedAudio(TimeSpan.FromSeconds(seconds), Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
