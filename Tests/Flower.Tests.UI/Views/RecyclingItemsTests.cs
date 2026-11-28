using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;
using Flower.Views.Mobile.Screens;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

using Track = Flower.Models.Track;

namespace Flower.Tests.Views;

// RecyclingListBox and RecyclingItemsControl build a row once per container
// and only hand it new items after that, and UniformRowPanel keeps those
// containers on the tree while it does. Avalonia's own lists recycle the
// container and throw the row inside it away, so a scroll through the phone's
// Songs list built one whole row per song that came on screen - a probe counted
// 127 rows built for ten containers in 300 frames. What can go wrong with
// keeping them is a row showing the wrong item, so these check both halves:
// how many rows get built, and that each one shows its own.
[Collection("PlatformDataDirectory")]
public class RecyclingItemsTests : PinnedDataDirectory
{
    private sealed record Song(string Title);

    private sealed record Heading(string Text);

    // A plain panel throws its containers away whenever its items change - the
    // tiles inside one album-grid row, every time that row is handed another
    // row's albums - so for those the control keeps them itself. Items with
    // different templates (Home's headings and shelves) must only ever be
    // handed a row built from their own.
    [AvaloniaFact]
    public void A_plain_panel_gets_its_rows_back_and_only_for_items_of_their_kind()
    {
        var items = new RecyclingItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel()),
        };
        items.DataTemplates.Add(new FuncDataTemplate<Song>((_, _) => new TextBlock { [!TextBlock.TextProperty] = new Avalonia.Data.Binding(nameof(Song.Title)) }));
        items.DataTemplates.Add(new FuncDataTemplate<Heading>((_, _) => new Border()));
        // The theme before the content: a control's theme is found as it is
        // attached, and one added afterwards leaves it with no template.
        var window = new Window { Width = 300, Height = 300 };
        window.Styles.Add(new FluentTheme());
        window.Content = items;
        window.Show();

        items.ItemsSource = new object[] { new Heading("A"), new Song("one"), new Song("two") };
        window.UpdateLayout();
        var firstRows = Rows(items);

        items.ItemsSource = new object[] { new Song("three"), new Song("four"), new Heading("B") };
        window.UpdateLayout();
        var secondRows = Rows(items);

        Assert.All(secondRows, row => Assert.Contains(row, firstRows));
        Assert.Equal(new[] { "three", "four" }, secondRows.OfType<TextBlock>().Select(t => t.Text));
        Assert.IsType<Border>(secondRows[2]);
        window.Close();
    }

    private static List<Control> Rows(ItemsControl items) =>
        items.ItemsPanelRoot!.Children.Select(c => ((Decorator)c).Child!).ToList();
}
