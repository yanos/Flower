using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Media.Imaging;

using Flower.Models;
using Flower.Services;

namespace Flower.ViewModels;

// Which tile a grid is talking about, for the one thing that has to name a
// single tile rather than a single album: the inline expansion (see
// LibraryBrowserViewModel.ExpandedAlbumKey).
//
// An album name alone will not do it, and that is not a corner case. Home's
// shelves group by album artist and album (LibrarySnapshot), so a
// various-artists compilation can be one tile per contributor - a dozen tiles
// reading "Virtual Dreams II", differing only in the artist underneath. Keyed
// by name, clicking any one of them expanded every one of them at once, each
// showing the whole compilation.
//
// Artist is part of the key rather than a tiebreaker because it is exactly what
// the grouping that produced the tile split on. The Albums grid, which groups
// by name alone, gives every tile a distinct name anyway, so including the
// artist there costs nothing and keeps one notion of tile identity instead of
// one per grid.
public readonly record struct AlbumTileKey(string Name, string? Artist);

// One album cover - in the Albums grid (grouped by Album name alone to match
// desktop's existing Albums sidebar logic, ordered alphabetically - see
// AlbumGridBuilder), and on Home's shelves (grouped by album artist and album,
// see HomeShelves).
// MostRecentlyAdded is the max DateAdded among an album's tracks.
// RepresentativeTrack is the song the album's cover comes from
// (AlbumCover.TrackOf) - its picture is what the tile shows.
public sealed class AlbumTileViewModel : DownloadIndicatorViewModel, AlbumArtLoader.IShowsAlbumArt
{
    public required string Name { get; init; }
    public string? Artist { get; init; }

    // A quiet line of its own under Artist, on a playlist's header: how many of
    // its songs this device cannot play. Null, and no line, on everything else.
    public string? Note { get; init; }

    // Only an album's own screen sets these (MobileMainViewModel
    // .BuildAlbumHeader): its name heads that screen with the year in
    // brackets, the way Now Playing's album line has it
    // (CurrentlyPlayingControlViewModel.AlbumLine) - and with nothing in
    // brackets when no song gives a year. A playlist's header, and every grid
    // tile, has no year and reads as its name.
    public string? Year { get; init; }
    public string Heading => string.IsNullOrWhiteSpace(Year) ? Name : $"{Name} ({Year})";

    // A name that runs past two lines at the phone header's full size, which
    // sets it a step smaller (AlbumTextTemplate).
    public bool HasLongHeading => Heading.Length > 36;

    // What a screen reader says for the tile.
    public string SpokenName => string.IsNullOrEmpty(Artist) ? Name : $"{Name}, {Artist}";

    // Settable rather than init-only, and only by ApplyBuilt below: a rebuild
    // reuses the tile already on screen instead of allocating a fresh one (see
    // AlbumTileMerge), so the three things a rebuild can actually change about
    // an album of a given name and artist have to be writable. Same trade
    // TrackRowViewModel.Track makes, for the same reason.
    // Null for the one header that stands for no album at all: a playlist's
    // (see MobileMainViewModel.CurrentPlaylistHeader), which shows Collage
    // instead.
    public required Track? RepresentativeTrack { get; set; }

    // A playlist header's cover: the same collage of its most played albums
    // its row in the picker shows (SidebarItem.PlaylistCover). Null on every
    // album, whose cover is AlbumArt.
    public AlbumCollage? Collage { get; init; }
    public DateTimeOffset MostRecentlyAdded { get; set; }

    // What identifies this tile among its grid's tiles - see AlbumTileKey.
    // Derived rather than stored so it cannot drift from the two fields it is
    // made of.
    public AlbumTileKey Key => new(Name, Artist);

    // The album this tile opens, as an album is picked (AlbumGroup) - the
    // same album on whichever screen the tile is drawn: an artist's grid
    // holding only their song from a compilation opens the compilation.
    // Null for a playlist's header.
    public string? AlbumGroupKey => RepresentativeTrack is { } track ? AlbumGroup.KeyOf(track) : null;

    // Every track this tile stands for - carried (as references; the Track
    // instances are the library's own) purely so IsUnavailable below can be
    // recomputed whenever the paired server comes or goes, without rebuilding
    // the grid and throwing away art that is already loaded.
    public required IReadOnlyList<Track> Tracks { get; set; }

    // The artist page an album's artist line goes to, on either head: its
    // artist, spelled as the songs spell it, when any of them is listed under
    // that name - both heads list artists by the songs' own Artist
    // (ArtistNames) - or else the one artist every song shares. Null where
    // there is no one page to land on: a compilation, or a playlist's header.
    public string? ArtistPage
    {
        get
        {
            if (RepresentativeTrack == null)
                return null;

            var names = ArtistNames.Of(Tracks);
            return names.FirstOrDefault(name => ArtistNames.Same(name, Artist))
                ?? (names.Count == 1 ? names[0] : null);
        }
    }

