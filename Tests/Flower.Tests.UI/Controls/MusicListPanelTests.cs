using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;

using Flower.Controls;
using Flower.Models;
using Flower.Persistence;
using Flower.Tests.TestSupport;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.Controls;

// MusicListPanel is hand-rolled virtualization - uniform-height range math
// plus a grow-only row pool - and was the highest-risk untested surface in the
// codebase (docs/ARCHITECTURE-REVIEW.md §5.5). Every assertion here reads the
// panel's real Children/DataContext after a real measure-arrange pass, not an
// extracted copy of the arithmetic - which rows it realizes, which row a point
// falls on and where a drop lands, never where a row is drawn or how big.
//
// [AvaloniaFact] because the panel builds TrackRowControls, which load XAML and
// need a platform.
[Collection("PlatformDataDirectory")]
public class MusicListPanelTests : PinnedDataDirectory
{
    private const double RowHeight = TrackRowViewModel.RowHeight; // 28
    private readonly ColumnManager _columns = new(new AppSettings(), new AppSettingsStore());

    public MusicListPanelTests() => TestIoc.EnsureConfigured();

    // The art column is hidden unless asked for: with it shown, a run shorter
    // than its cover (ColumnManager.AlbumArtRows) is padded with phantom rows, and the tests that
    // are about virtualization want row index and row position to coincide.
    private MusicListPanel NewPanel(bool art = false)
    {
        _columns.ShowAlbumArt = art;
        return new(_columns);
    }

    // Rows in one album of `groupSize` each, which is what TrackListBuilder
    // produces: the first row of each group is its leader and carries the art
    // that spans down over the rest.
    private static List<TrackRowViewModel> Rows(int count, int groupSize = 1) =>
        Enumerable.Range(0, count).Select(i => new TrackRowViewModel
        {
            Track = new Track { Path = $"/music/{i}.mp3", Title = $"Track {i}", Album = $"Album {i / groupSize}" },
            IsFirstInAlbumGroup = i % groupSize == 0,
            AlbumGroupSize = groupSize,
        }).ToList();

    // The row indices the panel currently has realized and visible.
    private static int[] RenderedIndices(MusicListPanel panel, List<TrackRowViewModel> items) =>
        panel.Children
            .Where(c => c.IsVisible)
            .Select(c => items.IndexOf((TrackRowViewModel)c.DataContext!))
            .OrderBy(i => i)
            .ToArray();

    [AvaloniaFact]
    public void Only_the_viewport_plus_a_small_overdraw_is_realized_out_of_a_long_list()
    {
        var items = Rows(1000);
        var panel = NewPanel();
        panel.SetViewport(scrollOffset: 0, viewportHeight: 10 * RowHeight, viewportWidth: 800);

        panel.SetItems(items);

        // Ten rows fit; the panel realizes three extra so a partially-scrolled
        // row at either edge is never blank.
        Assert.Equal(Enumerable.Range(0, 13), RenderedIndices(panel, items));
    }

    // A row keeps its song while the song stays on screen: scrolling one row
    // along hands one row a new song, where handing them out by position gave
    // every row on screen a new one, every row scrolled past.
    [AvaloniaFact]
    public void Scrolling_one_row_along_hands_a_new_song_to_one_row()
    {
        var items = Rows(1000);
        var panel = NewPanel();
        panel.SetItems(items);
        panel.SetViewport(scrollOffset: 20 * RowHeight, viewportHeight: 10 * RowHeight, viewportWidth: 800);
        var before = panel.Children.Select(c => c.DataContext).ToList();

        panel.SetViewport(scrollOffset: 21 * RowHeight, viewportHeight: 10 * RowHeight, viewportWidth: 800);

        Assert.Equal(Enumerable.Range(21, 13), RenderedIndices(panel, items));
        var handedNew = panel.Children.Where((c, slot) => !ReferenceEquals(c.DataContext, before[slot])).Count();
        Assert.Equal(1, handedNew);
    }

    [AvaloniaFact]
    public void Replacing_the_items_rebinds_every_row_even_when_the_indices_are_unchanged()
    {
        var panel = NewPanel();
        panel.SetViewport(scrollOffset: 0, viewportHeight: 5 * RowHeight, viewportWidth: 800);
        panel.SetItems(Rows(20));

        // Switching albums while scrolled to the top: same indices, entirely
        // different rows. A pure index comparison would leave the old
        // DataContexts in place.
        var replacement = Rows(20);
        panel.SetItems(replacement);

        Assert.All(
            panel.Children.Where(c => c.IsVisible),
            c => Assert.Contains(c.DataContext, replacement));
    }

    // ── Phantom rows ──────────────────────────────────────────────────────────

    // Consecutive album runs of the given lengths.
    private static List<TrackRowViewModel> Runs(params int[] lengths)
    {
        var rows = new List<TrackRowViewModel>();
        for (int album = 0; album < lengths.Length; album++)
        {
            for (int k = 0; k < lengths[album]; k++)
                rows.Add(new TrackRowViewModel
                {
                    Track = new Track { Path = $"/music/{album}-{k}.mp3", Title = $"Track {k}", Album = $"Album {album}" },
                    IsFirstInAlbumGroup = k == 0,
                    AlbumGroupSize = lengths[album],
                });
        }
        return rows;
    }

    // How far down a one-song album's padding reaches: where the next album
    // starts.
    private double AlbumHeight => _columns.AlbumArtHeight;

    [AvaloniaFact]
    public void A_phantom_slot_hit_tests_as_no_row()
    {
        var panel = NewPanel(art: true);
        panel.SetItems(Runs(1, 2));

        Assert.Equal(0, panel.RowIndexAt(0.5 * RowHeight));
        Assert.Equal(-1, panel.RowIndexAt(1.5 * RowHeight));
        Assert.Equal(-1, panel.RowIndexAt(AlbumHeight - 1));
        Assert.Equal(1, panel.RowIndexAt(AlbumHeight + 0.5 * RowHeight));
        Assert.Equal(-1, panel.RowIndexAt(20 * RowHeight));
    }

    [AvaloniaFact]
    public void A_drop_inside_the_phantom_padding_lands_after_that_album()
    {
        var panel = NewPanel(art: true);
        panel.SetItems(Runs(1, 2));

        Assert.Equal(0, panel.InsertionIndexAt(0.2 * RowHeight));
        Assert.Equal(1, panel.InsertionIndexAt(1.2 * RowHeight));
        Assert.Equal(1, panel.InsertionIndexAt(AlbumHeight - 1));
        Assert.Equal(1, panel.InsertionIndexAt(AlbumHeight));
        Assert.Equal(2, panel.InsertionIndexAt(AlbumHeight + RowHeight));
        Assert.Equal(3, panel.InsertionIndexAt(40 * RowHeight));
        // The end of the list is the bottom of its last row, above the padding.
        Assert.Equal(AlbumHeight + 2 * RowHeight, panel.RowTop(3));
    }

}
