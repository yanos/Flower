using System.Collections.Generic;
using System.Threading.Tasks;

namespace Flower.Services;

// One open dialog that takes songs and folders of them together, for File >
// Import. Set by a head whose platform has one (Flower.MacOS: NSOpenPanel),
// before Avalonia starts; null elsewhere, where Avalonia's pickers take files
// or a folder but never both, and the menu offers one item for each.
public interface IPlatformImportPicker
{
    // The local paths chosen, empty when the dialog was cancelled.
    Task<IReadOnlyList<string>> PickAsync(string title);
}

public static class PlatformImportPicker
{
    public static IPlatformImportPicker? Current { get; set; }
}
