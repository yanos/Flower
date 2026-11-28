using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels.Mobile;
using Flower.Views.Mobile;
using Flower.Views.Mobile.Screens;
using Material.Icons;
using Material.Icons.Avalonia;

using Xunit;

namespace Flower.Tests.ViewModels.Mobile;

// The filter box a phone screen reveals when pulled down past its top
// (MobileMainViewModel.ScreenFilter, drawn by MobileMainView as an oval). It narrows
// whichever list the screen is - album grid, artist or playlist picker, or a
// track list - belongs to that one screen, and comes back with it on Back. The
// Artists tab finds an artist by name alone; Songs and Albums by anything
// about a song.
[Collection("PlatformDataDirectory")]
public class MobileScreenFilterTests : PinnedDataDirectory
{
    private static Track Song(string title, string album, string artist) => new()
    {
        Title = title,
        Album = album,
        Artists = artist,
        Path = $"/music/{album}/{title}.flac",
        DateAdded = DateTimeOffset.UtcNow,
    };

    private static MainViewModelHarness.MobileParts Build()
    {
        var tracks = new List<Track>
        {
            Song("Heroes", "Heroes", "David Bowie"),
            Song("Sons of the Silent Age", "Heroes", "David Bowie"),
            Song("Karma Police", "OK Computer", "Radiohead"),
            Song("Airbag", "OK Computer", "Radiohead"),
            Song("Jóga", "Homogenic", "Björk"),
        };
        var parts = MainViewModelHarness.BuildMobile(new Library(tracks), new MainPlaylist(tracks));
        Dispatcher.UIThread.RunJobs();
        return parts;
    }

    private static void WaitUntil(Func<bool> condition, string what, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
                return;
            if (Environment.TickCount64 >= deadline)
                break;
            Thread.Sleep(10);
        }
        Assert.Fail($"{what} did not happen within {timeoutMs}ms");
    }

    // Accents are folded the way the Search tab folds them - see SearchText.
    [AvaloniaFact]
    public void An_artist_is_found_by_name_and_not_by_their_songs()
    {
        using var scope = Build();
        var mobile = scope.Mobile;
        mobile.SelectTabCommand.Execute(nameof(MobileTab.Artists));
        WaitUntil(() => mobile.ArtistPickerItems.Count == 3, "the artist list");

        mobile.ScreenFilter = "bjork";
        WaitUntil(() => mobile.ArtistPickerItems.Count == 1, "the artists narrowing by name");
        Assert.Equal(["Björk"], mobile.ArtistPickerItems.Select(r => r.Name));

        mobile.ScreenFilter = "airbag";
        WaitUntil(() => mobile.ArtistPickerItems.Count == 0, "a song's title finding nobody");
    }

    // A filtered track list is where Main.FilterText is set at all; leaving
    // it for another tab must not leave the rows the next list builds cut by
    // it.
    [AvaloniaFact]
    public void Leaving_a_filtered_track_list_clears_the_rows_filter()
    {
        using var scope = Build();
        var mobile = scope.Mobile;
        mobile.SelectTabCommand.Execute(nameof(MobileTab.Songs));
        mobile.ScreenFilter = "heroes";
        Assert.Equal("heroes", mobile.Main.FilterText);

        mobile.SelectTabCommand.Execute(nameof(MobileTab.Albums));

        Assert.Null(mobile.Main.FilterText);
        Assert.Null(mobile.ScreenFilter);
    }
}
