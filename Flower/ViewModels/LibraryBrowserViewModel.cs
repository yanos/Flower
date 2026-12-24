using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Flower.Controls;
using Flower.Models;
using Microsoft.Extensions.Logging;

using Flower.Services;

namespace Flower.ViewModels;

// The slice of sidebar state the browser needs to know what it is showing.
// Everything else about the sidebar - what rows exist, how they are selected,
// which device is which - stays with MainViewModel; this is only "what scope
// am I browsing right now, and what should a row look like in it".
public interface ILibraryBrowseHost
{
    SidebarItemKind? CurrentKind { get; }
    Playlist? CurrentPlaylist { get; }
    Track? CurrentlyPlayingTrack { get; }

    // The queue entry playing, which in a list made from a playlist is the
    // entry its row came from - see PlaylistControlViewModel.CurrentlyPlayingEntryId.
    Guid? CurrentlyPlayingEntryId => null;

    // Both feed TrackListBuilder's per-row availability marking - a track whose
    // origin peer is the paired server shows as streamable only while that
    // server is reachable. See TrackAvailability.
    string? PairedServerFingerprint { get; }
    bool IsPairedServerReachable { get; }

    // Persist a sort choice into AppSettings. Only Songs' sort is persisted -
    // History's is per-session, same as it always was.
    void PersistSort(string column, bool ascending);
    void PersistSortArtistAlbumsByYear(bool value);

    // The order the Albums grid and the Artists column are in - see BrowseSort.
    (BrowseSortOrder Order, bool Ascending) SortOf(BrowseSortScreen screen);
}

// Everything about *displaying* the library: the flat row list, the search
// filter, the two independent sort states, the album tile grid and the
// Artists sub-list. Split out
// of MainViewModel, where it was one of six unrelated jobs (see
// docs/ARCHITECTURE-REVIEW.md Tier 4.2).
public sealed class LibraryBrowserViewModel : ViewModelBase
{
    private readonly Library _library;
    private readonly ILibraryBrowseHost _host;
    // Threaded down to every row this builds so the download spinner animates
    // on the container's clock. Optional because the rows are also built by
    // static builders that have no container behind them - see
    // TrackRowViewModel.Clock.
    private readonly AnimationClock? _animationClock;

    public LibraryBrowserViewModel(
        Library library,
        ILibraryBrowseHost host,
        ILogger<LibraryBrowserViewModel> logger,
        AnimationClock? animationClock = null)
    {
        _library        = library;
        _host           = host;
        _logger         = logger;
        _animationClock = animationClock;
    }

    private readonly ILogger _logger;

    // ── Rows (flat list for MusicListView) ────────────────────────────────

