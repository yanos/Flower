using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels.Mobile;
using Flower.Views.Mobile;

using Xunit;

namespace Flower.Tests.Views;

// What VoiceOver and TalkBack are told is there, read the way both read it:
// down the automation peers' children. What is covered is still visible, so
// only the peers leave it out.
[Collection("PlatformDataDirectory")]
public class MobileScreenReaderTests : PinnedDataDirectory
{
    private sealed class Harness : IDisposable
    {
        private readonly MainViewModelHarness.MobileParts _vm;
        private readonly Window _window;

        public MobileMainViewModel Vm => _vm.Mobile;

        public Harness()
        {
            var tracks = Enumerable.Range(0, 3).Select(i => new Track
            {
                Title = $"Track {i}", Path = $"/music/{i}.mp3", Album = "Kind of Blue", Artists = "Miles Davis",
            }).ToList();
            _vm = MainViewModelHarness.BuildMobile(new Library(tracks), new MainPlaylist(tracks));
            _window = new Window { Width = 400, Height = 800, Content = new MobileMainView { DataContext = Vm } };
            _window.Styles.Add(new FluentTheme());
            // A sheet's X, and its backdrop being left out, are in here.
            _window.Styles.Add(new StyleInclude(new Uri("avares://Flower/"))
            {
                Source = new Uri("avares://Flower/Styles/Phone.axaml"),
            });
            _window.Show();
            Vm.SelectTabCommand.Execute(nameof(MobileTab.Songs));
            Vm.PlaylistControl.Play(tracks[0]);
            // Read once before anything opens, as a phone does: a list of
            // children kept from then must not outlive the change.
            Pump();
            Buttons();
        }

        public static void Pump()
        {
            using var cts = new CancellationTokenSource(700);
            Dispatcher.UIThread.MainLoop(cts.Token);
        }

        public List<string> Buttons() =>
            Peers().Where(p => p.GetAutomationControlType() == AutomationControlType.Button && p.IsControlElement())
                .Select(p => p.GetName() ?? "").ToList();

        public List<AutomationControlType> TypesNamed(Func<string, bool> isNamed) =>
            Peers().Where(p => isNamed(p.GetName() ?? "")).Select(p => p.GetAutomationControlType()).ToList();

        public List<string> SelectedButtons() =>
            Peers().Where(p => p.GetAutomationControlType() == AutomationControlType.Button
                    && p.GetProvider<ISelectionItemProvider>() is { IsSelected: true })
                .Select(p => p.GetName() ?? "").ToList();

        private List<AutomationPeer> Peers()
        {
            var found = new List<AutomationPeer>();
            void Walk(AutomationPeer peer)
            {
                if (peer.IsOffscreen())
                    return;
                found.Add(peer);
                foreach (var child in peer.GetChildren())
                    Walk(child);
            }
            Walk(ControlAutomationPeer.CreatePeerForElement(_window));
            return found;
        }

        public void Dispose()
        {
            _window.Close();
            _vm.Dispose();
        }
    }

    private const string MiniPlayer = "Now Playing, Track 0, Miles Davis";

    private static bool IsSongRow(string name) => name.StartsWith("Track 1, Miles Davis");

    [AvaloniaFact]
    public void Now_Playing_hides_the_screen_and_the_mini_player_but_not_the_tabs()
    {
        using var h = new Harness();
        Assert.Contains(h.Buttons(), IsSongRow);
        Assert.Contains(MiniPlayer, h.Buttons());

        h.Vm.OpenNowPlayingCommand.Execute(null);
        Harness.Pump();
        var open = h.Buttons();
        Assert.DoesNotContain(open, IsSongRow);
        Assert.DoesNotContain(MiniPlayer, open);
        Assert.Contains("Close", open);
        Assert.Contains("Albums", open);
        Assert.Single(open, "Next");

        h.Vm.CloseSheetCommand.Execute(null);
        Harness.Pump();
        var closed = h.Buttons();
        Assert.Contains(closed, IsSongRow);
        Assert.Contains(MiniPlayer, closed);
        Assert.DoesNotContain("Close", closed);
    }

    // Now Playing is over all of them, so none is the one showing.
    [AvaloniaFact]
    public void The_tab_showing_is_the_one_selected()
    {
        using var h = new Harness();
        Assert.Equal(["Songs"], h.SelectedButtons());

        h.Vm.SelectTabCommand.Execute(nameof(MobileTab.Albums));
        Harness.Pump();
        Assert.Equal(["Albums"], h.SelectedButtons());

        h.Vm.OpenNowPlayingCommand.Execute(null);
        Harness.Pump();
        Assert.Empty(h.SelectedButtons());
    }

    // A card leaves the screen showing dimmed behind it, tabs and all, and
    // none of that can be used until it closes.
    [AvaloniaFact]
    public void A_card_hides_everything_behind_it()
    {
        using var h = new Harness();
        h.Vm.OpenTrackActionsCommand.Execute(h.Vm.Main.Rows[1]);
        Harness.Pump();

        var open = h.Buttons();
        Assert.Contains("Close", open);
        Assert.DoesNotContain(open, string.IsNullOrWhiteSpace);
        Assert.DoesNotContain(open, IsSongRow);
        Assert.DoesNotContain(MiniPlayer, open);
        Assert.DoesNotContain("Albums", open);
    }

    // VoiceOver stops at the first thing with a name and does that thing's
    // action, which for a list item is to select it.
    [AvaloniaFact]
    public void A_song_row_is_its_button_and_not_a_list_item_around_it()
    {
        using var h = new Harness();
        Assert.DoesNotContain(AutomationControlType.ListItem, h.TypesNamed(IsSongRow));
        Assert.Contains(AutomationControlType.Button, h.TypesNamed(IsSongRow));
    }

    // The screen a swipe would go back to is kept laid out underneath.
    [AvaloniaFact]
    public void A_pushed_screen_hides_the_one_it_came_from()
    {
        using var h = new Harness();
        h.Vm.SelectTabCommand.Execute(nameof(MobileTab.Albums));
        Harness.Pump();
        Assert.Contains("Kind of Blue, Miles Davis", h.Buttons());

        h.Vm.SelectAlbumOrArtistCommand.Execute(AlbumGroup.KeyOf(h.Vm.PlaylistControl.CurrentlyPlayingTrack!));
        Harness.Pump();
        var album = h.Buttons();
        Assert.Contains("Back", album);
        Assert.Contains(album, IsSongRow);
        Assert.DoesNotContain("Kind of Blue, Miles Davis", album);
    }

    [AvaloniaFact]
    public void Every_button_on_the_main_screens_has_a_name()
    {
        using var h = new Harness();
        foreach (var tab in new[] { MobileTab.Home, MobileTab.Songs, MobileTab.Albums, MobileTab.Artists, MobileTab.Playlists, MobileTab.Queue })
        {
            h.Vm.SelectTabCommand.Execute(tab.ToString());
            Harness.Pump();
            Assert.All(h.Buttons(), name => Assert.False(string.IsNullOrWhiteSpace(name) || name == "♫", $"{tab}: '{name}' in {string.Join(" | ", h.Buttons())}"));
        }
    }
}
