using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

using CommunityToolkit.Mvvm.DependencyInjection;

using Microsoft.Extensions.Logging;

using Flower.Services;
using Flower.ViewModels;

namespace Flower.Views;

// What it decides lives in ReplaceFilesViewModel; this is the file picker and
// Cancel, which raises Cancelled for whichever host it is in.
public partial class ReplaceFilesView : UserControl
{
    public ReplaceFilesView() => InitializeComponent();

    public event EventHandler? Cancelled;

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Cancelled?.Invoke(this, EventArgs.Empty);

    private async void ChooseButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ReplaceFilesViewModel viewModel
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = viewModel.ChooseLabel.TrimEnd('…'),
            AllowMultiple = !viewModel.IsSingle,
            FileTypeFilter =
            [
                new FilePickerFileType("Songs")
                {
                    Patterns = [.. AudioFormats.Extensions.Select(ext => "*." + ext)],
                    MimeTypes = ["audio/*"],
                    AppleUniformTypeIdentifiers = ["public.audio"],
                },
                FilePickerFileTypes.All,
            ],
        });

        var picked = new List<(string Path, string Name)>();
        foreach (var file in files)
        {
            try
            {
                if (await LocalPathOfAsync(file, viewModel) is { } path)
                    picked.Add((path, file.Name));
            }
            catch (Exception ex)
            {
                Ioc.Default.GetService<ILogger<ReplaceFilesView>>()?
                    .LogWarning(ex, "Could not read the chosen file {Name}", file.Name);
                // Still counted, as a file that could not be read.
                picked.Add((file.Name, file.Name));
            }
            finally
            {
                file.Dispose();
            }
        }

        await viewModel.AddFilesAsync(picked);
    }

    // A phone's picker lends the file through a stream, for as long as it is
    // open: an Android content URI has no path, and iOS's is out of bounds
    // afterwards.
    private static async System.Threading.Tasks.Task<string?> LocalPathOfAsync(IStorageFile file, ReplaceFilesViewModel viewModel)
    {
        if (!OperatingSystem.IsIOS() && !OperatingSystem.IsAndroid())
            return file.TryGetLocalPath();

        var copy = Path.Combine(viewModel.TemporaryFolder, Guid.NewGuid().ToString("N") + Path.GetExtension(file.Name));
        await using var source = await file.OpenReadAsync();
        await using var target = File.Create(copy);
        await source.CopyToAsync(target);
        return copy;
    }
}
