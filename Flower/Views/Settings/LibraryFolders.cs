using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Platform.Storage;

using Flower.Services;
using Flower.ViewModels;

namespace Flower.Views.Settings;

// What the two Library sections do with a folder.
internal static class LibraryFolders
{
    public static async Task AddAsync(Control view)
    {
        if (view.DataContext is SettingsViewModel settings && await PickAsync(view) is { } path)
            settings.AddLibraryPath(path);
    }

    public static async Task<string?> PickAsync(Control view)
    {
        if (TopLevel.GetTopLevel(view)?.StorageProvider is not { } storage)
            return null;

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a music folder",
            AllowMultiple = false,
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public static void Remove(Control view, object? sender)
    {
        if (view.DataContext is SettingsViewModel settings && sender is Button { Tag: LibraryPathRow row })
            settings.RemoveLibraryPathCommand.Execute(row);
    }

    public static void Reveal(object? sender)
    {
        if (sender is Button { Tag: LibraryPathRow row })
            PlatformShell.OpenFolder(row.Path);
    }
}
