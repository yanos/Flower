using System;
using System.Collections.Generic;
using System.Globalization;

using Flower.Models;

namespace Flower.Services;

// How good a file is, as docs/SYNC-PLAN.md orders it: lossless over lossy;
// within lossless, bit depth then sample rate; within lossy, bitrate.
public sealed record AudioQuality(string Format, bool IsLossless, int BitsPerSample, int SampleRate, int Bitrate)
{
    // A retag can move a computed bitrate by a little, and that is no downgrade.
    private const double BitrateTolerance = 0.9;

    public static AudioQuality Of(Track track) =>
        Of(track, track.Path is { } path ? System.IO.Path.GetExtension(path) : track.OriginFileExtension);

    public static AudioQuality Of(Track track, string? extension)
    {
        var kind = (extension ?? "").TrimStart('.').ToLowerInvariant();
        var codec = track.Codec ?? "";
        var isAlac = codec.Contains("alac", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("Apple Lossless", StringComparison.OrdinalIgnoreCase);
        var lossless = kind is "flac" or "wav" or "aif" or "aiff" or "ape" or "dsf" or "alac"
            // An MP4 says how deep its samples are only when it is ALAC.
            || kind == "m4a" && (isAlac || track.BitsPerSample > 0);
        var format = kind switch
        {
            "m4a" => lossless ? "ALAC" : "AAC",
            "aif" => "AIFF",
            "dsf" => "DSD",
            "ogg" => "Ogg",
            "opus" => "Opus",
            "" => "Unknown format",
            _ => kind.ToUpperInvariant(),
        };
        return new AudioQuality(format, lossless, track.BitsPerSample, track.SampleRate, track.Bitrate);
    }

    // Unknown values never make a file worse: nothing is refused on a guess.
    public bool IsWorseThan(AudioQuality other)
    {
        if (IsLossless != other.IsLossless)
            return !IsLossless;

        if (!IsLossless)
            return Bitrate > 0 && other.Bitrate > 0 && Bitrate < other.Bitrate * BitrateTolerance;

        // One bit at megahertz does not compare with PCM.
        if (BitsPerSample == 1 || other.BitsPerSample == 1)
            return false;
        if (BitsPerSample > 0 && other.BitsPerSample > 0 && BitsPerSample != other.BitsPerSample)
            return BitsPerSample < other.BitsPerSample;
        return SampleRate > 0 && other.SampleRate > 0 && SampleRate < other.SampleRate;
    }

    // "FLAC 16-bit/44.1 kHz", "MP3 192 kbps".
    public override string ToString()
    {
        var parts = new List<string>();
        if (IsLossless)
        {
            if (BitsPerSample > 0)
                parts.Add($"{BitsPerSample}-bit");
            if (SampleRate > 0)
                parts.Add((SampleRate / 1000.0).ToString("0.###", CultureInfo.CurrentCulture) + " kHz");
        }
        else if (Bitrate > 0)
        {
            parts.Add($"{Bitrate} kbps");
        }

        return parts.Count == 0 ? Format : $"{Format} {string.Join("/", parts)}";
    }
}
