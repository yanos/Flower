using System.Collections.Generic;
using System.Threading.Tasks;

using Avalonia.Headless.XUnit;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.UI.ViewModels.Settings;

// Where added songs go (SongPathFormat): a device's own format while it is on
// its own, its server's while paired - shown, never edited or saved over the
// device's own. See docs/SYNC-PLAN.md, "Where added songs go".
[Collection("PlatformDataDirectory")]
public class SongPathFormatSettingsTests : PinnedDataDirectory
{
    private static AppSettings OwnFormat() => new()
    {
        ImportFolderFormat = "{Artist}",
        RenameImportsFromTags = false,
    };

    private static void PairWithBasement(AppSettings settings, SongPathFormatDto? format)
    {
        settings.PairedServerFingerprint = "server-fp";
        settings.PairedServerAlias = "Basement";
        settings.PairedServerSongPathFormat = format;
    }

    private MainViewModel Build(AppSettings settings) =>
        Own(MainViewModelHarness.Build(new Library(new List<Track>()), new MainPlaylist(new List<Track>()), settings)).Main;

    [AvaloniaFact]
    public async Task On_its_own_a_device_edits_and_files_by_its_own_format()
    {
        var settings = OwnFormat();
        var vm = Build(settings);
        var panel = new SettingsViewModel(new LocalSettingsBackend(vm));
        await panel.LoadAsync(TestContext.Current.CancellationToken);

        Assert.True(panel.CanEditSongPathFormat);
        Assert.Equal("{Artist}", panel.SongFolderFormat);
        panel.SongFolderFormat = "{Genre}/{Album}";
        await panel.SaveAsync(TestContext.Current.CancellationToken);

        Assert.Equal("{Genre}/{Album}", settings.ImportFolderFormat);
        Assert.Equal(new SongPathFormat("{Genre}/{Album}", null), vm.ImportPathFormat);
    }

    [AvaloniaFact]
    public async Task Paired_it_shows_the_servers_format_read_only_and_keeps_its_own()
    {
        var settings = OwnFormat();
        PairWithBasement(settings, new SongPathFormatDto("{Album}", "{Title}"));
        var vm = Build(settings);
        var panel = new SettingsViewModel(new LocalSettingsBackend(vm));
        await panel.LoadAsync(TestContext.Current.CancellationToken);

        Assert.False(panel.CanEditSongPathFormat);
        Assert.Equal("{Album}", panel.SongFolderFormat);
        Assert.True(panel.RenamesSongsFromTags);
        Assert.Equal("{Title}", panel.SongFileNameFormat);
        Assert.Contains("The server decides", panel.SongPathFormatNote);

        await panel.SaveAsync(TestContext.Current.CancellationToken);

        Assert.Equal("{Artist}", settings.ImportFolderFormat);
        Assert.Equal(new SongPathFormat("{Album}", "{Title}"), vm.ImportPathFormat);
    }

    [AvaloniaFact]
    public void Paired_to_a_server_not_yet_heard_from_it_files_by_the_default()
    {
        var settings = OwnFormat();
        PairWithBasement(settings, null);

        Assert.Equal(SongPathFormat.Default, Build(settings).ImportPathFormat);
    }
}
