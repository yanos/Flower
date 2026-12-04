using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Avalonia.Headless.XUnit;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

using Xunit;

namespace Flower.Tests.UI.ViewModels;

// Songs given to an unpaired device - dropped, or chosen with File > Import -
// are copied into Local, the one library folder Flower owns, even when other
// library folders come first. See MainViewModel.AddDroppedSongsAsync.
[Collection("PlatformDataDirectory")]
public class ImportIntoLocalTests : PinnedDataDirectory
{
    private readonly string _flower;

    public ImportIntoLocalTests()
    {
        _flower = Path.Combine(DataDirectory, "Flower");
        FlowerFolder.OverrideForThisFlow = _flower;
    }

    public override void Dispose()
    {
        FlowerFolder.OverrideForThisFlow = null;
        base.Dispose();
    }

    [AvaloniaFact]
    public async Task An_unpaired_import_is_copied_into_Local_before_any_other_library_folder()
    {
        var settings = new AppSettings();
        settings.LibraryPaths = [Path.Combine(DataDirectory, "Music"), FlowerFolder.LocalPathFor(settings)];
        Directory.CreateDirectory(settings.LibraryPaths[0]);
        var vm = Own(MainViewModelHarness.Build(new Library(new List<Track>()), new MainPlaylist(new List<Track>()), settings)).Main;
        var song = TaggedAudioFile.Create(Path.Combine(DataDirectory, "Desktop"), "song.wav", "Song", artist: "Grouper", album: "Shade");

        await vm.AddDroppedSongsAsync([song]);

        Assert.True(File.Exists(Path.Combine(_flower, FlowerFolder.LocalName, "Grouper", "Shade", "song.wav")));
        Assert.True(File.Exists(song));
    }
}
