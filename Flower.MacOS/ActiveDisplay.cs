using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

using Microsoft.Extensions.Logging;

using Avalonia.Threading;

using Flower.Logging;

namespace Flower.MacOS;

// Avalonia.Native starts its render timer once, at startup, from a display
// link on the active displays, and throws when there is none (-6661,
// kCVReturnInvalidDisplay): a launch while the display slept, such as the
// relaunch after an update, crashed (Sentry FLOWER-APP-A). So Main waits for
// a display first, asking the same CoreVideo call Avalonia does.
static class ActiveDisplay
{
    const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";

    [DllImport(CoreVideo)]
    static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr displayLink);

    [DllImport(CoreVideo)]
    static extern void CVDisplayLinkRelease(IntPtr displayLink);

    static int? _refusal;
    static TimeSpan _waited;

    public static void WaitForOne()
    {
        var clock = Stopwatch.StartNew();
        int result;
        IntPtr link;
        while ((result = CVDisplayLinkCreateWithActiveCGDisplays(out link)) != 0)
        {
            _refusal ??= result;
            Thread.Sleep(TimeSpan.FromSeconds(2));
        }
        CVDisplayLinkRelease(link);
        _waited = clock.Elapsed;
    }

    // Logging starts with App, after WaitForOne, so the wait is logged on the
    // UI thread's first turn instead.
    public static void LogWait()
    {
        if (_refusal is not int refusal)
            return;

        Dispatcher.UIThread.Post(() => AppLogging.CreateLogger("Flower.MacOS.ActiveDisplay").LogInformation(
            "Waited {Seconds:0}s for an active display (CoreVideo {Result}) before starting", _waited.TotalSeconds, refusal));
    }
}
