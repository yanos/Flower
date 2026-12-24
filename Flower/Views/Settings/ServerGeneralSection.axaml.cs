using System.IO;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

using Flower.Services;
using Flower.ViewModels;

namespace Flower.Views.Settings;

public partial class ServerGeneralSection : UserControl
{
    public ServerGeneralSection() => InitializeComponent();

    private async void ChoosePicture_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel settings || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a picture for this server",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Images")
                {
                    Patterns = [.. LocalAlbumArtReader.ImageExtensions.Select(ext => "*" + ext)],
                },
            ],
        });
        if (files.FirstOrDefault() is not { } file)
            return;

        using (file)
        {
            await settings.SetIconPictureAsync(async () =>
            {
                await using var stream = await file.OpenReadAsync();
                using var bytes = new MemoryStream();
                await stream.CopyToAsync(bytes);
                return bytes.ToArray();
            });
        }
    }
}