    // Takes on what a freshly built tile for the same album says, so the
    // instance the grid is bound to survives the rebuild with its art, its
    // expansion, its selection and above all its in-flight download intact -
    // an album download's own spinner lives here, and a download completing is
    // itself what triggers the rebuild that used to replace this tile
    // mid-flight. Name and Artist are not copied because they are the key the
    // reuse matched on.
    internal void ApplyBuilt(AlbumTileViewModel built)
    {
        if (!ReferenceEquals(RepresentativeTrack, built.RepresentativeTrack))
        {
            var previous = RepresentativeTrack;
            RepresentativeTrack = built.RepresentativeTrack;
            OnPropertyChanged(nameof(RepresentativeTrack));

            // The point of reuse is that the decoded bitmap survives; it only
            // stops being the right image when what AlbumArtLoader keys on
            // changed - see TrackRowViewModel.ArtSourceMatches.
            if (previous == null || built.RepresentativeTrack == null
                || !TrackRowViewModel.ArtSourceMatches(previous, built.RepresentativeTrack))
                ResetAlbumArt();
        }

        if (MostRecentlyAdded != built.MostRecentlyAdded)
        {
            MostRecentlyAdded = built.MostRecentlyAdded;
            OnPropertyChanged(nameof(MostRecentlyAdded));
        }

        Tracks = built.Tracks;
    }

    // Greyed-out state for the tile: true only when *none* of Tracks can be
    // played right now - see TrackAvailability.IsAlbumUnavailable for why one
    // downloaded track is enough to keep a mostly-not-downloaded album at full
    // strength. Set by TrackAvailability.Apply, both at build time and again
    // on every reachability change; false by default, so a tile never flashes
    // as unavailable before it is known to be.
    private bool _isUnavailable;
    public bool IsUnavailable
    {
        get => _isUnavailable;
        set { if (_isUnavailable != value) { _isUnavailable = value; OnPropertyChanged(); } }
    }

    // Desktop-only for now (multi-select + drag-to-playlist on the Albums
    // grid - see AlbumGridView/MainView.axaml.cs) - unused,
    // always false, on mobile, same as TrackRowViewModel.IsSelected is a
    // plain mutable property on a per-rebuild-fresh instance, not something
    // tracked separately by the view.
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    // Desktop-only - drives AlbumTileControl's expanded-state visual cue.
    // The actual expanded content (that album's tracks) lives on the
    // AlbumGridRowViewModel containing this tile, not here - see
    // AlbumGridView.ApplyExpansion.
    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); } }
    }

    // Desktop-only - where the arrow keys are in the Albums grid, while the
    // keyboard is what moves about it (AlbumGridView).
    private bool _hasKeyboardFocus;
    public bool HasKeyboardFocus
    {
        get => _hasKeyboardFocus;
        set { if (_hasKeyboardFocus != value) { _hasKeyboardFocus = value; OnPropertyChanged(); } }
    }

    // Same lazy-load-on-first-bind pattern as TrackRowViewModel.AlbumArt, kept
    // as a separate small copy rather than a shared base: the concurrency-safe
    // gate (Interlocked + one bool field) is only a few lines, and the two
    // types differ enough (a Track row vs. an album tile) that sharing state
    // through a common base would add more indirection than it would save.
    private ShownArt _albumArt;
    private int _artState; // 0=idle, 1=loading, 2=done
    private int _artCacheGeneration;
    // Bumped by ResetAlbumArt so a load already in flight for the previous
    // representative track can tell it has been superseded and drop its
    // result - same guard, and same reason, as TrackRowViewModel's.
    private int _artGeneration;

    public Bitmap? AlbumArt
    {
        get
        {
            // Same artwork-replaced-on-disk re-read as TrackRowViewModel's own
            // getter - see its comment for why this polls a generation counter
            // instead of subscribing to the loader.
            if (Volatile.Read(ref _artState) == 2 && Volatile.Read(ref _artCacheGeneration) != AlbumArtLoader.CacheGeneration)
                Interlocked.Exchange(ref _artState, 0);

            // Let go since it was last drawn (ShownArt): drawn again, it is
            // loaded again.
            if (Volatile.Read(ref _artState) == 2 && _albumArt.LetGo)
                Interlocked.Exchange(ref _artState, 0);

            if (Interlocked.CompareExchange(ref _artState, 1, 0) == 0)
                _ = LoadArtAsync();
            return _albumArt.Bitmap;
        }
        private set { _albumArt.Hold(value); OnPropertyChanged(); }
    }

    // Back to idle rather than straight to a reload, like the row's: nothing
    // may ever read AlbumArt on this tile again, and the getter is what
    // decides that.
    private void ResetAlbumArt()
    {
        Interlocked.Increment(ref _artGeneration);
        Interlocked.Exchange(ref _artState, 0);
        AlbumArt = null;
    }

    private async Task LoadArtAsync()
    {
        var generation = Volatile.Read(ref _artGeneration);
        var cacheGeneration = AlbumArtLoader.CacheGeneration;
        if (RepresentativeTrack is not { } track)
        {
            Interlocked.Exchange(ref _artState, 2);
            return;
        }

        var bmp = await AlbumArtLoader.Current.LoadAsync(track);
        if (Volatile.Read(ref _artGeneration) != generation)
            return;
        Volatile.Write(ref _artCacheGeneration, cacheGeneration);
        Interlocked.Exchange(ref _artState, 2);
        AlbumArt = bmp;
        AlbumArtLoader.Shown(this);
    }

    // As TrackRowViewModel's: told the cover was replaced, says so if it was
    // showing the old one.
    public void AlbumArtReplaced()
    {
        if (Volatile.Read(ref _artState) == 2 && Volatile.Read(ref _artCacheGeneration) != AlbumArtLoader.CacheGeneration)
            OnPropertyChanged(nameof(AlbumArt));
    }
}
