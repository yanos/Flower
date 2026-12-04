using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.Sync;

// Flower's own folder is written to, moved within and deleted from, so it has
// to be Flower's - see FlowerFolder. These pin the line between a folder Flower
// may take and one somebody else made.
public class FlowerFolderTests : IDisposable
{
    private readonly string _music = Directory.CreateTempSubdirectory("flower-folder-music").FullName;
    private readonly string _folder;
    private readonly AppSettings _settings = new();

    public FlowerFolderTests()
    {
        _folder = Path.Combine(_music, "Flower");
        FlowerFolder.OverrideForThisFlow = _folder;
    }

    public void Dispose()
    {
        FlowerFolder.OverrideForThisFlow = null;
        TempDirectory.DeleteWhenReleased(_music);
    }

    private FlowerFolder Folder(Func<string, Task<bool>>? ask = null) =>
        new(_settings, () => Task.CompletedTask, NullLogger<FlowerFolder>.Instance) { AskToTakeOver = ask };

    [Fact]
    public async Task A_folder_that_is_not_there_is_made_and_marked_without_asking()
    {
        var asked = false;

        var claimed = await Folder(_ => { asked = true; return Task.FromResult(true); }).ClaimAsync();

        Assert.Equal(_folder, claimed);
        Assert.False(asked);
        Assert.True(File.Exists(Path.Combine(_folder, FlowerFolder.MarkerName)));
        Assert.Equal(_folder, FlowerFolder.UsablePath(_settings));
    }

    [Fact]
    public async Task A_folder_with_somebody_elses_files_is_not_written_to_with_nobody_to_ask()
    {
        TaggedAudioFile.Create(_folder, "theirs.wav", "Theirs");

        var claimed = await Folder(ask: null).ClaimAsync();

        Assert.Null(claimed);
        Assert.False(File.Exists(Path.Combine(_folder, FlowerFolder.MarkerName)));
        Assert.Null(FlowerFolder.UsablePath(_settings));
    }

    [Fact]
    public async Task A_folder_with_somebody_elses_files_is_taken_over_on_a_yes()
    {
        TaggedAudioFile.Create(_folder, "theirs.wav", "Theirs");

        var claimed = await Folder(_ => Task.FromResult(true)).ClaimAsync();

        Assert.Equal(_folder, claimed);
        Assert.True(File.Exists(Path.Combine(_folder, FlowerFolder.MarkerName)));
    }

    // A no is remembered as a folder of Flower's own beside it, so the
    // question is not asked again.
    [Fact]
    public async Task A_no_puts_Flowers_folder_beside_it_and_remembers_where()
    {
        TaggedAudioFile.Create(_folder, "theirs.wav", "Theirs");
        var asks = 0;
        var folder = Folder(_ => { asks++; return Task.FromResult(false); });

        var claimed = await folder.ClaimAsync();
        var again = await folder.ClaimAsync();

        Assert.Equal(Path.Combine(_music, "Flower 2"), claimed);
        Assert.Equal(claimed, again);
        Assert.Equal(claimed, _settings.FlowerFolderPath);
        Assert.Equal(1, asks);
        Assert.False(File.Exists(Path.Combine(_folder, FlowerFolder.MarkerName)));
    }

