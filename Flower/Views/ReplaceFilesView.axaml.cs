using System;
using System.IO;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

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

        // A phone copies each file as it is read, under the reading overlay;
        // the picker's files stay open until then.
        try
        {
            await viewModel.AddFilesAsync(
                [.. files.Select(file => new PickedFile(file.Path.ToString(), file.Name, () => LocalPathOfAsync(file, viewModel)))]);
        }
        finally
        {
            foreach (var file in files)
                file.Dispose();
        }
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
