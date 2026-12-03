using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Flower.Importer;
using Flower.Tests.TestSupport;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.MusicLibrary.Import;

// Importer had zero coverage (ARCHITECTURE-REVIEW.md §5.3). Fixtures are real
// files on disk read through real TagLib#, not a mocked tag layer - the whole
// point of this class is the file-system walk plus the tag mapping, and both
// are only meaningful against the actual library.
//
// Synthetic WAVs exercise the writable tag layer; committed decoding fixtures
// cover other formats without requiring a platform-specific encoder.
//
// Import() with an empty/unresolvable path set scans nothing at all (it used to
// fall back to the platform music folder, which both walked the developer's real
// ~/Music from a test and made removing the last library folder impossible in
// the app) - see ImportsNothingWhenNoFoldersAreConfigured below.
public class ImporterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("flower-importer-tests").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a locked file must not fail the test.
        }
    }

    private static Importer.Importer NewImporter() => new(NullLogger<Importer.Importer>.Instance);

    private string Dir(params string[] segments)
    {
        var path = Path.Combine(new[] { _root }.Concat(segments).ToArray());
        Directory.CreateDirectory(path);
        return path;
    }

    // A one-second silent WAV, optionally tagged. Named rather than positional
    // because most tests only care about one or two of the tag fields.
    private static string Audio(string directory, string fileName, Action<TagLib.File>? tag = null)
    {
        var path = SyntheticWav.CreateFile(directory, fileName, TimeSpan.FromSeconds(1), SyntheticWav.Marker(1));
        if (tag == null)
            return path;

        using var file = TagLib.File.Create(path);
        tag(file);
        file.Save();
        return path;
    }

    // TagLib answers Properties.BitsPerSample only for a codec it models as
    // lossless, and its MPEG-4 sample entry is not one - so every ALAC file in a
    // library imported with a bit depth of 0, and Track Info's Technical tab
    // showed "-" for a format that has a genuine answer. See
    // Importer.BitsPerSampleOf.
    //
    // The two halves are one test on purpose: the fix reads
    // IsoAudioSampleEntry.AudioSampleSize, and *every* MPEG-4 audio entry has
    // that field - AAC's included, where it is the legacy QuickTime samplesize
    // and reads a flat 16 no matter what the encoder did. Asserting the ALAC
    // value alone would pass just as happily for a version that trusted the
    // field unconditionally and stamped a fabricated "16-bit" on every lossy
    // track in the library. The contrast is the actual claim.
    [Fact]
    public void Import_reads_the_bit_depth_of_an_ALAC_file_but_not_of_a_lossy_one()
    {
        var folder = Dir("mpeg4");
        var alac = Path.Combine(folder, "lossless.m4a");
        var aac = Path.Combine(folder, "lossy.m4a");
        File.WriteAllBytes(alac, Flower.Tests.Decoding.Scenarios.Fixture.Alac.Bytes());
        File.WriteAllBytes(aac, Flower.Tests.Decoding.Scenarios.Fixture.Aac.Bytes());

        var tracks = NewImporter().Import([Path.Combine(_root, "mpeg4")]);

        var lossless = tracks.Single(t => t.Path == alac);
        var lossy = tracks.Single(t => t.Path == aac);

        Assert.Equal(16, lossless.BitsPerSample);
        Assert.Equal(0, lossy.BitsPerSample);
    }

    // .alac is the same MP4 as .m4a under another name. Flower accepts it
    // everywhere, and TagLib picks its parser from the name and knows no
    // .alac, so such a song was taken in and then never appeared (UF-52).
    [Fact]
    public void An_alac_named_file_is_read_and_takes_tag_edits()
    {
        var path = Path.Combine(Dir("alac"), "song.alac");
        File.WriteAllBytes(path, Flower.Tests.Decoding.Scenarios.Fixture.Alac.Bytes());

        Flower.Services.TrackTags.WriteToFile(path, new Flower.Services.TrackTagsDto(Title: "Edited"), Flower.Services.TrackTagFieldSet.Title);
        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Equal("Edited", track.Title);
        Assert.Equal(16, track.BitsPerSample);
    }

    // The empty case has to stay empty rather than guessing a default music
    // folder: unchecking Settings > Library's iTunes integration works by
    // dropping Music.app's media folder from the configured list, and on a
    // default Mac that folder lives under ~/Music - so a fallback here would
    // re-scan exactly the tracks that were just removed. Both spellings of
    // "nothing configured" (no list at all, and a list of paths that don't
    // exist) go down the same branch. Skipped on iOS, where the sandboxed
    // Documents directory is scanned unconditionally instead - see Import.
    [Fact]
    public void ImportsNothingWhenNoFoldersAreConfigured()
    {
        Assert.SkipWhen(OperatingSystem.IsIOS(), "iOS always scans its sandboxed Documents directory, even with no configured folders.");
        Audio(_root, "ignored.wav");

        Assert.Empty(NewImporter().Import([]));
        Assert.Empty(NewImporter().Import(null));
        Assert.Empty(NewImporter().Import([Path.Combine(_root, "does-not-exist")]));
    }

    [Fact]
    public void Import_walks_subdirectories_recursively()
    {
        Audio(_root, "top.wav");
        Audio(Dir("artist"), "one.wav");
        Audio(Dir("artist", "album"), "two.wav");

        var tracks = NewImporter().Import([_root]);

        Assert.Equal(
            ["one.wav", "top.wav", "two.wav"],
            tracks.Select(t => Path.GetFileName(t.Path)).OrderBy(n => n, StringComparer.Ordinal));
    }

    // What the status bar counts down: every file the scan will read, found
    // up front, then one more done after each. A file under two configured
    // folders is one song to read, and one that will not read is still one
    // dealt with - or the count would stop short of its total.
    [Fact]
    public void Import_reports_each_song_read_of_all_it_found()
    {
        var album = Dir("artist", "album");
        Audio(_root, "top.wav");
        Audio(album, "one.wav");
        File.WriteAllText(Path.Combine(album, "broken.mp3"), "not audio");
        var progress = new RecordingProgress<SongProgress>();

        var tracks = NewImporter().Import([_root, album], progress);

        Assert.Equal(2, tracks.Count);
        Assert.Equal(
            [new(0, 3), new(1, 3), new(2, 3), new(3, 3)],
            progress.Reports);
    }

    [Fact]
    public void Import_keeps_only_supported_audio_extensions()
    {
        Audio(_root, "keep.wav");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "not audio");
        File.WriteAllText(Path.Combine(_root, "cover.jpg"), "not audio");
        File.WriteAllText(Path.Combine(_root, "song.wma"), "unsupported format");

        var tracks = NewImporter().Import([_root]);

        Assert.Equal(["keep.wav"], tracks.Select(t => Path.GetFileName(t.Path)));
    }

    [Fact]
    public void Import_matches_extensions_case_insensitively()
    {
        Audio(_root, "shouty.WAV");

        var tracks = NewImporter().Import([_root]);

        Assert.Equal(["shouty.WAV"], tracks.Select(t => Path.GetFileName(t.Path)));
    }

    [Fact]
    public void Import_does_not_duplicate_a_file_reachable_from_two_configured_paths()
    {
        var nested = Dir("nested");
        Audio(nested, "shared.wav");

        // The nested path is inside the root path, so a naive walk would see
        // shared.wav twice.
        var tracks = NewImporter().Import([_root, nested]);

        Assert.Single(tracks);
    }

    [Fact]
    public void Import_ignores_blank_duplicate_and_nonexistent_configured_paths()
    {
        Audio(_root, "only.wav");
        var missing = Path.Combine(_root, "does-not-exist");

        var tracks = NewImporter().Import([_root, "  ", "", _root, missing]);

        Assert.Single(tracks);
    }

    [Fact]
    public void Import_skips_an_unreadable_file_and_keeps_the_rest()
    {
        Audio(_root, "good.wav");
        // A supported extension over bytes TagLib cannot parse - the routine
        // DRM'd/corrupt/truncated file in a real library.
        File.WriteAllBytes(Path.Combine(_root, "corrupt.mp3"), new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 });

        var tracks = NewImporter().Import([_root]);

        Assert.Equal(["good.wav"], tracks.Select(t => Path.GetFileName(t.Path)));
    }

    [Fact]
    public void Import_maps_tag_fields_onto_the_track()
    {
        Audio(_root, "tagged.wav", f =>
        {
            f.Tag.Title = "Title";
            f.Tag.Album = "Album";
            f.Tag.Performers = ["First Artist", "Second Artist"];
            f.Tag.AlbumArtists = ["Album Artist"];
            f.Tag.Composers = ["Composer One", "Composer Two"];
            f.Tag.Genres = ["Jazz", "Fusion"];
            f.Tag.Year = 1975;
            f.Tag.Track = 3;
            f.Tag.TrackCount = 12;
            f.Tag.Disc = 1;
            f.Tag.DiscCount = 2;
            f.Tag.Comment = "Comment";
            f.Tag.BeatsPerMinute = 120;
        });

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Equal("Title", track.Title);
        Assert.Equal("Album", track.Album);
        // Multi-valued tag fields are flattened to one comma-separated string.
        Assert.Equal("First Artist, Second Artist", track.Artists);
        Assert.Equal("Album Artist", track.AlbumArtists);
        Assert.Equal("Composer One, Composer Two", track.Composers);
        // Genre takes the first only, unlike the fields above.
        Assert.Equal("Jazz", track.Genre);
        Assert.Equal("1975", track.Year);
        Assert.Equal(3u, track.TrackNumber);
        Assert.Equal(12u, track.TrackCount);
        Assert.Equal(1u, track.DiscNumber);
        Assert.Equal(2u, track.DiscCount);
        Assert.Equal("Comment", track.Comment);
        Assert.Equal(120u, track.BeatsPerMinute);
        Assert.Equal(Path.Combine(_root, "tagged.wav"), track.Path);
    }

    [Fact]
    public void Import_maps_a_missing_year_to_null_rather_than_zero()
    {
        Audio(_root, "undated.wav");

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Null(track.Year);
    }

    [Fact]
    public void Import_reads_audio_properties_off_the_file_itself()
    {
        Audio(_root, "props.wav");

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Equal(TimeSpan.FromSeconds(1), track.Duration);
        Assert.Equal((int)Flower.Audio.PcmFormat.Default.SampleRate, track.SampleRate);
        Assert.Equal((int)Flower.Audio.GaplessFormat.Channels, track.Channels);
        Assert.False(string.IsNullOrEmpty(track.Codec));
    }

    // What a smart playlist's Has Artwork and Artwork Size read (see
    // Track.ArtWidth): the file's own picture first, a cover file beside it
    // otherwise - the order the app draws them in - and nothing for neither.
    [Fact]
    public void Import_measures_the_embedded_picture_ahead_of_a_cover_file_beside_it()
    {
        var album = Dir("album");
        File.WriteAllBytes(Path.Combine(album, "cover.png"), SyntheticPng.Build(300, 300));
        Audio(album, "embedded.wav", f => f.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(SyntheticPng.Build(600, 500)))]);
        Audio(album, "bare.wav");
        Audio(Dir("no art"), "nothing.wav");

        var tracks = NewImporter().Import([_root]).ToDictionary(t => Path.GetFileName(t.Path!));

        Assert.Equal((600, 500), (tracks["embedded.wav"].ArtWidth, tracks["embedded.wav"].ArtHeight));
        Assert.Equal((300, 300), (tracks["bare.wav"].ArtWidth, tracks["bare.wav"].ArtHeight));
        Assert.Equal((0, 0), (tracks["nothing.wav"].ArtWidth, tracks["nothing.wav"].ArtHeight));
    }

    // The formats a scan takes beyond the original five each have a tag layer
    // of their own in TagLib# - Xiph comments in Ogg Vorbis and Opus, ID3v2 in
    // an AIFF chunk or at the end of a DSF, APEv2 on Monkey's Audio - so taking
    // the extension is only half of supporting one. These are the device
    // checks' committed fixtures, the same bytes the decoder is held to there,
    // tagged here and read back. A DSF reports its own one-bit rate, DSD64's
    // 2.8224MHz, not the PCM rate it is decoded to.
    [Theory]
    [InlineData("aiff", 48000)]
    [InlineData("ape", 48000)]
    [InlineData("ogg", 48000)]
    [InlineData("opus", 48000)]
    [InlineData("dsf", 2822400)]
    public void Import_reads_tags_and_properties_of_each_added_format(string extension, int sampleRate)
    {
        var fixture = Flower.Tests.Decoding.Scenarios.Fixture.All.Single(f => f.Extension == extension);
        var path = Path.Combine(_root, "song." + extension);
        File.WriteAllBytes(path, fixture.Bytes());
        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Title = "Sine";
            file.Tag.Performers = ["Tone Generator"];
            file.Save();
        }

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Equal("Sine", track.Title);
        Assert.Equal("Tone Generator", track.Artists);
        Assert.Equal(2, Math.Round(track.Duration.TotalSeconds));
        Assert.Equal(sampleRate, track.SampleRate);
        Assert.Equal(2, track.Channels);
        Assert.False(string.IsNullOrEmpty(track.Codec));
    }

    // ID3v2.3 has no separator for several names in one field, and TagLib
    // splits its name frames on every "/" - so "Akio / Okihide" came out as
    // "Akio ,  Okihide", and the band "yes/and" as "yes, and". Each name must
    // come back as the file has it, whichever version wrote it. See
    // Importer.SlashSeparated.
    [Theory]
    [InlineData((byte)3)]
    [InlineData((byte)4)]
    public void Import_reads_a_name_with_a_slash_in_it_as_written(byte version)
    {
        Audio(_root, $"slash-v{version}.wav", f =>
        {
            var id3v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, create: true);
            id3v2.Version = version;
            void Frame(string id, string text) =>
                TagLib.Id3v2.TextInformationFrame.Get(id3v2, TagLib.ByteVector.FromString(id, TagLib.StringType.Latin1), true)
                    .Text = [text];
            Frame("TIT2", "Song");
            Frame("TPE1", "Akio / Okihide");
            Frame("TPE2", "SAINT PEPSI // LUXURY ELITE");
            Frame("TCOM", "yes/and");
            Frame("TSOP", "Akio / Okihide");
            Frame("TPE3", "A / B");
            Frame("TPE4", "C/D");
        });

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Equal("Akio / Okihide", track.Artists);
        Assert.Equal("SAINT PEPSI // LUXURY ELITE", track.AlbumArtists);
        Assert.Equal("yes/and", track.Composers);
        Assert.Equal("Akio / Okihide", track.ArtistsSort);
        Assert.Equal("A / B", track.Conductor);
        Assert.Equal("C/D", track.RemixedBy);
    }

    // Names a tag really does hold as several values still read as a list.
    [Fact]
    public void Import_still_joins_several_artists_a_v24_tag_lists()
    {
        Audio(_root, "duet.wav", f =>
        {
            var id3v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, create: true);
            id3v2.Version = 4;
            id3v2.Title = "Duet";
            id3v2.Performers = ["Deerhoof", "Half Waif"];
        });

        Assert.Equal("Deerhoof, Half Waif", Assert.Single(NewImporter().Import([_root])).Artists);
    }

    [Fact]
    public void Import_reads_the_compilation_flag_from_the_id3v2_tag()
    {
        Audio(_root, "various.wav", f =>
        {
            var id3v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, create: true);
            id3v2.IsCompilation = true;
        });

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.True(track.IsCompilation);
    }

    [Fact]
    public void Import_leaves_the_compilation_flag_false_when_no_tag_sets_it()
    {
        Audio(_root, "single-artist.wav", f => f.Tag.Album = "Album");

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.False(track.IsCompilation);
    }

    // The half of CompilationFlag that Track Info's Options tab uses. Read and
    // write live together precisely so this round trip holds - a write that
    // covered a different set of tag formats than the read would show up as a
    // tick that saves and then vanishes on the next rescan.
    [Fact]
    public void The_compilation_flag_survives_a_write_and_a_rescan()
    {
        var path = Audio(_root, "written.wav", f => f.Tag.Album = "Album");

        using (var file = TagLib.File.Create(path))
        {
            Assert.True(Flower.Importer.CompilationFlag.Write(file, true));
            file.Save();
        }

        Assert.True(Assert.Single(NewImporter().Import([_root])).IsCompilation);

        using (var file = TagLib.File.Create(path))
        {
            Flower.Importer.CompilationFlag.Write(file, false);
            file.Save();
        }

        Assert.False(Assert.Single(NewImporter().Import([_root])).IsCompilation);
    }

    // The other three sort tags, alongside AlbumSort which the importer already
    // read - they are what TrackListBuilder actually sorts on, so an unread one
    // is an override that silently does nothing.
    [Fact]
    public void Import_reads_the_sort_tags()
    {
        Audio(_root, "sorted.wav", f =>
        {
            f.Tag.Title = "The Sound";
            f.Tag.TitleSort = "Sound, The";
            f.Tag.Performers = ["The Beatles"];
            f.Tag.PerformersSort = ["Beatles, The"];
            f.Tag.Composers = ["Ludwig van Beethoven"];
            f.Tag.ComposersSort = ["Beethoven, Ludwig van"];
        });

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Equal("Sound, The", track.TitleSort);
        Assert.Equal("Beatles, The", track.ArtistsSort);
        Assert.Equal("Beethoven, Ludwig van", track.ComposersSort);
    }

    // An absent sort tag has to stay null rather than becoming "" - see
    // Track.SortAs, where an empty override would sort the track above
    // everything else instead of under its own name.
    [Fact]
    public void An_absent_sort_tag_stays_null_rather_than_empty()
    {
        Audio(_root, "unsorted.wav", f => f.Tag.Performers = ["Björk"]);

        var track = Assert.Single(NewImporter().Import([_root]));

        Assert.Null(track.ArtistsSort);
        Assert.Null(track.ComposersSort);
    }
}
