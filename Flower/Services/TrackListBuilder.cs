using System;
using System.Collections.Generic;
using System.Linq;
using Flower.Models;
using Flower.ViewModels;

namespace Flower.Services;

public static class TrackListBuilder
{
    // Builds a standalone row list with nothing to reuse. Callers on the hot
    // rebuild path (LibraryBrowserViewModel.RebuildRowsAsync) call Plan on a
    // background thread and TrackRowMerge.Apply on the UI thread instead, so
    // the rows already on screen survive the rebuild - see TrackRowMerge.
    public static List<TrackRowViewModel> Build(
        IEnumerable<Track> tracks,
        string? filterText,
        string sortColumn,
        bool sortAscending,
        Track? currentlyPlayingTrack = null,
        bool sortArtistAlbumsByYear = false,
        string? pairedServerFingerprint = null,
        bool pairedServerReachable = false)
    {
        var plan = Plan(tracks, filterText, sortColumn, sortAscending, currentlyPlayingTrack,
            sortArtistAlbumsByYear, pairedServerFingerprint, pairedServerReachable);

        return Rows(plan);
    }

    // The same, over a playlist's or the queue's entries, each row the entry
    // it shows.
    public static List<TrackRowViewModel> Build(
        IEnumerable<ListedTrack> listed,
        string? filterText,
        string sortColumn,
        bool sortAscending,
        Track? currentlyPlayingTrack = null,
        string? pairedServerFingerprint = null,
        bool pairedServerReachable = false)
    {
        var plan = Plan(listed, filterText, sortColumn, sortAscending, currentlyPlayingTrack,
            pairedServerFingerprint: pairedServerFingerprint, pairedServerReachable: pairedServerReachable);

        return Rows(plan);
    }

    private static List<TrackRowViewModel> Rows(List<TrackRowPlan> plan)
    {
        var rows = TrackRowMerge.Apply(null, plan, out _);
        for (var i = 0; i + 1 < rows.Count; i++)
            rows[i].IsBeforePlaying = rows[i + 1].IsCurrentlyPlaying;
        return rows;
    }

    public static List<TrackRowPlan> Plan(
        IEnumerable<Track> tracks,
        string? filterText,
        string sortColumn,
        bool sortAscending,
        Track? currentlyPlayingTrack = null,
        bool sortArtistAlbumsByYear = false,
        string? pairedServerFingerprint = null,
        bool pairedServerReachable = false) =>
        Plan(tracks.Select(t => new ListedTrack(t)), filterText, sortColumn, sortAscending, currentlyPlayingTrack,
            sortArtistAlbumsByYear, pairedServerFingerprint, pairedServerReachable);

    // The whole filter/sort/group pass, stopping just short of any view-model:
    // safe to run off the UI thread even while the rows it will be merged into
    // are live and bound, because it touches none of them.
    public static List<TrackRowPlan> Plan(
        IEnumerable<ListedTrack> tracks,
        string? filterText,
        string sortColumn,
        bool sortAscending,
        Track? currentlyPlayingTrack = null,
        bool sortArtistAlbumsByYear = false,
        string? pairedServerFingerprint = null,
        bool pairedServerReachable = false)
    {
        var filtered = Filter(tracks, filterText).ToList();
        var sorted   = Sort(filtered, sortColumn, sortAscending, sortArtistAlbumsByYear).ToList();

        return PlanRows(sorted, currentlyPlayingTrack, pairedServerFingerprint, pairedServerReachable);
    }

    private static IEnumerable<ListedTrack> Filter(IEnumerable<ListedTrack> tracks, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return tracks;
        return tracks.Where(t => Matches(t.Track, text));
    }

    // What every list of songs finds a song by - Songs, an album's, a
    // playlist, History: anything a row shows of it. Accent-insensitive as
    // well as case-insensitive - see SearchText for why the fold is written
    // out rather than left to the framework. Public for mobile's pull-down
    // filter, which asks it of an album's or an artist's or a playlist's
    // tracks rather than of a list of rows.
    public static bool Matches(Track t, string text) =>
        SearchText.Contains(t.Title,   text) ||
        SearchText.Contains(t.Artists, text) ||
        SearchText.Contains(t.Album,   text) ||
        SearchText.Contains(t.Genre,   text);

