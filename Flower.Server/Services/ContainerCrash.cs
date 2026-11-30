using System.Runtime.InteropServices;

namespace Flower.Server.Services;

// Makes an unhandled exception end a container. The kernel ignores the abort
// that normally ends the process when it comes from process 1, which is what
// a server started straight from an image is: it printed the exception and
// then spun for ever, with nothing to make Docker restart it.
public static class ContainerCrash
{
    // For the crash report and the log to be written first.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    // What an abort exits with.
    private const int Aborted = 134;

    public static void EndProcessOnUnhandledException()
    {
        if (Environment.ProcessId != 1 || OperatingSystem.IsWindows())
            return;

        // A thread of its own: the one that crashed does not come back.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => new Thread(() =>
        {
            Thread.Sleep(Grace);
            _exit(Aborted);
        })
        { IsBackground = true }.Start();
    }

    [DllImport("libc")]
    private static extern void _exit(int status);
}