    private ObservableCollection<TrackRowViewModel> _rows = new();
    public ObservableCollection<TrackRowViewModel> Rows
    {
        get => _rows;
        private set { _rows = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayedTracks)); }
    }

    // ── What the page shows ───────────────────────────────────────────────

    private List<Track> _currentFilteredTracks = new();
    private List<ListedTrack> _currentListing = new();

    public IReadOnlyList<Track> DisplayedTracks => _currentFilteredTracks;

    // The same, each with the entry its row is in a playlist: what a queue
    // made from this list is made of, so that it knows which entry each of
    // its songs came from.
    public IReadOnlyList<ListedTrack> DisplayedListing => _currentListing;

    // ── Sort state ────────────────────────────────────────────────────────

    private string _sortColumn    = "TrackNumber";
    private bool   _sortAscending = true;

    // History has its own independent sort state (defaulting to
    // newest-played-first) rather than sharing Songs/Albums/Artists' single
    // sort column - so clicking a header there doesn't change what Songs is
    // sorted by, and vice versa.
    private string _historySortColumn    = "LastPlayed";
    private bool   _historySortAscending = false;

    private bool IsViewingHistory => _host.CurrentKind == SidebarItemKind.History;

    public string SortColumn => IsViewingHistory ? _historySortColumn : _sortColumn;

    public bool SortAscending => IsViewingHistory ? _historySortAscending : _sortAscending;

    // Restores the persisted Songs sort at startup - AppSettings is read by
    // MainViewModel, which owns the settings object.
    public void RestoreSort(string column, bool ascending, bool artistAlbumsByYear)
    {
        _sortColumn = column;
        _sortAscending = ascending;
        _sortArtistAlbumsByYear = artistAlbumsByYear;
    }

    private bool _sortArtistAlbumsByYear;

    // When sorting by Artist, order each artist's albums by year (then disc/
    // track number within an album) instead of by whichever order they
    // happened to appear in - so an artist's discography reads
    // chronologically. Surfaced as a checkbox in ColumnSelectorWindow.
    public bool SortArtistAlbumsByYear
    {
        get => _sortArtistAlbumsByYear;
        set
        {
            if (_sortArtistAlbumsByYear == value)
                return;
            _sortArtistAlbumsByYear = value;
            OnPropertyChanged();
            _host.PersistSortArtistAlbumsByYear(value);
            if (SortColumn == "Artist")
                ScheduleFilter();
        }
    }

    /// <summary>
    /// Sets the sort outright, without the toggle <see cref="SortByColumn"/>
    /// applies when the column asked for is the one already in use, and
    /// without persisting it. For a client with no column headers to click:
    /// mobile picks the order for each screen it shows (alphabetical for its
    /// flat Songs list, album order inside an album) rather than carrying a
    /// sort the user has no way to change - see
    /// MobileMainViewModel.UseTheSortThisScreenWants.
    /// </summary>
    public void UseSort(string columnId, bool ascending)
    {
        if (_sortColumn == columnId && _sortAscending == ascending)
            return;
        _sortColumn = columnId;
        _sortAscending = ascending;
        NotifySortChanged();
    }

    public void SortByColumn(string? columnId)
    {
        if (columnId == null)
            return;

        if (IsViewingHistory)
        {
            if (_historySortColumn == columnId)
                _historySortAscending = !_historySortAscending;
            else
            {
                _historySortColumn    = columnId;
                _historySortAscending = true;
            }
            NotifySortChanged();
            ScheduleFilter();
            return;
        }

        if (_sortColumn == columnId)
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn    = columnId;
            _sortAscending = true;
        }
        NotifySortChanged();
        ScheduleFilter();
        _host.PersistSort(_sortColumn, _sortAscending);
    }

    // History carries its own independent sort state, so switching to or
    // from it changes what SortColumn/SortAscending report
    // without anything actually being re-sorted - MainViewModel calls this on
    // every sidebar selection change for that reason.
    public void NotifySortChanged()
    {
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
    }

    // ── Filter ────────────────────────────────────────────────────────────

    private List<Track> _allTracks = new();
    private CancellationTokenSource? _filterCts;

    // ScheduleFilter's debounce. Settable so a test can stretch it past any
    // timeout and tell a path that waits for it from one that does not,
    // without racing a stopwatch against a loaded machine.
    internal TimeSpan FilterDebounce { get; set; } = TimeSpan.FromMilliseconds(250);

    private string? _filterText;
    public string? FilterText
    {
        get => _filterText;
        set
        {
            _filterText = value;
            OnPropertyChanged();
            ScheduleFilter();
        }
    }

    // The desktop Artists column's own box, over the names: the artists whose
    // name it finds (VisibleSubListItems). FilterText, beside the picked
    // artist's name, narrows that artist's songs instead (ArtistPageViewModel).
    private string? _artistFilterText;
    public string? ArtistFilterText
    {
        get => _artistFilterText;
        set
        {
            if (_artistFilterText == value)
                return;
            _artistFilterText = value;
            OnPropertyChanged();
            RebuildVisibleSubListItems();
        }
    }

    // ── Expanded album (inline within the tile grid) ──────────────────────

    // The one album (if any) currently expanded inline within the grid - see AlbumGridView/AlbumGridRowControl for the actual
    // expand/collapse rendering+animation. Deliberately independent of
    // SelectedSubItems (Ctrl/Shift multi-select for drag-to-playlist, see
    // MainView.axaml.cs's AlbumGrid_PointerPressed) - a plain click toggles
    // this and never touches multi-select; Ctrl/Shift-click never touches this.
    //
    // Keyed by tile rather than by album name - see AlbumTileKey.
    private AlbumTileKey? _expandedAlbumKey;
    public AlbumTileKey? ExpandedAlbumKey
    {
        get => _expandedAlbumKey;
        private set
        {
            _expandedAlbumKey = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExpandedAlbumName));
        }
    }

    // The expanded tile's album name, for the callers that genuinely work in
    // names: Get Info's fallback to "whatever is expanded"
    // (AlbumTrackInfoSelection) and the tile selection it falls back through,
    // both of which are name-based because the tile *selection* is. Only the
    // expansion needed to become finer-grained than a name.
    public string? ExpandedAlbumName => _expandedAlbumKey?.Name;

    // The expanded album as an album is picked (AlbumGroup) - what Get Info
    // falls back to, through GetTracksForSubListItems, with no tile picked.
    public string? ExpandedAlbumGroupKey =>
        _expandedAlbumTracks.Count > 0 ? AlbumGroup.KeyOf(_expandedAlbumTracks[0]) : null;

    private ObservableCollection<Track> _expandedAlbumTracks = new();
    public ObservableCollection<Track> ExpandedAlbumTracks
    {
        get => _expandedAlbumTracks;
        private set { _expandedAlbumTracks = value; OnPropertyChanged(); }
    }

    // Accordion behavior - clicking the already-expanded album collapses it;
    // clicking a different one switches straight to it (see
    // AlbumGrid_PointerPressed).
    public void ToggleAlbumExpanded(AlbumTileViewModel? tile)
    {
        if (tile == null)
            return;

        if (_expandedAlbumKey == tile.Key)
        {
            CollapseExpandedAlbum();
            return;
        }

        ExpandedAlbumKey = tile.Key;
        ExpandedAlbumTracks = ExpandedTracksFor(tile);
    }

    // An arrow key in the Albums grid (AlbumGridKeyboard): the album moved to
    // is selected alone, as a click selects it, and an open album moves with
    // it - so the open album is still the selected one, as after a click.
    public void MoveToAlbum(AlbumTileViewModel tile)
    {
        if (tile.AlbumGroupKey is { } album)
            SetSelectedSubItems([album]);
        if (_expandedAlbumKey != null && _expandedAlbumKey != tile.Key)
            ToggleAlbumExpanded(tile);
    }

    // Every fresh visit to Albums starts with nothing expanded,
    // never a remembered one - matches mobile, where switching tabs and back
    // always starts at the flat grid too.
    public void CollapseExpandedAlbum()
    {
        ExpandedAlbumKey = null;
        ExpandedAlbumTracks = new ObservableCollection<Track>();
    }

    // The tile's own tracks, in disc/track order. Taken from the tile rather
    // than re-derived by filtering the library on the album name: the tile
    // already carries exactly the tracks its grid grouped into it, so there is
    // nothing to reconstruct.
    public static ObservableCollection<Track> ExpandedTracksFor(AlbumTileViewModel tile) =>
        new(tile.Tracks
            .OrderBy(t => t.DiscNumber)
            .ThenBy(t => t.TrackNumber));

    // ── Tile grids ────────────────────────────────────────────────────────

    // Rebuilt in Repopulate (every LibraryChanged, and every TrackChanged that
    // reshapes) - see AlbumGridBuilder, the same shared builder mobile's own
    // grid uses. Alphabetical. Reassigned
    // wholesale rather than Clear()+Add() in a loop - same reasoning as
    // SubListItems below: one PropertyChanged per rebuild instead of one per
    // item, which matters on a library with a thousand-plus albums.
    private ObservableCollection<AlbumTileViewModel> _albumGridTiles = new();
    public ObservableCollection<AlbumTileViewModel> AlbumGridTiles
    {
        get => _albumGridTiles;
        private set { _albumGridTiles = value; OnPropertyChanged(); }
    }

    // Through the merge that keeps a tile the user is
    // looking at - and, more to the point, one whose album download is still
    // running - rather than replacing it with an equivalent-looking fresh
    // instance. See AlbumTileMerge, and TrackRowMerge for the row-list
    // original. Retired tiles are disposed for the same reason retired rows
    // are: an abandoned spinner otherwise keeps its animation-clock
    // subscription, and the tile behind it, alive forever.
    private void SetTiles(IReadOnlyList<AlbumTileViewModel> albums)
    {
        var mergedAlbums = AlbumTileMerge.Apply(AlbumGridTiles, albums, out var retiredAlbums);

        AlbumGridTiles = new ObservableCollection<AlbumTileViewModel>(
            BrowseSort.InGridOrder(mergedAlbums, _host.SortOf(BrowseSortScreen.Albums)));

        foreach (var tile in retiredAlbums)
            tile.Dispose();
    }

    // The grid put in the order just picked, the same tiles in it - a sort
    // is not a rebuild, and a tile's download spinner keeps turning.
    public void ResortAlbumGrid() =>
        AlbumGridTiles = new ObservableCollection<AlbumTileViewModel>(
            BrowseSort.InGridOrder(AlbumGridTiles, _host.SortOf(BrowseSortScreen.Albums)));

    // Filtered as RebuildRowsAsync filters it. The debounced rebuild that
    // follows lays the grid out again, and when the two disagreed a filtered
    // grid was the whole library for a second in between.
    private void RebuildAlbumGrids()
    {
        SetTiles(AlbumGridBuilder.Filter(AlbumGridBuilder.Build(_allTracks), _filterText));
        ApplyTileAvailability();

        // An expanded album's tracks came from a tile built against the
        // previous _allTracks snapshot, and every tile has just been replaced -
        // so re-find the expanded one by key and take its tracks, or a library
        // change (a rescan, a download completing, a tag edit) leaves the
        // expansion showing stale Track references.
        //
        // Nothing matching means the album stopped existing under that name or
        // artist, which collapses it rather than leaving an expansion attached
        // to a tile that is no longer there.
        if (_expandedAlbumKey is { } expanded)
        {
            var tile = AlbumGridTiles.FirstOrDefault(t => t.Key == expanded);
            if (tile == null)
                CollapseExpandedAlbum();
            else
                ExpandedAlbumTracks = ExpandedTracksFor(tile);
        }
    }

    // ── Sub-list (Artists picker) ─────────────────────────────────────────

    private ObservableCollection<string> _subListItems = new();
    public ObservableCollection<string> SubListItems
    {
        get => _subListItems;
        private set { _subListItems = value; OnPropertyChanged(); }
    }

    private string? _selectedSubItem;
    private string? _lastSelectedArtist;

    // The last artist picked, saved across launches (MainViewModel.SaveLastView).
    public string? LastSelectedArtist
    {
        get => _lastSelectedArtist;
        set => _lastSelectedArtist = value;
    }
    private HashSet<string> _selectedSubItems = new();

    // The songs of the albums or artists picked, as of the pick or the last
    // rebuild - taken then because a rename changes the very Track objects the
    // library holds, so by the next Repopulate there is no asking which songs
    // carried the old name. See FollowRenamedPicks.
    private HashSet<Guid> _pickedSongs = new();

    private HashSet<Guid> PickedSongs() =>
        GetTracksForSubListItems(_selectedSubItems).Select(t => t.Id).ToHashSet();

    // The full multi-selection of albums (AlbumGroup's keys) or artist names
    // - drives both
    // the track-list union filter (GetBaseTracksForFilter) and what gets
    // dragged onto a playlist (GetTracksForSubListItems). SelectedSubItem below
    // stays the "primary" (first) item for single-item consumers.
    public IReadOnlyCollection<string> SelectedSubItems => _selectedSubItems;

    public string? SelectedSubItem
    {
        get => _selectedSubItem;
        set => ApplySubItemSelection(value != null ? new[] { value } : Array.Empty<string>());
    }

    // Used by SubList's multi-select drag/selection-sync code in MainView.axaml.cs.
    public void SetSelectedSubItems(IReadOnlyList<string> items) => ApplySubItemSelection(items);

    private void ApplySubItemSelection(IReadOnlyList<string> items) => ApplySubItemSelection(items, immediate: false);

    // immediate=true bypasses ScheduleFilter's 250ms debounce the same way
    // RebuildRowsImmediatelyAsync's other callers do - used only by
    // MainViewModel's OnSidebarSelectionChanged, a single discrete navigation
    // (sidebar click), not the rapid-fire callers (typing a search query,
    // sub-list drag-multi-select) that still want the debounce. Without this,
    // switching sidebar views showed the previous view's stale rows for the
    // debounce's own delay before the new view's rows appeared - visible as
    // a flash of the old view on every switch, most noticeable jumping to
    // Songs from a small filtered view.
    public void ApplySubItemSelection(IReadOnlyList<string> items, bool immediate)
    {
        _selectedSubItems = new HashSet<string>(items);
        _selectedSubItem  = items.Count > 0 ? items[0] : null;
        _pickedSongs = PickedSongs();
        RememberSubItemSelection(_selectedSubItem);
        OnPropertyChanged(nameof(SelectedSubItem));
        OnPropertyChanged(nameof(SelectedSubItems));
        if (immediate)
            _ = RebuildRowsImmediatelyAsync();
        else
            ScheduleFilter();
    }

    private void RememberSubItemSelection(string? value)
    {
        if (value == null)
            return;
        if (_host.CurrentKind == SidebarItemKind.Artists)
            _lastSelectedArtist = value;
    }

    // Albums no longer auto-selects an album on a fresh visit - it starts at
    // the grid instead, matching mobile's Albums tab. Only Artists keeps the
    // old auto-select-first/remembered behavior, since its plain-text picker is
    // unchanged.
    public string? InitialSubItemForCurrentView() =>
        _host.CurrentKind == SidebarItemKind.Artists
            ? (_lastSelectedArtist != null && _subListItems.Contains(_lastSelectedArtist)
                ? _lastSelectedArtist
                : FirstListedArtist())
            : null;

    // The top of the column as it is sorted - which is the first name only
    // until another order is picked.
    private string? FirstListedArtist()
    {
        var sort = _host.SortOf(BrowseSortScreen.Artists);
        return sort == BrowseSort.DefaultFor(BrowseSortScreen.Artists)
            ? _subListItems.FirstOrDefault()
            : InArtistOrder(_subListItems, sort).FirstOrDefault();
    }

    // Every artist's picture or covers, wherever they are drawn - see
    // ArtistIcons. Here because Repopulate is where the library changes.
    public ArtistIcons ArtistIcons { get; } = new();

    // The desktop Artists column: SubListItems narrowed by ArtistFilterText,
    // whose box sits at that column's head - the artists whose name it finds, the
    // way the phone's artist list filters (MobileMainViewModel
    // .FilterArtistPicker). A list of its own rather than SubListItems
    // narrowed in place: the phone builds its artist list from SubListItems,
    // and sets the filter on its track lists.
    private ObservableCollection<string> _visibleSubListItems = new();
    public ObservableCollection<string> VisibleSubListItems
    {
        get => _visibleSubListItems;
        private set { _visibleSubListItems = value; OnPropertyChanged(); }
    }

    //
    // In the order picked from the page's Sort button (BrowseSort) - this
    // list only, never SubListItems, which the phone sorts for itself and
    // would then turn round twice.
    private void RebuildVisibleSubListItems()
    {
        var sort = _host.CurrentKind == SidebarItemKind.Artists
            ? _host.SortOf(BrowseSortScreen.Artists)
            : BrowseSort.DefaultFor(BrowseSortScreen.Artists);
        var unsorted = sort == BrowseSort.DefaultFor(BrowseSortScreen.Artists);

        if (string.IsNullOrWhiteSpace(_artistFilterText) || _host.CurrentKind != SidebarItemKind.Artists)
        {
            if (unsorted)
            {
                if (!ReferenceEquals(_visibleSubListItems, _subListItems))
                    VisibleSubListItems = _subListItems;
                return;
            }
            VisibleSubListItems = new ObservableCollection<string>(InArtistOrder(_subListItems, sort));
            return;
        }
        var filter = _artistFilterText;
        var found = _subListItems.Where(a => SearchText.Contains(a, filter)).ToList();
        VisibleSubListItems = new ObservableCollection<string>(unsorted ? found : InArtistOrder(found, sort));
    }

    private List<string> InArtistOrder(IReadOnlyList<string> names, (BrowseSortOrder Order, bool Ascending) sort)
    {
        var byArtist = BrowseSort.TracksByArtist(_allTracks);
        return BrowseSort.InArtistOrder(names, n => byArtist.GetValueOrDefault(n) ?? [], sort);
    }

    public void ResortArtists() => RebuildVisibleSubListItems();

    // followRenamedPicks only from Repopulate: on a move between pages the
    // pick is still the last page's, and is about to be replaced anyway.
    public void RebuildSubListItems(bool followRenamedPicks = false)
    {
        // Albums by AlbumGroup's key, not their name: two albums of one name
        // are two albums.
        if (_host.CurrentKind == SidebarItemKind.Albums)
            SubListItems = new ObservableCollection<string>(
                _allTracks.Select(AlbumGroup.KeyOf).OfType<string>().Distinct()
                    .OrderBy(AlbumGroup.NameOf).ThenBy(k => k, StringComparer.Ordinal));
        else if (_host.CurrentKind == SidebarItemKind.Artists)
            SubListItems = new ObservableCollection<string>(ArtistNames.Of(_allTracks));
        else
            SubListItems = new ObservableCollection<string>();

        var followed = followRenamedPicks && FollowRenamedPicks();
        RebuildVisibleSubListItems();
        if (followed)
        {
            OnPropertyChanged(nameof(SelectedSubItem));
            OnPropertyChanged(nameof(SelectedSubItems));
        }
    }

    // An album or artist renamed while picked - in Track Info, or by a sync -
    // is no longer listed. The desktop then picked the first artist listed and
    // scrolled the column to the top to show it, and the phone's album screen,
    // still on the old name, said "Nothing here". The pick follows the songs
    // instead, to whatever they are by now. Done before the new names are
    // published, so nothing sees the pick on a name the list has lost, and
    // only where a picked name is gone: an album or artist some of whose songs
    // were renamed is still there, and stays picked.
    private bool FollowRenamedPicks()
    {
        Func<Track, string?> nameOf;
        IEqualityComparer<string> comparer;
        switch (_host.CurrentKind)
        {
            case SidebarItemKind.Albums:
                nameOf = AlbumGroup.KeyOf;
                comparer = StringComparer.Ordinal;
                break;
            case SidebarItemKind.Artists:
                nameOf = t => t.Artists;
                comparer = ArtistNames.Comparer;
                break;
            default:
                return false;
        }
        if (_selectedSubItems.Count == 0)
            return false;

        var listed = new HashSet<string>(_subListItems, comparer);
        if (_selectedSubItems.All(listed.Contains))
            return false;

        var byName = _subListItems.ToDictionary(n => n, comparer);
        var now = _allTracks
            .Where(t => _pickedSongs.Contains(t.Id) && nameOf(t) is { } name && byName.ContainsKey(name))
            .Select(t => byName[nameOf(t)!])
            .Concat(_selectedSubItems.Where(listed.Contains).Select(n => byName[n]))
            .Distinct()
            .ToList();
        if (now.Count == 0)
            return false;

        _selectedSubItems = new HashSet<string>(now);
        _selectedSubItem  = now[0];
        RememberSubItemSelection(_selectedSubItem);
        return true;
    }

    // Resolves the tracks behind a set of SubListItems entries (album or artist
    // names, depending on the current sidebar view) - used by the drag-albums/
    // artists-onto-a-playlist gesture in MainView.axaml.cs, which drags the
    // sub-list's selected string items rather than specific Tracks.
    public IEnumerable<Track> GetTracksForSubListItems(IEnumerable<string> items)
    {
        var set = new HashSet<string>(items);
        var artists = new HashSet<string>(items, ArtistNames.Comparer);
        return _host.CurrentKind switch
        {
            SidebarItemKind.Albums
                => _allTracks.Where(t => AlbumGroup.KeyOf(t) is { } album && set.Contains(album)),
            SidebarItemKind.Artists => _allTracks.Where(t => t.Artists != null && artists.Contains(t.Artists)),
            _ => Enumerable.Empty<Track>()
        };
    }

    // A playlist's rows are its entries; a folder's are its playlists' songs,
    // each once.
    private List<ListedTrack> GetBaseTracksForFilter() => _host.CurrentKind switch
    {
        SidebarItemKind.Playlist when _host.CurrentPlaylist is { IsFolder: false } playlist
            => playlist.ShownEntries.Select(ListedTrack.Of).ToList(),
        _ => GetBaseSongsForFilter().Select(t => new ListedTrack(t)).ToList(),
    };

    private List<Track> GetBaseSongsForFilter()
    {
        return _host.CurrentKind switch
        {
            SidebarItemKind.Playlist when _host.CurrentPlaylist != null
                => new List<Track>(PlaylistTree.TracksOf(_host.CurrentPlaylist, _library.Playlists)),
            SidebarItemKind.Albums when _selectedSubItems.Count > 0
                => _allTracks.Where(t => AlbumGroup.KeyOf(t) is { } album && _selectedSubItems.Contains(album)).ToList(),
            SidebarItemKind.Albums
                => new List<Track>(),
            SidebarItemKind.Artists when _selectedSubItems.Count > 0
                => _selectedSubItems.ToHashSet(ArtistNames.Comparer) is var artists
                    ? _allTracks.Where(t => t.Artists != null && artists.Contains(t.Artists)).ToList()
                    : [],
            SidebarItemKind.Artists
                => new List<Track>(),
            // Home draws its shelves from the library itself (HomeViewModel),
            // Search its results (SearchViewModel), and the Queue its rows
            // from the queue (QueueViewModel), so a row per track would be
            // built for nothing.
            SidebarItemKind.Device or SidebarItemKind.Settings or SidebarItemKind.Home or SidebarItemKind.Search or SidebarItemKind.Queue
                => new List<Track>(),
            // Never-played tracks would otherwise just clutter the bottom/top of
            // a "newest played first" sort with a meaningless null - History only
            // makes sense for tracks that actually have a LastPlayedAt.
            SidebarItemKind.History
                => _allTracks.Where(t => t.LastPlayedAt != null).ToList(),
            SidebarItemKind.Duplicates
                => DuplicateSongs.Find(_allTracks).SelectMany(group => group).ToList(),
            _ => _allTracks
        };
    }

    // Identifies the currently displayed track list (Songs / a given album /
    // artist / playlist) so the view can remember a separate scroll position
    // and selection for each one.
    public string CurrentViewKey => _host.CurrentKind switch
    {
        // Keyed on the whole set (sorted, so order doesn't matter) rather than
        // just the primary item - otherwise two different multi-selections that
        // happen to share the same first-selected item would collide and
        // incorrectly share saved scroll/selection state in ApplyRows.
        SidebarItemKind.Albums        => $"album:{string.Join('\u0001', _selectedSubItems.OrderBy(s => s))}",
        SidebarItemKind.Artists       => $"artist:{string.Join('\u0001', _selectedSubItems.OrderBy(s => s))}",
        SidebarItemKind.Playlist      => $"playlist:{_host.CurrentPlaylist?.Name}",
        SidebarItemKind.History       => "history",
        SidebarItemKind.Duplicates    => "duplicates",
        SidebarItemKind.Home          => "home",
        SidebarItemKind.Queue         => "queue",
        // Both build no rows (GetBaseTracksForFilter). Keyed as Songs, a
        // rebuild there - a play or a sync while away - kept nothing as Songs'
        // own rows, and Songs came back empty.
        SidebarItemKind.Search        => "search",
        SidebarItemKind.Device        => "device",
        SidebarItemKind.Settings      => "settings",
        _                             => "songs"
    };

    // ── Rebuild pipeline ──────────────────────────────────────────────────

    // Re-snapshots the library and rebuilds everything derived from it - called
    // on every Library.LibraryChanged, and every TrackChanged that can move a
    // track between albums or sort positions.
    public void Repopulate()
    {
        _allTracks = new List<Track>(_library.Tracks);
        ArtistIcons.LibraryChanged(_allTracks);
        _logger.LogInformation("Library view repopulated: {Count} track(s)", _allTracks.Count);
        RebuildSubListItems(followRenamedPicks: true);
        _pickedSongs = PickedSongs();
        RebuildAlbumGrids();
        ScheduleFilter();
    }

    // Was async void - a throw here (rather than the OperationCanceledException
    // it already handles) would tear the process down, since
    // TaskScheduler.UnobservedTaskException does not observe async void. See
    // ARCHITECTURE-REVIEW's "async void on non-event-handler paths" note.
    // Forget() rather than a bare `_ =` so an unexpected fault is observed and
    // logged rather than vanishing into a Task nobody awaits.
    public void ScheduleFilter() => ScheduleFilterAsync().Forget(_logger, "Filter rebuild");

    private async Task ScheduleFilterAsync()
    {
        var token = BeginRowsRebuild();

        try
        {
            await Task.Delay(FilterDebounce, token);
            await RebuildRowsAsync(token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            EndRowsRebuild(token);
        }
    }

    // True from the moment a rebuild is asked for until its rows land (or it
    // fails). Rows in between still belong to whatever scope came before, so
    // an empty Rows then says nothing about the scope now selected - mobile
    // switching from the Albums grid (whose own Rows are empty) to Songs showed
    // "Nothing here" for the length of the debounce and the build. A rebuild
    // superseded by a newer one leaves the flag to that newer one.
    public bool IsRowsRebuildPending { get; private set; }

    private CancellationToken BeginRowsRebuild()
    {
        _filterCts?.Cancel();
        _filterCts = new CancellationTokenSource();
        // Raised on the way up as well as down: mobile's empty state can be
        // re-read before this (a sidebar change raises SubListItems first) and
        // nothing else would tell it the rows it saw are on their way out.
        // Only on the change, so typing into the filter is not one event per key.
        if (!IsRowsRebuildPending)
        {
            IsRowsRebuildPending = true;
            OnPropertyChanged(nameof(IsRowsRebuildPending));
        }
        return _filterCts.Token;
    }

    private void EndRowsRebuild(CancellationToken token)
    {
        if (!IsRowsRebuildPending || _filterCts?.Token != token)
            return;
        IsRowsRebuildPending = false;
        OnPropertyChanged(nameof(IsRowsRebuildPending));
    }

    private async Task RebuildRowsAsync(CancellationToken token, bool includeGridTiles = true)
    {
        var text       = _filterText;
        // Playlists have a user-defined (drag-reorderable) track order rather
        // than a sortable one, so ignore the column sort while viewing one.
        // History uses its own independent sort state (see SortColumn).
        var sortCol    = _host.CurrentKind == SidebarItemKind.Playlist ? "PlaylistOrder" : SortColumn;
        var sortAsc    = SortAscending;
        var playing    = _host.CurrentlyPlayingTrack;
        var baseTracks = GetBaseTracksForFilter();
        var allTracks  = _allTracks;
        // Read with the snapshot above, not after the plan: a change landing
        // mid-build must leave the cached rows looking stale, not current.
        // Both tokens: a play moves only the listening one, and a list sorted
        // by plays has to hear of it.
        var libraryChangeToken = $"{_library.ChangeToken}/{_library.ListeningToken}";
        var pairedServerFingerprint = _host.PairedServerFingerprint;
        var pairedServerReachable   = _host.IsPairedServerReachable;
        // Albums shows a tile grid instead of Rows built straight
        // from _allTracks, not from GetBaseTracksForFilter's (mostly
        // Albums-view-irrelevant) result - so without this, FilterText had no
        // effect on the grid at all. Rebuilt here, alongside Rows, on every
        // filter/sort/view change rather than only on a rescan (see
        // RebuildAlbumGrids), so typing in the search box while on Albums
        // actually narrows the grid.
        //
        // includeGridTiles=false skips the build entirely - mobile (the
        // only caller that passes false, via RebuildRowsImmediatelyAsync)
        // has its own separate AlbumGridRows on MobileMainViewModel (rebuilt
        // only on library changes, not on every navigation - see
        // RebuildAlbumGrid there) and never reads AlbumGridTiles at all, so
        // building a full-library tile grid on every single
        // drill-in/back-navigation was pure wasted work there - confirmed on
        // a real device as a large chunk of the pause after tapping Back.
        // Desktop got the same treatment mobile already had, just derived
        // rather than passed in: the tile grid is only ever *painted* on the
        // Albums view, yet every rebuild built it - a full pass over the whole
        // library, discarded unread, on every keystroke and every drill-in
        // while viewing Songs, Artists or a playlist. Switching to Albums runs MainViewModel's
        // OnSidebarSelectionChanged, which rebuilds through here again, so they
        // is always built before the view that reads it appears. See
        // ARCHITECTURE-REVIEW Tier 1.5.
        var buildGrids = includeGridTiles &&
            _host.CurrentKind is SidebarItemKind.Albums;

        // A scope left since nothing it is built from changed comes back as it
        // was, synchronously: no plan, no new rows. Returning to Songs from an
        // album used to re-sort the whole library and allocate a row per track
        // before the screen could even start to slide, because Main.Rows had
        // meanwhile been rebuilt for the album and the Songs rows discarded.
        // Playlists and History are always rebuilt - their contents change
        // (a reorder, a play) without anything in the signature moving - and
        // so is any rebuild that also builds the tile grid, which is not kept.
        var scopeKey  = CurrentViewKey;
        var signature = new RowsSignature(allTracks, libraryChangeToken, text, sortCol, sortAsc, _sortArtistAlbumsByYear, pairedServerFingerprint, pairedServerReachable);
        var cached    = CachedScope(scopeKey);
        if (cached != null && cached.Signature == signature && !buildGrids
            && _host.CurrentKind is not (SidebarItemKind.Playlist or SidebarItemKind.History))
        {
            RememberScope(cached);
            // The one thing that moves under a cached scope without touching
            // its signature - UpdatePlayingIndicators only reaches the rows on
            // screen.
            MarkPlaying(cached.Rows);
            _currentFilteredTracks = cached.Tracks;
            _currentListing = cached.Listing;
            IsRowsRebuildPending = false;
            _logger.LogTrace("Rows reused: {Rows} row(s) ({Kind})", cached.Rows.Count, _host.CurrentKind);
            PublishRows(cached.Rows);
            OnPropertyChanged(nameof(DisplayedTracks));
            return;
        }

        // Only the plan - filter, sort and album grouping over plain Tracks -
        // runs off the UI thread. Turning it into rows is a UI-thread job now
        // that rows are reused rather than reallocated (see TrackRowMerge):
        // ApplyPlan writes to instances that are live and bound, and raises
        // PropertyChanged on them.
        var (plan, albumTiles) = await Task.Run(() =>
        {
            var builtPlan = TrackListBuilder.Plan(baseTracks, text, sortCol, sortAsc, playing, _sortArtistAlbumsByYear, pairedServerFingerprint, pairedServerReachable);
            if (!buildGrids)
                return (builtPlan, (List<AlbumTileViewModel>?)null);

            return (builtPlan, AlbumGridBuilder.Filter(AlbumGridBuilder.Build(allTracks), text));
        }, token);

        if (token.IsCancellationRequested)
            return;

        // Cleared before Rows is raised below, so whoever reacts to the new
        // rows already reads the rebuild as done.
        IsRowsRebuildPending = false;

        // Only this scope's own rows are offered for reuse, never whichever
        // scope happens to be on screen: reusing re-points a row's album
        // grouping at this plan, and a row still cached for Songs would carry
        // an album's grouping back there. So every row belongs to exactly one
        // scope, and only ever gets retired - disposed - from that one.
        var rows = TrackRowMerge.Apply(cached?.Rows, plan, out var retired, _animationClock);

        var filteredTracks = new List<Track>(plan.Count);
        var listing = new List<ListedTrack>(plan.Count);
        foreach (var entry in plan)
        {
            filteredTracks.Add(entry.Track);
            listing.Add(new ListedTrack(entry.Track, entry.EntryId));
        }
        _currentFilteredTracks = filteredTracks;
        _currentListing = listing;
        RememberScope(new ScopeRows(scopeKey, signature, rows, filteredTracks, listing));

        // Only the rows that did *not* survive the merge are dropped on the
        // floor here, so anything they own that isn't purely managed memory has
        // to be released explicitly - in practice the download spinner's
        // animation-clock subscription, which otherwise outlives the row it
        // belonged to (see TrackRowViewModel.Dispose). Disposing the reused
        // ones would kill a spinner that is still on screen and still
        // downloading.
        // Debug, not Information: this runs on every keystroke in the search
        // box, not just on a library change - unlike Repopulate's own line
        // above, which is the once-per-library-update counterpart to Library's
        // "Library updated" and is what tells the two apart in a log.
        _logger.LogTrace("Rows rebuilt: {Rows} row(s) from {Base} track(s) of {All} ({Kind})",
            rows.Count, baseTracks.Count, allTracks.Count, _host.CurrentKind);

        // The plan marks every copy of the playing song; only one is playing.
        MarkPlaying(rows);
        PublishRows(rows);
        foreach (var row in retired)
            row.Dispose();
        if (buildGrids)
        {
            SetTiles(albumTiles!);
            ApplyTileAvailability();
        }
        OnPropertyChanged(nameof(DisplayedTracks));
    }

    // Same instance when nothing moved or one row did (a playlist reorder),
    // so a bound ListBox sees a single Move rather than a Reset - see
    // TrackRowMerge.TryApplyInPlace. Rows is still raised, since desktop's
    // MusicListView re-reads it on that (and rebuilds its album-group
    // index, which a move can change) rather than following the collection.
    private void PublishRows(List<TrackRowViewModel> rows)
    {
        if (TrackRowMerge.TryApplyInPlace(_rows, rows))
        {
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(DisplayedTracks));
        }
        else
        {
            Rows = new ObservableCollection<TrackRowViewModel>(rows);
        }
    }

    // ── Rows per scope ────────────────────────────────────────────────────

    // Everything a scope's rows are built from, bar the scope itself and the
    // playing track (patched on reuse instead). Both halves of the library are
    // needed. The track list, by reference, is what Repopulate replaces on a
    // library change - but only once its posted handler runs. The library's
    // two tokens move at once, and also for what changes a track in place
    // without replacing the list: a star (ChangeToken), or a play count, a
    // last-played stamp, a reported play (ListeningToken).
    private readonly record struct RowsSignature(
        List<Track> AllTracks,
        string LibraryChangeToken,
        string? FilterText,
        string? SortColumn,
        bool SortAscending,
        bool SortArtistAlbumsByYear,
        string? PairedServerFingerprint,
        bool PairedServerReachable);

    private sealed record ScopeRows(
        string Key, RowsSignature Signature, List<TrackRowViewModel> Rows, List<Track> Tracks, List<ListedTrack> Listing);

    // The same bound ScreenControlFactory keeps screens to, so every screen
    // mobile still holds can come back to its own rows. Most recent last.
    private const int MaxCachedScopes = 6;
    private readonly List<ScopeRows> _scopeRows = new();

    private ScopeRows? CachedScope(string key) => _scopeRows.Find(s => s.Key == key);

    // A scope's rows are its own (see RebuildRowsAsync), so an evicted scope's
    // can all go: none of them is on screen, or it would not be the oldest.
    private void RememberScope(ScopeRows scope)
    {
        _scopeRows.RemoveAll(s => s.Key == scope.Key);
        _scopeRows.Add(scope);
        while (_scopeRows.Count > MaxCachedScopes)
        {
            foreach (var row in _scopeRows[0].Rows)
                row.Dispose();
            _scopeRows.RemoveAt(0);
        }
    }

    // Bypasses ScheduleFilter's own 250ms debounce - meant for a single,
    // discrete navigation action (mobile drilling into a specific album/
    // playlist - see MobileMainViewModel's SelectAlbumOrArtistCore/
    // SelectArtistAlbum/SelectHomeAlbum/SelectPlaylist) rather than
    // a rapid-fire one like typing a search query or desktop's own sub-list
    // multi-select drag, which still want the debounce and so still go
    // through SelectedSubItem's own setter/ScheduleFilter as before.
    // Without this, drilling into an album showed the previous scope's
    // tracks (or the whole library) for up to the debounce's own delay
    // before the newly-scoped list actually appeared - confirmed on a real
    // device as a ~500ms flash of a different album's songs on every
    // drill-in. Returns false if superseded by a newer filter/navigation
    // change before this one finished, so a caller with its own
    // follow-up work (see GoToCurrentlyPlayingTrackAsync) can skip it.
    //
    // includeGridTiles defaults to true so the one desktop caller
    // (GoToCurrentlyPlayingTrackAsync, which can run while Albums is the
    // active sidebar view) keeps getting fresh grid tiles
    // without having to know to ask for them - mobile's 5 call sites pass
    // false explicitly instead, since mobile never reads them at all.
    public async Task<bool> RebuildRowsImmediatelyAsync(bool includeGridTiles = true)
    {
        var token = BeginRowsRebuild();
        try
        {
            await RebuildRowsAsync(token, includeGridTiles);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            EndRowsRebuild(token);
        }
    }

    // ── Row-level refreshes ───────────────────────────────────────────────

    public void UpdatePlayingIndicators() => MarkPlaying(_rows);

    // One row lit, even where the list holds the playing song twice: the
    // entry the queue is playing, when the queue was made from this list -
    // or the song's first row, when it was started from somewhere else.
    private void MarkPlaying(IList<TrackRowViewModel> rows)
    {
        var lit = PlayingRowIndex(rows, _host.CurrentlyPlayingTrack, _host.CurrentlyPlayingEntryId);
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].IsCurrentlyPlaying = i == lit;
            rows[i].IsBeforePlaying = i + 1 == lit;
        }
    }

    // Which of rows is the playing one, -1 for none - see MarkPlaying.
    private static int PlayingRowIndex(IList<TrackRowViewModel> rows, Track? playing, Guid? entry)
    {
        if (playing == null)
            return -1;
        var first = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Track.Id != playing.Id)
                continue;
            if (entry != null && rows[i].EntryId == entry)
                return i;
            if (first < 0)
                first = i;
        }
        return first;
    }

    // A play, a star or an option changes a cell or two on the rows showing
    // those tracks - re-raise exactly those rather than rebuilding every row.
    // Every row, not the first: a playlist can hold the same track twice.
    public void NotifyTracksChanged(IReadOnlyList<Track> tracks)
    {
        var ids = new HashSet<Guid>(tracks.Count);
        foreach (var track in tracks)
            ids.Add(track.Id);

        foreach (var row in _rows)
        {
            if (ids.Contains(row.Track.Id))
                row.NotifyTrackChanged();
        }
    }

    public void ApplyTrackAvailability(string? pairedServerFingerprint, bool reachable)
    {
        TrackAvailability.Apply(_rows, pairedServerFingerprint, reachable);
        ApplyTileAvailability();
    }

    // The tile grid is rebuilt far less often than the rows are (only on a
    // library change, or on entering the view that paints it),
    // so they need re-marking on their own whenever the server's reachability
    // moves under them - otherwise a grid built while the server was up stays
    // at full strength for as long as it is left on screen. Reads the host
    // rather than taking parameters: unlike the rows, this also runs from
    // RebuildAlbumGrids, which has no reachability arguments to hand.
    private void ApplyTileAvailability()
    {
        TrackAvailability.Apply(AlbumGridTiles, _host.PairedServerFingerprint, _host.IsPairedServerReachable);
    }
}
