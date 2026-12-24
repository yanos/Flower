using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.Views;

using Xunit;

namespace Flower.Tests.Views;

// What the user does while an album is still opening or closing in the Albums
// grid (ExpansionReveal).
[Collection("PlatformDataDirectory")]
public class OpenAlbumMotionTests : PinnedDataDirectory
{
    private TimeSpan _now;
    private AnimationClock _clock = null!;
    private MainViewModel _main = null!;
    private Window _window = null!;
    private ScrollViewer _scroller = null!;

    [AvaloniaFact]
    public void Scrolling_while_an_album_opens_is_not_pulled_back()
    {
        ShowAlbums();
        Toggle(12);
        Play(frames: 5);

        _scroller.Offset = new Vector(0, 40);
        Play(frames: 60);

        Assert.Equal(40, _scroller.Offset.Y, 1.0);
        Assert.Equal(["Album 12"], Open());
        _window.Close();
    }

    [AvaloniaFact]
    public void Opening_another_album_midway_leaves_only_that_one_open()
    {
        ShowAlbums();
        Toggle(2);
        Play(frames: 5);
        Toggle(12);
        Play(frames: 60);

        Assert.Equal(["Album 12"], Open());
        _window.Close();
    }

    [AvaloniaFact]
    public void An_album_closed_midway_is_out_of_reach_once_folded()
    {
        ShowAlbums();
        Toggle(2);
        Play(frames: 5);
        Toggle(2);
        Play(frames: 60);

        Assert.Empty(Open());
        _window.Close();
    }

    // Leaving the page has no frames left to play the rest in.
    [AvaloniaFact]
    public void Closing_the_window_midway_stops_the_motion()
    {
        ShowAlbums();
        Toggle(2);
        Play(frames: 2);

        _window.Close();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, _clock.SubscriberCount);
    }

    // The albums whose songs can be reached, by Tab or a screen reader.
    private string[] Open() =>
        _window.GetVisualDescendants().OfType<AlbumDetails>()
            .Where(d => d.IsEffectivelyVisible)
            .Select(d => ((AlbumCardViewModel)d.DataContext!).ShownAlbum!.Name)
            .ToArray();

    private void Toggle(int album)
    {
        _main.ToggleAlbumExpandedCommand!.Execute(_main.AlbumGridTiles.Single(t => t.Name == $"Album {album:00}"));
        Dispatcher.UIThread.RunJobs();
    }

    private void Play(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            _now += AnimationClock.FrameInterval;
            _clock.TickForTest();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private void ShowAlbums()
    {
        TestIoc.EnsureConfigured();
        var library = new Library(Enumerable.Range(0, 40).SelectMany(a => Enumerable.Range(1, 8).Select(i => new Track
        {
            Title = $"Song {i}", Album = $"Album {a:00}", Artists = "Artist", TrackNumber = (uint)i,
            Path = $"/music/{a}/{i}.mp3", Duration = TimeSpan.FromMinutes(3),
        })).ToList());
        _main = Own(MainViewModelHarness.Build(library, new MainPlaylist(library.Tracks))).Main;
        _main.Browser.Repopulate();
        // Theme first: content added before it never gets its templates.
        _window = new Window { Width = 1300, Height = 900 };
        _window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        _window.Content = new MainView { DataContext = _main };
        _window.Show();
        _main.SelectedSidebarItem = _main.SidebarItems.Single(i => i.Kind == SidebarItemKind.Albums);
        Dispatcher.UIThread.RunJobs();

        _clock = new AnimationClock(() => _now);
        var grid = _window.GetVisualDescendants().OfType<AlbumGridView>().First();
        grid.Reveal.ClockOverride = _clock;
        _scroller = grid.GetVisualDescendants().OfType<ScrollViewer>().First();
    }
}
