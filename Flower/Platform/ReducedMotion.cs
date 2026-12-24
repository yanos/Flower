using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;

using Flower.Services;

namespace Flower.Platform;

// Whether the OS (or, in a browser, the browser) is set to show less motion:
// what opens and slides then does so at once. Avalonia has no word for it.
// The phones answer through their heads (IAccessibilitySettings).
public static partial class ReducedMotion
{
    public static bool IsOn
    {
        get
        {
            try
            {
                if (PlatformAccessibility.Current is { } phone)
                    return phone.ReduceMotion;
                if (OperatingSystem.IsBrowser())
                    return PrefersReducedMotion();
                if (OperatingSystem.IsMacOS())
                    return OnMacOS();
                if (OperatingSystem.IsWindows())
                    return SystemParametersInfo(GetClientAreaAnimation, 0, out var animates, 0) && animates == 0;
                return OperatingSystem.IsLinux() && Gnome.Value is { IsCompletedSuccessfully: true, Result: true };
            }
            catch (Exception)
            {
                // Not worth failing an animation over.
                return false;
            }
        }
    }

    [JSImport("prefersReducedMotion", BrowserLocation.ModuleName)]
    private static partial bool PrefersReducedMotion();

    // Settings > Accessibility > Display > Reduce motion.
    private static bool OnMacOS()
    {
        var workspace = SendMsg(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace"));
        return workspace != IntPtr.Zero
            && SendMsgBool(workspace, sel_registerName("accessibilityDisplayShouldReduceMotion")) != 0;
    }

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern IntPtr objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern IntPtr sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendMsg(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
    private static extern byte SendMsgBool(IntPtr receiver, IntPtr selector);

    // SPI_GETCLIENTAREAANIMATION: Settings > Accessibility > Animation effects.
    private const uint GetClientAreaAnimation = 0x1042;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, out int value, uint update);

    // GNOME's Reduce Animation, which other desktops also set. Asked once, off
    // the UI thread; until it answers, or with no gsettings, motion stays on.
    private static readonly Lazy<Task<bool>> Gnome = new(() => Task.Run(async () =>
    {
        using var process = Process.Start(new ProcessStartInfo("gsettings", "get org.gnome.desktop.interface enable-animations")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        return process != null && (await process.StandardOutput.ReadToEndAsync()).Trim() == "false";
    }));
}
