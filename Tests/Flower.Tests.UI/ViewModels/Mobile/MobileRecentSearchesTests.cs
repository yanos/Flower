using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;
using Flower.Views.Mobile;

using Material.Icons.Avalonia;

using Xunit;

namespace Flower.Tests.ViewModels.Mobile;

// The Search tab's dropdown of suggestions: which past searches are kept,
// what is offered for what has been typed - past searches, then the library's
// artists, albums and songs - and that picking one searches for it.
// Pinned, because remembering a search saves settings.json.
[Collection("PlatformDataDirectory")]
public class MobileRecentSearchesTests : PinnedDataDirectory
{
    private static MainViewModelHarness.MobileParts Build()
    {
        var tracks = Enumerable.Range(0, 4).Select(i => new Track
        {
            Title = $"Track {i}", Path = $"/music/{i}.mp3", Album = $"Album {i}", Artists = $"Artist {i}",
        }).ToList();
        return MainViewModelHarness.BuildMobile(new Library(tracks), new MainPlaylist(tracks));
    }

    // Past searches are cleared from the Search screen's menu.
    [AvaloniaFact]
    public void The_search_menu_clears_past_searches()
    {
        using var parts = Build();
        var vm = parts.Mobile;
        vm.Main.RememberSearch("radiohead");
        vm.SelectTabCommand.Execute(nameof(MobileTab.Search));

        var clear = vm.BuildScreenMenu(vm.CurrentFrame).SelectMany(s => s.Entries)
            .Single(e => e.Label == "Clear Recent Searches");
        clear.Invoke();

        Assert.Empty(vm.Main.RecentSearches);
        Assert.DoesNotContain(vm.BuildScreenMenu(vm.CurrentFrame).SelectMany(s => s.Entries),
            e => e.Label == "Clear Recent Searches");
    }

    // Past searches fill the empty page; the prompt is only for a page with
    // nothing to list.
    [AvaloniaFact]
    public void Past_searches_take_the_prompts_place_until_something_is_typed()
    {
        using var parts = Build();
        var vm = parts.Mobile;
        vm.SelectTabCommand.Execute(nameof(MobileTab.Search));
        Assert.True(vm.ShowsEmptyMessage);
        Assert.False(vm.Search.ShowsRecentSearches);

        vm.Main.RememberSearch("radiohead");
        Assert.False(vm.ShowsEmptyMessage);
        Assert.True(vm.Search.ShowsRecentSearches);

        vm.Search.Query = "Track";
        Assert.False(vm.Search.ShowsRecentSearches);
        UiWait.Settle(() => vm.Search.HasAnyResults, "the search never answered");

        vm.Search.Query = "";
        Assert.True(vm.Search.ShowsRecentSearches);
        Assert.False(vm.Search.HasAnyResults);

        vm.Main.ClearRecentSearches();
        Assert.True(vm.ShowsEmptyMessage);
        Assert.False(vm.Search.ShowsRecentSearches);
    }

    // Leaving the box with something typed in it is a search of its own.
    [AvaloniaFact]
    public void Leaving_the_box_remembers_what_it_held()
    {
        using var parts = Build();
        var vm = parts.Mobile;

        var window = new Window { Width = 390, Height = 844 };
        window.Styles.Add(new FluentTheme());
        window.Content = new MobileMainView { DataContext = vm };
        window.Show();
        using var stack = new ScreenStackWatch(window);
        stack.Navigate(() => vm.SelectTabCommand.Execute(nameof(MobileTab.Search)), "never reached the Search tab",
            () => vm.SelectedTab == MobileTab.Search);

        var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.IsEffectivelyVisible);
        box.Focus();
        box.Text = "portishead";
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(100);

        Assert.False(box.IsFocused);
        Assert.Equal(new[] { "portishead" }, vm.Main.RecentSearches);

        Pump(300);
        window.Close();
    }

    private static void Pump(int milliseconds)
    {
        using var cts = new CancellationTokenSource(milliseconds);
        Dispatcher.UIThread.MainLoop(cts.Token);
    }

    // Results follow every key, so nothing is dropped over them; with none, a
    // past search is the way back to something that did find.
    [AvaloniaTheory]
    [InlineData("Track", false)]
    [InlineData("porti", true)]
    public void Suggestions_show_only_when_a_search_finds_nothing(string typed, bool shows)
    {
        using var parts = Build();
        var search = parts.Mobile.Search;
        parts.Mobile.Main.RememberSearch("portishead");
        search.IsBoxFocused = true;

        search.Query = typed;
        Assert.False(search.ShowsNoResults);
        UiWait.Settle(() => search.HasSuggestions && (search.HasAnyResults || search.ShowsNoResults), "the search never answered");

        Assert.Equal(shows, search.IsDropdownOpen);
    }
}
