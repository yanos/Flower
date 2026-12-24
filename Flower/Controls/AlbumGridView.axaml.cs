using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Models;
using Flower.Services;
using Flower.ViewModels;

namespace Flower.Controls;

// Hosts a row-chunked, virtualized album art grid - see AlbumGridRowControl/
// AlbumGridRowViewModel for the actual row+tile+inline-expansion rendering.
// Click/multi-select/drag interaction is handled externally (MainView.axaml.cs),
// via HitTestTile - same split MusicListView keeps with its own panel.
public partial class AlbumGridView : UserControl
{
    // The narrowest a tile gets, its 8px margins either side included: the
    // grid fits as many of these across as the width allows, and the tiles
    // then share the width evenly (AlbumGridRowControl's TileRowPanel), so the
    // columns fill the page the way the phone's do rather than leaving what
    // is over at the right.
    private const double CellWidth = 180 + 16;

    private readonly ExpansionReveal _reveal;

    // For a test to step an album's opening by hand.
    internal ExpansionReveal Reveal => _reveal;

    private IReadOnlyList<AlbumTileViewModel> _tiles = Array.Empty<AlbumTileViewModel>();
    private List<AlbumGridRowViewModel> _rows = new();

    // The row whose albums first reach a letter - what the A-Z strip beside
    // the grid scrolls to, since it scrolls rows and a row holds several
    // albums. As the phone's grid answers it (AlbumGridScreenView).
    public int RowOfLetter(char letter, Func<AlbumTileViewModel, char> letterOf, bool descending)
    {
        var tiles = new List<(AlbumTileViewModel Tile, int Row)>();
        for (var row = 0; row < _rows.Count; row++)
        {
            foreach (var tile in _rows[row].Tiles)
                tiles.Add((tile, row));
        }

        var index = AlphabetIndex.FirstIndexFor(tiles, t => letterOf(t.Tile), letter, descending);
        return index < 0 ? -1 : tiles[index].Row;
    }

    // The list of rows, for the strip to scroll.
    public ItemsControl RowsControl => RowsList;
    private int _columns = 1;

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<AlbumGridView, IEnumerable?>(nameof(ItemsSource));

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    // The albums currently selected, by AlbumGroup's key (see
    // MainViewModel.SelectedSubItems) -
    // drives which tiles render as selected (drag/multi-select), independent
    // of ExpandedKey below.
    public static readonly StyledProperty<IEnumerable?> SelectedAlbumsProperty =
        AvaloniaProperty.Register<AlbumGridView, IEnumerable?>(nameof(SelectedAlbums));

    public IEnumerable? SelectedAlbums
    {
        get => GetValue(SelectedAlbumsProperty);
        set => SetValue(SelectedAlbumsProperty, value);
    }

    // The one tile (if any) currently expanded inline - see
    // MainViewModel.ExpandedAlbumKey.
    //
    // A tile, not an album name - see AlbumTileKey.
    public static readonly StyledProperty<AlbumTileKey?> ExpandedKeyProperty =
        AvaloniaProperty.Register<AlbumGridView, AlbumTileKey?>(nameof(ExpandedKey));

    public AlbumTileKey? ExpandedKey
    {
        get => GetValue(ExpandedKeyProperty);
        set => SetValue(ExpandedKeyProperty, value);
    }

    public static readonly StyledProperty<IEnumerable?> ExpandedTracksProperty =
        AvaloniaProperty.Register<AlbumGridView, IEnumerable?>(nameof(ExpandedTracks));

    public IEnumerable? ExpandedTracks
    {
        get => GetValue(ExpandedTracksProperty);
        set => SetValue(ExpandedTracksProperty, value);
    }

    // Whichever track is currently playing, if any - see
    // MainViewModel.CurrentlyPlayingTrack. Drives the little "now playing"
    // arrow on the matching row inside an expanded album's track list (see
    // AlbumGridRowViewModel.CurrentlyPlayingTrackId), the same indicator
    // MusicListView's own rows already have (TrackRowViewModel.
    // IsCurrentlyPlaying) - independent of ExpandedKey/SelectedAlbums above,
    // since a track can be playing whether or not its album happens to be
    // the one currently expanded or selected. Identified by Id rather than by
    // Path, which is null for every placeholder and therefore identifies none
    // of them.
    public static readonly StyledProperty<Guid?> CurrentlyPlayingTrackIdProperty =
        AvaloniaProperty.Register<AlbumGridView, Guid?>(nameof(CurrentlyPlayingTrackId));

    public Guid? CurrentlyPlayingTrackId
    {
        get => GetValue(CurrentlyPlayingTrackIdProperty);
        set => SetValue(CurrentlyPlayingTrackIdProperty, value);
    }

