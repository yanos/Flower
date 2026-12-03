using System;
using System.IO;

namespace Flower.Services;

// A file written in full under a temporary name is flushed to disk before it
// is renamed over a song. Some filesystems write the rename first, so a power
// cut in between could leave the song empty (UF-47). AtomicJsonFile does the
// same for settings.
public static class DurableFile
{
    // Best effort: a file this cannot open is renamed as it was before,
    // rather than failing the save it is part of. Windows flushes only a
    // file opened for writing; elsewhere a read-only one flushes as well.
    public static void Flush(string path)
    {
        try
        {
            using var handle = File.OpenHandle(
                path, FileMode.Open, OperatingSystem.IsWindows() ? FileAccess.Write : FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