    // Finder's bookkeeping in an otherwise empty folder is not somebody's music.
    [Fact]
    public async Task A_folder_holding_only_a_DS_Store_is_free()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, ".DS_Store"), "");

        Assert.Equal(_folder, await Folder(ask: null).ClaimAsync());
    }

    // Downloads from before the folder existed sat straight in ~/Music. They
    // move in at the same relative paths; nothing else there is touched.
    [Fact]
    public void Old_downloads_move_into_the_folder_and_nothing_else_does()
    {
        var download = TaggedAudioFile.Create(_music, "Sonic Youth/Daydream Nation/01 Teen Age Riot.wav", "Teen Age Riot");
        var own = TaggedAudioFile.Create(_music, "Music/Media.localized/Music/a.wav", "Own");
        var library = new Library([
            new Track { Title = "Teen Age Riot", Path = download, IsLocallyDownloaded = true },
            new Track { Title = "Own", Path = own },
        ]);
        Directory.CreateDirectory(_folder);

        var moved = FlowerFolder.MoveDownloads(library, _music, _folder, NullLogger.Instance);

        Assert.Equal(1, moved);
        var target = Path.Combine(_folder, "Sonic Youth", "Daydream Nation", "01 Teen Age Riot.wav");
        Assert.True(File.Exists(target));
        Assert.Equal(target, library.Tracks.Single(t => t.Title == "Teen Age Riot").Path);
        Assert.False(Directory.Exists(Path.Combine(_music, "Sonic Youth")));
        Assert.True(File.Exists(own));
    }

    private void PairWith(string fingerprint, string alias)
    {
        _settings.PairedServerFingerprint = fingerprint;
        _settings.PairedServerAlias = alias;
    }

    // The paired server's folder is what a paired device scans of Flower's
    // folder, and only once it is marked as that server's.
    [Fact]
    public async Task The_servers_folder_is_scanned_only_while_paired_with_it()
    {
        PairWith("lambda-fp", "Lambda");
        var folder = (await Folder().ClaimServerFolderAsync())!;
        Assert.Contains(folder, DeviceLibraryFolders.ScanPaths(_settings));

        _settings.PairedServerFingerprint = null;
        Assert.DoesNotContain(folder, DeviceLibraryFolders.ScanPaths(_settings));

        PairWith("lambda-fp", "Lambda");
        File.Delete(Path.Combine(folder, FlowerFolder.MarkerName));
        Assert.DoesNotContain(folder, DeviceLibraryFolders.ScanPaths(_settings));
    }

    [Fact]
    public async Task A_servers_folder_is_named_after_it_and_numbered_past_another_server_of_that_name()
    {
        PairWith("lambda-fp", "Lambda");
        var first = await Folder().ClaimServerFolderAsync();
        PairWith("other-fp", "Lambda");
        var second = await Folder().ClaimServerFolderAsync();

        Assert.Equal(Path.Combine(_folder, FlowerFolder.ServersName, "Lambda"), first);
        Assert.Equal(Path.Combine(_folder, FlowerFolder.ServersName, "Lambda 2"), second);
    }

    // The name is the server's when this device first paired with it: a
    // renamed server keeps its folder.
    [Fact]
    public async Task A_renamed_server_keeps_its_folder()
    {
        PairWith("lambda-fp", "Lambda");
        var before = await Folder().ClaimServerFolderAsync();

        PairWith("lambda-fp", "Kappa");

        Assert.Equal(before, await Folder().ClaimServerFolderAsync());
    }

    // What identifies the folder is the fingerprint in its marker, so a lost
    // record - settings reset - finds the same folder again.
    [Fact]
    public async Task A_servers_folder_is_found_by_its_marker_when_the_record_is_lost()
    {
        PairWith("lambda-fp", "Lambda");
        var before = await Folder().ClaimServerFolderAsync();
        _settings.ServerFolders.Clear();
        PairWith("lambda-fp", "Renamed since");

        Assert.Equal(before, await Folder().ClaimServerFolderAsync());
        Assert.Equal("Lambda", Assert.Single(_settings.ServerFolders).Name);
    }

    // The songs at the top of Flower's folder, from before each server had a
    // folder of its own, go into the paired one's at the same relative paths.
    // A file the library does not know stays; nothing is overwritten.
    [Fact]
    public async Task Loose_songs_move_into_the_servers_folder()
    {
        PairWith("lambda-fp", "Lambda");
        var server = (await Folder().ClaimServerFolderAsync())!;
        var download = TaggedAudioFile.Create(_folder, "Sonic Youth/Daydream Nation/01 Teen Age Riot.wav", "Teen Age Riot", seed: 1);
        var import = TaggedAudioFile.Create(_folder, "Own/song.wav", "Own", seed: 2);
        var twin = TaggedAudioFile.Create(_folder, "Twin/same.wav", "Twin", seed: 3);
        var clash = TaggedAudioFile.Create(_folder, "Clash/song.wav", "Clash", seed: 4);
        var unknown = TaggedAudioFile.Create(_folder, "Unknown/theirs.wav", "Theirs", seed: 5);
        File.Copy(twin, Path.Combine(Directory.CreateDirectory(Path.Combine(server, "Twin")).FullName, "same.wav"));
        TaggedAudioFile.Create(server, "Clash/song.wav", "Already there", seed: 6);
        var library = new Library([
            new Track { Title = "Teen Age Riot", Path = download, IsLocallyDownloaded = true },
            new Track { Title = "Own", Path = import },
            new Track { Title = "Twin", Path = twin, IsLocallyDownloaded = true },
            new Track { Title = "Clash", Path = clash, IsLocallyDownloaded = true },
        ]);

        var moved = FlowerFolder.MoveLooseSongs(library, _folder, server, NullLogger.Instance);

        Assert.Equal(4, moved);
        string PathOf(string title) => library.Tracks.Single(t => t.Title == title).Path!;
        Assert.Equal(Path.Combine(server, "Sonic Youth", "Daydream Nation", "01 Teen Age Riot.wav"), PathOf("Teen Age Riot"));
        Assert.Equal(Path.Combine(server, "Own", "song.wav"), PathOf("Own"));
        Assert.Equal(Path.Combine(server, "Twin", "same.wav"), PathOf("Twin"));
        Assert.Equal(Path.Combine(server, "Clash", "song 2.wav"), PathOf("Clash"));
        Assert.All(library.Tracks, t => Assert.True(File.Exists(t.Path)));
        Assert.False(File.Exists(twin));
        Assert.True(File.Exists(unknown));
    }

    // A move cut short leaves some songs where they were; the next launch
    // finds them still loose and finishes.
    [Fact]
    public async Task A_move_cut_short_is_finished_by_the_next_launch()
    {
        PairWith("lambda-fp", "Lambda");
        var server = (await Folder().ClaimServerFolderAsync())!;
        var first = TaggedAudioFile.Create(_folder, "a.wav", "A", seed: 1);
        var second = TaggedAudioFile.Create(_folder, "b.wav", "B", seed: 2);
        var library = new Library([
            new Track { Title = "A", Path = first, IsLocallyDownloaded = true },
            new Track { Title = "B", Path = second, IsLocallyDownloaded = true },
        ]);
        File.Move(first, Path.Combine(server, "a.wav"));
        library.MoveTrack(library.Tracks.Single(t => t.Title == "A"), Path.Combine(server, "a.wav"));

        await Folder().MoveIntoServerFolderAsync(library);

        Assert.All(library.Tracks, t => Assert.StartsWith(server, t.Path));
        Assert.All(library.Tracks, t => Assert.True(File.Exists(t.Path)));
    }

    [Fact]
    public async Task Local_is_made_inside_Flowers_folder()
    {
        _settings.LibraryPaths = [FlowerFolder.LocalPathFor(_settings)];

        var local = await Folder().ClaimLocalAsync();

        Assert.Equal(Path.Combine(_folder, FlowerFolder.LocalName), local);
        Assert.True(Directory.Exists(local));
        Assert.Equal(local, DeviceLibraryFolders.ListedLocal(_settings));
    }

    // Flower's folder put beside somebody else's takes Local with it, and the
    // library folder follows.
    [Fact]
    public async Task Local_follows_Flowers_folder_beside_somebody_elses()
    {
        TaggedAudioFile.Create(_folder, "theirs.wav", "Theirs");
        _settings.LibraryPaths = [FlowerFolder.LocalPathFor(_settings)];

        var local = await Folder(_ => Task.FromResult(false)).ClaimLocalAsync();

        Assert.Equal(Path.Combine(_music, "Flower 2", FlowerFolder.LocalName), local);
        Assert.Equal([local!], _settings.LibraryPaths);
    }

    // Another server's folder kept on this device goes up to the server it is
    // paired with now only on a yes; until then, and on a no, it is held back.
    [Fact]
    public async Task Another_servers_folder_is_held_back_until_let_go()
    {
        PairWith("lambda-fp", "Lambda");
        var lambda = (await Folder().ClaimServerFolderAsync())!;
        PairWith("kappa-fp", "Kappa");
        await Folder().ClaimServerFolderAsync();

        Assert.Equal([lambda], DeviceLibraryFolders.HeldBackServerFolders(_settings).Select(f => f.Path));
        Assert.DoesNotContain(lambda, DeviceLibraryFolders.LendingRoots(_settings));

        _settings.ServerFolders.Single(r => r.Fingerprint == "lambda-fp").SendTo["kappa-fp"] = true;

        Assert.Empty(DeviceLibraryFolders.HeldBackServerFolders(_settings));
        Assert.Contains(lambda, DeviceLibraryFolders.LendingRoots(_settings));
    }

    // Local, on a paired device, is lent from and only added to, like the
    // server's folder.
    [Fact]
    public async Task Local_is_add_only_and_lent_from_while_paired()
    {
        var local = FlowerFolder.LocalPathFor(_settings);
        _settings.LibraryPaths = [local];
        Assert.Empty(DeviceLibraryFolders.AddOnlyRoots(_settings));

        PairWith("lambda-fp", "Lambda");
        var server = (await Folder().ClaimServerFolderAsync())!;

        Assert.Equal([server, local], DeviceLibraryFolders.LendingRoots(_settings));
        Assert.Equal([server, local], DeviceLibraryFolders.AddOnlyRoots(_settings));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void MusicApps_music_is_scanned_by_a_paired_admin_that_asked_for_it(bool admin, bool switchedOn, bool scanned)
    {
        var media = Path.Combine(_music, "Media.localized");
        Directory.CreateDirectory(Path.Combine(media, "Music"));
        DeviceLibraryFolders.MusicAppMediaFolderOverrideForThisFlow = media;
        try
        {
            _settings.PairedServerFingerprint = "server";
            _settings.PairedServerGrantsAdmin = admin;
            _settings.AddSongsFromMusicApp = switchedOn;

            Assert.Equal(scanned, DeviceLibraryFolders.ScanPaths(_settings).Contains(Path.Combine(media, "Music")));
        }
        finally
        {
            DeviceLibraryFolders.MusicAppMediaFolderOverrideForThisFlow = null;
        }
    }
}
