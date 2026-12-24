using System;
using System.Collections.Generic;
using System.Linq;

using Flower.Models;
using Flower.Services;

namespace Flower.ViewModels;

// An album with its songs, as AlbumDetails draws one: the album opened under a
// row of covers (AlbumGridRowViewModel) and an album on the Artists page
// (ArtistAlbumSectionViewModel).
public abstract class AlbumCardViewModel : AlbumTracksViewModel
{
    // Fewer songs than this read better down one column, whatever the width.
    private const int FewestSongsToSplit = 7;

    public abstract AlbumTileViewModel? ShownAlbum { get; }

    // Whether the artist's name goes to their page.
    public abstract bool LinksArtist { get; }

    // " · 2013 · 13 songs · 36m", after the artist; without the first dot
    // where there is no artist to follow.
    public string Details
    {
        get
        {
            var tracks = ExpandedTracks;
            if (tracks.Count == 0)
                return "";
            var parts = new[]
            {
                BrowseSort.YearOf(tracks),
                tracks.Count == 1 ? "1 song" : $"{tracks.Count} songs",
                Length(TimeSpan.FromTicks(tracks.Sum(t => t.Duration.Ticks))),
            };
            var details = string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
            return string.IsNullOrEmpty(ShownAlbum?.Artist) ? details : " · " + details;
        }
    }

    // A compilation, or an album with a song by somebody its artist line does
    // not mention.
    public override bool NamesArtists
    {
        get
        {
            var artists = ArtistNames.Of(ExpandedTracks);
            return artists.Count > 1
                && artists.Any(a => ShownAlbum?.Artist is not { Length: > 0 } album
                    || !a.Contains(album, StringComparison.OrdinalIgnoreCase));
        }
    }

    // Not with an artist on each row, which needs the width, nor with disc
    // headers, which a column break would part from their songs.
    public override bool CanSplit =>
        TrackRows.Count >= FewestSongsToSplit && !NamesArtists && TrackRows.All(r => r.DiscHeader == null);

    protected override void OnAlbumChanged()
    {
        OnPropertyChanged(nameof(Details));
        OnPropertyChanged(nameof(NamesArtists));
        OnPropertyChanged(nameof(CanSplit));
    }

    private static string? Length(TimeSpan total) =>
        total.TotalHours >= 1 ? $"{(int)total.TotalHours}h {total.Minutes}m"
        : total.TotalMinutes >= 1 ? $"{(int)total.TotalMinutes}m"
        : total.TotalSeconds >= 1 ? $"{(int)total.TotalSeconds}s"
        : null;
}