    // Sorts on each field's "sort as" value rather than the field itself - the
    // tag's own sort override when it has one, the displayed text otherwise
    // (see Track.SortAs, and Track Info's Options tab, where the overrides are
    // edited). This is the whole reason those tags exist: "The Beatles" filed
    // under B, "David Bowie" under Bowie. Only the sort key changes - every
    // list still *displays* Title/Artists/Album.
    //
    // Descending inverts the *primary* key only, via Order(..., asc); the
    // ThenBy chains after it always stay ascending. It used to be
    // `asc ? ordered : ordered.Reverse()`, and Enumerable.Reverse reverses ties
    // too - so sorting by Album descending also reversed disc/track order
    // within every album, listing each one back to front.
    private static IEnumerable<ListedTrack> Sort(IEnumerable<ListedTrack> tracks, string col, bool asc, bool sortArtistAlbumsByYear) =>
        SortBy(tracks, col, asc, sortArtistAlbumsByYear) ?? ByAlbum(tracks, asc);

    // Whether `columnId` names an order this knows - i.e. whether a column of
    // that id sorts on itself or silently falls back to album order. Asked by
    // the tests, which hold every offered column to it; a null arm here rather
    // than a second list of ids is what keeps the two answers the same one.
    public static bool CanSortBy(string columnId) =>
        SortBy([], columnId, true, false) is not null;

    private static IEnumerable<ListedTrack>? SortBy(IEnumerable<ListedTrack> tracks, string col, bool asc, bool sortArtistAlbumsByYear) =>
        col == "PlaylistOrder" ? tracks : TrackColumns.Find(col)?.Sort(tracks, asc, sortArtistAlbumsByYear);

    // What an unrecognised sort column falls back to, and what "TrackNumber"
    // and "Album" both mean in full: album, its artist, then disc and track.
    internal static IEnumerable<ListedTrack> ByAlbum(IEnumerable<ListedTrack> tracks, bool asc) =>
        Order(tracks, t => SortKey(t.AlbumSortValue), asc).ThenAlbumOrder();

    // Below an album's name: its artist, so two albums of one name are listed
    // one after the other rather than interleaved, then disc and track.
    internal static IOrderedEnumerable<ListedTrack> ThenAlbumOrder(this IOrderedEnumerable<ListedTrack> tracks) =>
        tracks.Then(AlbumGroup.ArtistOf).Then(t => t.DiscNumber).Then(t => t.TrackNumber);

    // Every order is of songs, and each row keeps its entry through it.
    internal static IOrderedEnumerable<ListedTrack> Order<TKey>(IEnumerable<ListedTrack> tracks, Func<Track, TKey> keySelector, bool ascending) =>
        ascending ? tracks.OrderBy(t => keySelector(t.Track)) : tracks.OrderByDescending(t => keySelector(t.Track));

    internal static IOrderedEnumerable<ListedTrack> Then<TKey>(this IOrderedEnumerable<ListedTrack> tracks, Func<Track, TKey> keySelector) =>
        tracks.ThenBy(t => keySelector(t.Track));

    // Each artist's albums are ordered alphabetically by default; with the
    // option on, by year instead - falling back to alphabetical for albums
    // that share a year. Either way, disc/track number order still applies
    // within an album, and only the artist name flips on a descending sort.
    internal static IOrderedEnumerable<ListedTrack> SortByArtist(IEnumerable<ListedTrack> tracks, bool asc, bool sortAlbumsByYear) =>
        sortAlbumsByYear
            ? Order(tracks, t => SortKey(t.ArtistsSortValue), asc).Then(t => SortKey(t.Year)).Then(t => SortKey(t.AlbumSortValue)).ThenAlbumOrder()
            : Order(tracks, t => SortKey(t.ArtistsSortValue), asc).Then(t => SortKey(t.AlbumSortValue)).ThenAlbumOrder();

