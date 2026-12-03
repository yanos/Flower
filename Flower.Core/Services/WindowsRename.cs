using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Flower.Services;

// A rename over an existing file in one step, as rename(2) does. MoveFileEx
// refuses with access denied while anything has the file open, even only to
// read its attributes; POSIX semantics replace it all the same, and handles
// already open keep the old file.
[SupportedOSPlatform("windows")]
internal static class WindowsRename
{
    private const uint Delete = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint ReplaceIfExists = 0x1;
    private const uint PosixSemantics = 0x2;

    private const int InvalidFunction = 1;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;
    private const int AccessDenied = 5;

    public static void Replace(string source, string target)
    {
        target = Path.GetFullPath(target);
        using var handle = CreateFileW(Path.GetFullPath(source), Delete | Synchronize,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            throw Failure(Marshal.GetLastPInvokeError(), source);

        // FILE_RENAME_INFO: flags, a root handle, the name's length in bytes, the name.
        var nameOffset = 2 * IntPtr.Size + sizeof(uint);
        var nameBytes = target.Length * sizeof(char);
        var size = nameOffset + nameBytes + IntPtr.Size;
        var bytes = new byte[size];
        BitConverter.TryWriteBytes(bytes, ReplaceIfExists | PosixSemantics);
        BitConverter.TryWriteBytes(bytes.AsSpan(2 * IntPtr.Size), (uint)nameBytes);
        MemoryMarshal.AsBytes(target.AsSpan()).CopyTo(bytes.AsSpan(nameOffset));
        var info = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(bytes, 0, info, size);
            if (SetFileInformationByHandle(handle, FileRenameInfoEx, info, (uint)size))
                return;

            var error = Marshal.GetLastPInvokeError();
            if (error is not (InvalidFunction or NotSupported or InvalidParameter))
                throw Failure(error, target);
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }

        // A filesystem or a Windows older than 10 1809 with no POSIX renames.
        handle.Dispose();
        File.Move(source, target, overwrite: true);
    }

    private static Exception Failure(int error, string path)
    {
        var message = $"{Path.GetFileName(path)}: {new Win32Exception(error).Message}";
        return error == AccessDenied
            ? new UnauthorizedAccessException(message)
            : new IOException(message, unchecked((int)0x80070000 | error));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, IntPtr info, uint size);
}
