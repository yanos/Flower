using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.Input;

using Flower.Services;

using Material.Icons;
using Material.Icons.Avalonia;

using Xunit;

namespace Flower.Tests.Views;

// Context menus drawn by the operating system (an NSMenu on macOS): what an
// Avalonia ContextMenu becomes when handed over, and which openings are handed
// over - every menu the app opens from code, and those declared in XAML, which
// Avalonia opens on its own.
[Collection("PlatformDataDirectory")]
public class PlatformContextMenuTests : IDisposable
{
    private readonly IPlatformContextMenu? _previous = PlatformContextMenu.Current;

    public void Dispose() => PlatformContextMenu.Current = _previous;

    private sealed class Recorder(bool shows = true) : IPlatformContextMenu
    {
        public List<IReadOnlyList<ContextMenuEntry>> Shown { get; } = new();

        public bool TryShow(IReadOnlyList<ContextMenuEntry> entries, Control target)
        {
            Shown.Add(entries);
            return shows;
        }
    }

    [AvaloniaFact]
    public void When_the_platform_cannot_show_it_avalonias_opens_instead()
    {
        PlatformContextMenu.Current = new Recorder(shows: false);
        var menu = new ContextMenu { Items = { new MenuItem { Header = "Get Info" } } };
        var window = Show(new Border(), out var target);

        PlatformContextMenu.Open(menu, target);

        Assert.True(menu.IsOpen);
        menu.Close();
        window.Close();
    }

    // Home's tiles are recycled as its rows scroll: the same Button, and so
    // the same declared menu, shows another album. Picking from the menu has
    // to act on the album the tile shows now.
    [AvaloniaFact]
    public void A_recycled_tile_s_menu_acts_on_the_album_it_shows_now()
    {
        var native = new Recorder();
        PlatformContextMenu.Current = native;
        var resumed = new List<string>();
        var item = new MenuItem { Header = "Continue Playing" };
        item.Bind(MenuItem.CommandProperty, new Avalonia.Data.Binding(nameof(TileData.Resume)));
        var button = new Button { DataContext = new TileData(() => resumed.Add("Blue")), ContextMenu = new ContextMenu { Items = { item } } };
        var window = Show(button, out _);
        button.RaiseEvent(new ContextRequestedEventArgs());

        button.DataContext = new TileData(() => resumed.Add("Red"));
        button.RaiseEvent(new ContextRequestedEventArgs());
        Dispatcher.UIThread.RunJobs();
        native.Shown[^1][0].Activate!();

        Assert.Equal(new[] { "Red" }, resumed);
        window.Close();
    }

    private sealed class TileData(Action resume)
    {
        public ICommand Resume { get; } = new RelayCommand(resume);
    }

    private static Window Show(Control content, out Control target)
    {
        var window = new Window { Content = content };
        window.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        target = content;
        return window;
    }
}
