using System;
using System.IO;

namespace Flower.Services;

// What a file looks like from the outside: enough to notice it has been
// written to.
public static class FileStamp
{
    public static string? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool SameLength(string a, string b) => a.Split(':')[0] == b.Split(':')[0];

    // The file's length when the stamp was taken; null without a stamp.
    public static long? LengthOf(string? stamp) =>
        stamp != null && long.TryParse(stamp.AsSpan(0, Math.Max(0, stamp.IndexOf(':'))), out var length)
            ? length
            : null;
}