    // What counts as playable right now (see TrackAvailability) - bound from
    // MainViewModel.Availability. Only the expanded album's own track rows
    // need it: the tiles carry their own already-computed IsUnavailable,
    // marked wherever they are built.
    public static readonly StyledProperty<TrackAvailabilityContext> AvailabilityProperty =
        AvaloniaProperty.Register<AlbumGridView, TrackAvailabilityContext>(nameof(Availability));

    public TrackAvailabilityContext Availability
    {
        get => GetValue(AvailabilityProperty);
        set => SetValue(AvailabilityProperty, value);
    }

    public AlbumGridView()
    {
        InitializeComponent();
        _reveal = new ExpansionReveal(Scroller);
        RowsList.ItemsSource = _rows;
        SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 1)
                RebuildRows();
        };

        // The grid takes the focus when a tile is pressed (MainView), so the
        // arrows and Enter reach it. Tunnelled, because the ScrollViewer would
        // otherwise spend the arrows on scrolling a line.
        Focusable = true;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => Ring(null), RoutingStrategies.Tunnel);
    }

    // An arrow key moved to this tile - see AlbumGridKeyboard. Selecting it,
    // and moving an open album along with it, is the view model's
    // (MainViewModel.MoveToAlbum).
    public event EventHandler<AlbumTileViewModel>? TileMovedTo;

    // Enter on the current tile: what a click on it does.
    public event EventHandler<AlbumTileViewModel>? TileActivated;

    // Which tile the arrows last moved to - see AlbumGridKeyboard.CurrentIndex.
    private AlbumTileViewModel? _keyboardTile;

    // Escape, with an album open.
    public event EventHandler? CloseRequested;

    // What a click on the tile does.
    internal void Activate(AlbumTileViewModel tile) => TileActivated?.Invoke(this, tile);

    // The tile the arrows, Enter and the menu key act on.
    public AlbumTileViewModel? CurrentTile =>
        AlbumGridKeyboard.CurrentIndex(_tiles, _keyboardTile) is >= 0 and var index ? _tiles[index] : null;

    // The tile ringed while the keyboard is what moves about the grid.
    private AlbumTileViewModel? _ringed;

    private void Ring(AlbumTileViewModel? tile)
    {
        if (ReferenceEquals(_ringed, tile))
            return;
        if (_ringed != null)
            _ringed.HasKeyboardFocus = false;
        _ringed = tile;
        if (tile != null)
            tile.HasKeyboardFocus = true;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!ReferenceEquals(e.Source, this))
        {
            Ring(null);
            return;
        }
        if (e.NavigationMethod != NavigationMethod.Tab)
            return;

        // With nothing picked yet, the first album on screen.
        if (CurrentTile == null && FirstTileOnScreen() is { } first)
        {
            _keyboardTile = first;
            TileMovedTo?.Invoke(this, first);
        }
        Ring(CurrentTile);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (ReferenceEquals(e.Source, this))
            Ring(null);
    }

    private AlbumTileViewModel? FirstTileOnScreen() =>
        this.GetVisualDescendants().OfType<AlbumTileControl>()
            .Where(t => t.IsEffectivelyVisible && t.DataContext is AlbumTileViewModel)
            .Select(t => (Tile: (AlbumTileViewModel)t.DataContext!, At: t.TranslatePoint(default, Scroller)))
            .Where(t => t.At is { Y: >= 0 })
            .OrderBy(t => t.At!.Value.Y).ThenBy(t => t.At!.Value.X)
            .Select(t => t.Tile)
            .FirstOrDefault();

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // A modified arrow is a shortcut (MainView_PreviewKeyDown).
        if (e.KeyModifiers != KeyModifiers.None)
            return;

        if (e.Key == Key.Escape && ExpandedKey != null)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            Focus();
            Ring(CurrentTile);
            e.Handled = true;
            return;
        }

        // The open album's buttons and songs have keys of their own.
        if ((e.Source as Visual)?.FindAncestorOfType<AlbumExpansionCard>(includeSelf: true) != null)
            return;

        var current = AlbumGridKeyboard.CurrentIndex(_tiles, _keyboardTile);
        if (e.Key == Key.Enter)
        {
            if (current >= 0)
                Activate(_tiles[current]);
            e.Handled = current >= 0;
            return;
        }

        if (AlbumGridKeyboard.Target(e.Key, current, _tiles.Count, _columns) is not { } target)
        {
            // An arrow at the edge stays put, rather than scrolling the page.
            e.Handled = e.Key is Key.Left or Key.Right or Key.Up or Key.Down;
            return;
        }

        var tile = _tiles[target];
        _keyboardTile = tile;
        TileMovedTo?.Invoke(this, tile);
        Ring(tile);
        // An open album moves along with the arrows, and opening it scrolls to
        // it - from here, unless its row is too far off to be there yet.
        var row = target / _columns;
        if (ExpandedKey != tile.Key || RowsList.ContainerFromIndex(row) == null)
            RowsList.ScrollIntoView(row);
        e.Handled = true;
    }

    private INotifyCollectionChanged? _observedItemsSource;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ItemsSourceProperty)
        {
            if (_observedItemsSource != null)
                _observedItemsSource.CollectionChanged -= OnItemsSourceCollectionChanged;
            _observedItemsSource = ItemsSource as INotifyCollectionChanged;
            if (_observedItemsSource != null)
                _observedItemsSource.CollectionChanged += OnItemsSourceCollectionChanged;

            _tiles = ItemsSource?.Cast<AlbumTileViewModel>().ToList() ?? new List<AlbumTileViewModel>();
            RebuildRows();
        }
        else if (change.Property == SelectedAlbumsProperty)
        {
            ApplySelection();
        }
        else if (change.Property == ExpandedKeyProperty)
        {
            ApplyExpansion();

            // Only on an album being opened or closed - never on a rebuild,
            // which re-applies the same expansion to new rows and must leave
            // the scroll where the user put it. Posted, because the expanded
            // album's songs (ExpandedTracks) arrive just after its key, but
            // ahead of the layout that would show the change outright.
            Dispatcher.UIThread.Post(_reveal.Run, DispatcherPriority.Send);
        }
        else if (change.Property == ExpandedTracksProperty)
        {
            ApplyExpansion();
        }
        else if (change.Property == CurrentlyPlayingTrackIdProperty)
        {
            ApplyPlayingIndicator();
        }
        else if (change.Property == AvailabilityProperty)
        {
            ApplyAvailability();
        }
    }

    private void OnItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _tiles = ItemsSource?.Cast<AlbumTileViewModel>().ToList() ?? new List<AlbumTileViewModel>();
        RebuildRows();
    }

    // Recomputes tiles-per-row from the current width and re-chunks _tiles
    // into fresh AlbumGridRowViewModel wrappers - the tiles themselves are
    // the same instances either way (same cache/art), only which row wraps
    // which tiles changes. Selection/expansion are re-applied afterward since
    // a rebuild produces brand new row objects.
    private void RebuildRows()
    {
        var width = Bounds.Width > 0 ? Bounds.Width : 800; // reasonable default before first layout
        var columns = Math.Max(1, (int)(width / CellWidth));

        // The same tiles at the same width make the same rows, so the ones
        // there stay. A rebuild of the page hands the grid a new collection
        // for every change that reaches it - selecting a tile, which its
        // "..." does, is one - and AlbumTileMerge keeps the instances, so
        // most of those are this. New rows would cost more than the work:
        // the panel forgets how tall an open album's row is when its rows are
        // replaced, so with that row above the window everything below it
        // jumped up by the album's height until it was scrolled back to.
        if (columns == _columns && _rows.Count > 0 && RowsHold(_tiles))
            return;
        _columns = columns;

        // A brand-new list every time, handed over in a single assignment.
        // This used to keep one List for the control's lifetime, refill it in
        // place and then poke the ItemsControl with `ItemsSource = null;
        // ItemsSource = _rows;` to make it notice - a plain List raises no
        // change notifications of its own. That poke does not reliably work:
        // Avalonia resolves a collection to an ItemsSourceView per instance,
        // so handing back the *same* instance can leave the virtualizing panel
        // believing its source never changed, and it keeps the containers it
        // had already realized. Visible as albums that stay on screen after
        // the library behind them is gone (remove the last library folder -
        // the page header correctly says 0 songs while the grid still shows
        // every album) until any resize happens to force a fresh layout pass.
        // A different instance leaves nothing to recognise, so the panel
        // rebuilds - which is all the null-then-reassign was ever trying to
        // ask for.
        var rows = new List<AlbumGridRowViewModel>();
        for (int i = 0; i < _tiles.Count; i += _columns)
            rows.Add(new AlbumGridRowViewModel { Tiles = _tiles.Skip(i).Take(_columns).ToList(), Columns = _columns });

        _rows = rows;
        RowsList.ItemsSource = _rows;

        ApplySelection();
        ApplyExpansion();
        ApplyPlayingIndicator();
    }

    private bool RowsHold(IReadOnlyList<AlbumTileViewModel> tiles)
    {
        var at = 0;
        foreach (var row in _rows)
        {
            foreach (var tile in row.Tiles)
            {
                if (at >= tiles.Count || !ReferenceEquals(tiles[at], tile))
                    return false;
                at++;
            }
        }
        return at == tiles.Count;
    }

    private void ApplySelection()
    {
        var selected = new HashSet<string>(SelectedAlbums?.Cast<string>() ?? Enumerable.Empty<string>());
        foreach (var tile in _tiles)
            tile.IsSelected = tile.AlbumGroupKey is { } album && selected.Contains(album);
    }

    private void ApplyExpansion()
    {
        var expandedKey = ExpandedKey;
        var tracks = ExpandedTracks?.Cast<Track>().ToList() ?? new List<Track>();

        foreach (var tile in _tiles)
            tile.IsExpanded = expandedKey != null && tile.Key == expandedKey;

        foreach (var row in _rows)
        {
            var tile = expandedKey == null ? null : row.Tiles.FirstOrDefault(t => t.Key == expandedKey);
            row.IsExpanded = tile != null;
            // Availability first: ExpandedTracks builds the row objects, and
            // each one reads it as it is constructed rather than waiting for a
            // second pass to grey it in.
            row.Availability = Availability;
            // A row closing keeps its album and songs to fold away with (see
            // AlbumGridRowViewModel.ExpandedTile).
            if (tile == null)
                continue;
            row.ExpandedTile = tile;
            row.ExpandedTracks = tracks;
        }
    }

    // Same shape (and same near-no-op cost) as ApplyPlayingIndicator below -
    // only the rows that have been opened have any track rows to re-mark.
    private void ApplyAvailability()
    {
        foreach (var row in _rows)
            row.Availability = Availability;
    }

    // Cheap even though it touches every row - only a row that has been
    // opened (the one open now, and any that keeps the album it folded away
    // with - see ApplyExpansion above) has a non-empty ExpandedTracks/
    // _trackRows to iterate, so this is a no-op pass over every other row.
    private void ApplyPlayingIndicator()
    {
        foreach (var row in _rows)
            row.CurrentlyPlayingTrackId = CurrentlyPlayingTrackId;
    }

    // Resolves whichever AlbumTileControl (if any) a raw pointer event's
    // original source landed on, by walking up the visual tree - used by
    // MainView.axaml.cs's pointer handlers instead of coordinate math, since
    // tiles are now real, individually-templated controls (a virtualizing
    // list of rows) rather than manually arranged by a custom Panel.
    public AlbumTileViewModel? HitTestTile(object? eventSource) =>
        (eventSource as Visual)?.FindAncestorOfType<AlbumTileControl>(includeSelf: true)?.DataContext as AlbumTileViewModel;

    // The song(s) selected (click/Ctrl/Shift/arrow-keys - see
    // AlbumGridRowViewModel.SelectTrack/MoveSelection) within whichever row
    // is currently expanded, if any - for Cmd/Ctrl+I (MainView.axaml.cs's
    // OpenTrackInfoForSelectedAlbums), which otherwise has no way to know
    // about this song-level selection at all and would fall back to treating
    // the whole expanded album as selected instead of just the one song the
    // user actually clicked. At most one row across either grid instance is
    // ever expanded at a time (MainViewModel.ExpandedAlbumKey is shared).
    public IReadOnlyList<Track> GetExpandedRowSelectedTracks() =>
        _rows.FirstOrDefault(r => r.IsExpanded)?.SelectedTracks ?? Array.Empty<Track>();

    // Per-view scroll position, persisted across launches - see
    // MainView.axaml.cs's own GetScrollOffsetYForKey/SetScrollOffsetYForKey
    // and MainViewModel.SaveLastView/ResolveLastSidebarItem. Same shape as
    // MusicListView.GetScrollOffsetY/SetScrollOffsetY, just wrapping this
    // control's own Scroller instead.
    public double GetScrollOffsetY() => Scroller.Offset.Y;

    // Brings the row holding this tile into view - an album opened from Home
    // (see MainViewModel.ShowAlbumAsync).
    public void ScrollToTile(AlbumTileKey key)
    {
        var index = _rows.FindIndex(r => r.Tiles.Any(t => t.Key == key));
        if (index < 0)
            return;
        RowsList.ScrollIntoView(index);
        _reveal.Run();
    }

    public void SetScrollOffsetY(double y)
    {
        // Force a layout pass first so the ScrollViewer's extent reflects
        // whatever ItemsSource was just assigned, otherwise the offset gets
        // clamped against the stale (pre-update) extent - same reasoning as
        // MusicListView.SetScrollOffsetY.
        Scroller.UpdateLayout();
        Scroller.Offset = new Vector(0, y);
    }
}
