using AppKit;

using Foundation;

using ObjCRuntime;

namespace Flower.MacOS;

// Cmd+A, C, V, X and Z in an open or save panel. AppKit reaches the panel's
// file list and fields through the Edit menu's key equivalents, and Flower's
// menu bar has no Edit menu, so without this those keys do nothing there
// (Select All among the files to replace, for one). Avalonia's own windows
// handle the same keys themselves and are left alone.
internal static class ApplePanelEditKeys
{
    private static NSObject? _monitor;

    public static void Install() =>
        _monitor ??= NSEvent.AddLocalMonitorForEventsMatchingMask(NSEventMask.KeyDown, OnKeyDown);

    // Null swallows the key, though the binding's delegate is not annotated so.
    private static NSEvent OnKeyDown(NSEvent e)
    {
        if (e.Window is not NSSavePanel)
            return e;
        if (ActionFor(e) is not { } action)
            return e;
        return NSApplication.SharedApplication.SendAction(new Selector(action), null, e.Window) ? null! : e;
    }

    private static string? ActionFor(NSEvent e)
    {
        var modifiers = e.ModifierFlags & NSEventModifierMask.DeviceIndependentModifierFlagsMask
            & (NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask
               | NSEventModifierMask.AlternateKeyMask | NSEventModifierMask.ControlKeyMask);
        var key = e.CharactersIgnoringModifiers?.ToLowerInvariant();
        if (modifiers == NSEventModifierMask.CommandKeyMask)
        {
            return key switch
            {
                "a" => "selectAll:",
                "c" => "copy:",
                "v" => "paste:",
                "x" => "cut:",
                "z" => "undo:",
                _ => null,
            };
        }
        if (modifiers == (NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ShiftKeyMask) && key == "z")
            return "redo:";
        return null;
    }
}
