using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels;

// What the desktop's pages show while there is no music at all.
[Collection("PlatformDataDirectory")]
public class FirstMusicTests : PinnedDataDirectory
{
    private readonly List<MainViewModelHarness.Parts> _built = [];

    private MainViewModel Build(AppSettings? settings = null, params Track[] tracks)
    {
        var parts = MainViewModelHarness.Build(new Library([.. tracks]), new MainPlaylist(new List<Track>()), settings);
        _built.Add(parts);
        Dispatcher.UIThread.RunJobs();
        return parts.Main;
    }

    public override void Dispose()
    {
        foreach (var parts in _built)
            parts.Dispose();
        base.Dispose();
    }

    private static void Show(MainViewModel main, SidebarItemKind kind)
    {
        foreach (var item in main.SidebarItems)
        {
            if (item.Kind == kind)
            {
                main.SelectedSidebarItem = item;
                return;
            }
        }
        Assert.Fail($"no {kind} in the sidebar");
    }

    private static void FinishFirstScan(MainViewModel main) => main.FirstMusic.BeginScan().Dispose();

    private static AppSettings Paired() => new()
    {
        PairedServerFingerprint = "fp-attic",
        PairedServerAlias = "Attic",
        PairedServerTrustConfirmed = true,
    };

    [AvaloniaTheory]
    [InlineData(SidebarItemKind.Home)]
    [InlineData(SidebarItemKind.Songs)]
    [InlineData(SidebarItemKind.Albums)]
    [InlineData(SidebarItemKind.Artists)]
    public void An_empty_library_offers_the_ways_to_get_music(SidebarItemKind page)
    {
        var main = Build();
        FinishFirstScan(main);
        Show(main, page);

        Assert.True(main.FirstMusic.IsShown);
        Assert.True(main.FirstMusic.ShowsWays);
    }

    [AvaloniaTheory]
    [InlineData(SidebarItemKind.Queue)]
    [InlineData(SidebarItemKind.Settings)]
    public void Other_pages_keep_their_own_content(SidebarItemKind page)
    {
        var main = Build();
        Show(main, page);

        Assert.False(main.FirstMusic.IsShown);
    }

    [AvaloniaFact]
    public void Nothing_is_offered_until_the_first_scan_has_ended()
    {
        var main = Build();
        Show(main, SidebarItemKind.Home);
        var scan = main.FirstMusic.BeginScan();
        Assert.False(main.FirstMusic.ShowsWays);

        scan.Dispose();
        Assert.True(main.FirstMusic.ShowsWays);
    }

    [AvaloniaFact]
    public void The_first_song_puts_the_page_back()
    {
        var main = Build();
        FinishFirstScan(main);
        Show(main, SidebarItemKind.Home);

        main.Library.UpdateTracks([new Track { Title = "Kept", Path = "/kept.mp3" }]);

        UiWait.Settle(() => !main.FirstMusic.IsShown, "still offers ways to add music");
    }

    [AvaloniaFact]
    public void A_paired_device_says_why_it_has_no_songs()
    {
        var main = Build(Paired());
        FinishFirstScan(main);
        Show(main, SidebarItemKind.Home);

        Assert.False(main.FirstMusic.ShowsWays);
        Assert.True(main.FirstMusic.ShowsServerWait);
        Assert.Contains("Attic", main.FirstMusic.ServerWaitMessage);
    }

    [AvaloniaFact]
    public async Task A_chosen_folder_with_no_songs_is_named()
    {
        var main = Build();
        Show(main, SidebarItemKind.Home);
        var folder = Path.Combine(Path.GetTempPath(), "flower-no-songs");

        await main.FirstMusic.AddFolderAsync(folder);

        Assert.Contains(folder, main.LibraryPaths);
        Assert.Contains(folder, main.FirstMusic.NoSongsMessage);
        Assert.True(main.FirstMusic.ShowsWays);
    }

    [AvaloniaFact]
    public async Task An_invite_link_is_handed_on_whole()
    {
        var main = Build();
        var invite = new PairingInvite(["http://10.0.0.5:4534"], "ABCDE", "fp-attic");
        PairingInvite? opened = null;

        main.FirstMusic.Invite = $"  {invite} ";
        await main.FirstMusic.PairAsync(i =>
        {
            opened = i;
            return Task.CompletedTask;
        });

        Assert.Equal(invite, opened);
        Assert.True(main.FirstMusic.CanPair);
    }

    [AvaloniaTheory]
    [InlineData("https://music.example.com/#pair=ABCDE&page=settings", "web browser")]
    [InlineData("ABCDE", "No server found on this network")]
    public async Task What_cannot_pair_here_says_what_to_do(string typed, string said)
    {
        var main = Build();
        main.FirstMusic.Invite = typed;

        await main.FirstMusic.PairAsync(_ => throw new InvalidOperationException("not an app invite"));

        Assert.Contains(said, main.FirstMusic.PairingStatus);

        main.FirstMusic.Invite = "";
        Assert.Null(main.FirstMusic.PairingStatus);
    }
}
