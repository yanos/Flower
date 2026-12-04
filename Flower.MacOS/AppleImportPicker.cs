using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using AppKit;

using Flower.Services;

using UniformTypeIdentifiers;

namespace Flower.MacOS;

// File > Import's dialog: one NSOpenPanel that takes songs, folders of them,
// or both at once - see Flower.Services.PlatformImportPicker.
public sealed class AppleImportPicker : IPlatformImportPicker
{
    public Task<IReadOnlyList<string>> PickAsync(string title)
    {
        var panel = NSOpenPanel.OpenPanel;
        panel.Message = title;
        panel.Prompt = "Import";
        panel.CanChooseFiles = true;
        panel.CanChooseDirectories = true;
        panel.AllowsMultipleSelection = true;
        // By extension, as the scan reads them: a format macOS has no type
        // for (ape, dsf) gets a dynamic one rather than being greyed out.
        panel.AllowedContentTypes = AudioFormats.Extensions
            .Select(ext => UTType.CreateFromExtension(ext))
            .OfType<UTType>()
            .ToArray();

        var picked = new TaskCompletionSource<IReadOnlyList<string>>();
        void Done(nint response) => picked.TrySetResult(
            response == (nint)(long)NSModalResponse.OK
                ? panel.Urls.Select(url => url.Path).OfType<string>().ToList()
                : []);

        // A sheet on the window, as Avalonia's own pickers are.
        if (NSApplication.SharedApplication.KeyWindow is { } window)
            panel.BeginSheet(window, Done);
        else
            panel.Begin(Done);
        return picked.Task;
    }
}