    // Strips everything but letters/digits before comparing, so punctuation,
    // symbols, and spacing differences (leading quotes/brackets, "&" vs
    // "and", double vs. no space, etc.) don't affect sort order.
    //
    // Hand-rolled rather than the obvious LINQ one-liner
    // (new string(s.Where(char.IsLetterOrDigit).ToArray())): this is a sort
    // key selector, so it runs O(n log n) times over the whole library on every
    // filter, sort and view change, and that version allocated an enumerator,
    // a growing intermediate char[] and the result string on every single call.
    // This counts first, then fills exactly once - and returns the input
    // untouched when there was nothing to strip, which allocates nothing at
    // all. See docs/ARCHITECTURE-REVIEW.md Tier 1.5.
    internal static string SortKey(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return "";

        var kept = 0;
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c))
                kept++;
        }

        if (kept == s.Length)
            return s;
        if (kept == 0)
            return "";

        return string.Create(kept, s, static (span, source) =>
        {
            var i = 0;
            foreach (var c in source)
            {
                if (char.IsLetterOrDigit(c))
                    span[i++] = c;
            }
        });
    }

    // Groups runs of consecutive tracks that share an album so the row list can
    // render a single spanning album-art cell for the whole run, no matter what
    // produced the adjacency (an explicit album sort, or another sort/column
    // whose secondary keys happen to keep an album's tracks together).
    private static List<TrackRowPlan> PlanRows(
        List<ListedTrack> listed,
        Track? currentlyPlaying,
        string? pairedServerFingerprint,
        bool pairedServerReachable)
    {
        var result = new List<TrackRowPlan>(listed.Count);
        var tracks = new List<Track>(listed.Count);
        foreach (var row in listed)
            tracks.Add(row.Track);

        int i = 0;
        while (i < tracks.Count)
        {
            // A song with no album is a run of its own, drawn with its own
            // cover: having no album in common is not sharing one.
            int j = i + 1;
            while (j < tracks.Count && AlbumGroup.IsSameAlbum(tracks[i], tracks[j]))
                j++;
            int groupSize = j - i;

            // One answer for the whole run, since the art cell it greys out
            // belongs to the run rather than to any one row - an album whose
            // first track happens to be an unreachable placeholder is still
            // fully listenable if any of the rows below it is not. See
            // TrackAvailability.IsAlbumUnavailable, the same rule the album
            // grids' tiles use.
            // (Spelled out rather than calling TrackAvailability.IsAlbumUnavailable
            // over a slice - this runs on every keystroke across the whole
            // library, and a per-group GetRange copy is exactly the kind of
            // allocation Tier 1.5 spent its effort removing. IsPlayable, the
            // rule itself, is still the shared one.)
            var groupUnavailable = true;
            for (int k = i; k < j && groupUnavailable; k++)
                groupUnavailable = !TrackAvailability.IsPlayable(tracks[k], pairedServerFingerprint, pairedServerReachable);

            // The run's cover, as an album's is: its first song with a
            // picture of its own. Null when that is the first row's own, or
            // when no song in the run has one.
            Track? runCover = null;
            if (!AlbumCover.HasOwn(tracks[i]))
            {
                for (int k = i + 1; k < j && runCover == null; k++)
                {
                    if (AlbumCover.HasOwn(tracks[k]))
                        runCover = tracks[k];
                }
            }

            for (int k = i; k < j; k++)
            {
                result.Add(new TrackRowPlan(
                    Track: tracks[k],
                    EntryId: listed[k].EntryId,
                    IsFirstInAlbumGroup: k == i,
                    AlbumGroupSize: groupSize,
                    // Compared by Track.Id, not by Path. Path is not an
                    // identity: it is null for every not-yet-downloaded
                    // placeholder, so `a.Path == b.Path` made all of them equal
                    // to each other and - with nothing playing at all - equal to
                    // "currently playing" too, putting the play indicator on
                    // every placeholder row at once. Id also survives the
                    // transient stream-URL copy a streamed placeholder plays as
                    // (Track.Clone keeps it - see
                    // PlaylistControlViewModel.ResolveForPlaybackAsync), which a
                    // path comparison never matched at all.
                    IsCurrentlyPlaying: currentlyPlaying != null && tracks[k].Id == currentlyPlaying.Id,
                    // See TrackAvailability.IsAvailable - computed here so a
                    // freshly-built row is correct from the moment it exists,
                    // rather than starting from a default and waiting for a
                    // separate post-build pass to catch up.
                    IsAvailable: TrackAvailability.IsAvailable(tracks[k], pairedServerFingerprint, pairedServerReachable),
                    IsAlbumGroupUnavailable: groupUnavailable,
                    RunCover: k == i ? runCover : null));
            }
            i = j;
        }

        return result;
    }
}
