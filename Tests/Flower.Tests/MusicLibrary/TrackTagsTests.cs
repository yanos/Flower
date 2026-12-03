using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;

namespace Flower.Tests.MusicLibrary;

// A song's tags as one value (TrackTags), and the rule for whose tags a song
// ends up with when a device and its server each have some (Track.TagsEditedAt,
// Library.MergeSyncedTracks): the newest edit wins, and "never edited" is older
// than any edit.
public sealed class TrackTagsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("flower-tags").FullName;

    public void Dispose() => TempDirectory.DeleteWhenReleased(_root);

    private static readonly TrackTagsDto Everything = new(
        Title: "Title", Artists: "One, Two", Album: "Album", AlbumArtists: "Album Artist",
        TrackNumber: 3, TrackCount: 12, DiscNumber: 1, DiscCount: 2,
        Year: "1997", Genre: "Genre", BeatsPerMinute: 120, InitialKey: "Am", Grouping: "Grouping",
        Composers: "Composer", Conductor: "Conductor", RemixedBy: "Remixer",
        Subtitle: "Subtitle", Description: "Description", Comment: "Comment", Publisher: "Publisher",
        Copyright: "Copyright", Isrc: "USRC17607839", Lyrics: "La la la",
        TitleSort: "Title, The", ArtistsSort: "One", AlbumSort: "Album, The", ComposersSort: "Composer, A",
        IsCompilation: true);

    // What is written is what a scan reads back - which is the whole reason
    // an edit is written into the file before the library is told of it.
    [Fact]
    public void Tags_written_into_a_file_are_the_tags_a_scan_reads_back()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");

        TrackTags.WriteToFile(path, Everything);

        var scanned = new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance).ImportFile(path)!;
        Assert.Equal(Everything, TrackTags.Of(scanned));
    }

    // UF-45: a year typed as a date was written as none, erasing the file's.
    [Fact]
    public void A_year_that_is_not_a_number_leaves_the_files_year_alone()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");
        TrackTags.WriteToFile(path, Everything);

        TrackTags.WriteToFile(path, Everything with { Year = "1999-05-01" }, TrackTagFieldSet.Year);

        var scanned = new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance).ImportFile(path)!;
        Assert.Equal("1997", scanned.Year);
    }

    [Fact]
    public void Tags_applied_to_a_track_are_the_tags_it_reports()
    {
        var track = new Track { Title = "Before", Comment = "old" };

        TrackTags.ApplyTo(track, Everything);

        Assert.Equal(Everything, TrackTags.Of(track));
    }

    // A blank and an absent tag are the same tag: a file read back says "",
    // a track that never had one says null, and they are not an edit apart.
    [Fact]
    public void Blank_and_absent_are_the_same_tags()
    {
        Assert.Equal(TrackTags.Of(new Track { Title = "A", Artists = "" }), TrackTags.Of(new Track { Title = " A ", Artists = null }));
    }

    // Every field, because each is its own line in three lists that have to
    // agree: what is compared, what is applied to a song and what is written.
    [Fact]
    public void Writing_one_field_changes_that_field_and_no_other()
    {
        var other = new TrackTagsDto(
            Title: "Title 2", Artists: "Three", Album: "Album 2", AlbumArtists: "Album Artist 2",
            TrackNumber: 4, TrackCount: 13, DiscNumber: 2, DiscCount: 3,
            Year: "2001", Genre: "Genre 2", BeatsPerMinute: 121, InitialKey: "Bm", Grouping: "Grouping 2",
            Composers: "Composer 2", Conductor: "Conductor 2", RemixedBy: "Remixer 2",
            Subtitle: "Subtitle 2", Description: "Description 2", Comment: "Comment 2", Publisher: "Publisher 2",
            Copyright: "Copyright 2", Isrc: "USRC17607840", Lyrics: "Na na na",
            TitleSort: "Title Sort 2", ArtistsSort: "Artist Sort 2", AlbumSort: "Album Sort 2", ComposersSort: "Composer Sort 2",
            IsCompilation: !Everything.IsCompilation);
        var importer = new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance);

        foreach (var field in Enum.GetValues<TrackTagFieldSet>().Where(f => f is not (TrackTagFieldSet.None or TrackTagFieldSet.All)))
        {
            var path = TaggedAudioFile.Create(_root, $"{field}.wav", "Before");
            TrackTags.WriteToFile(path, Everything);

            TrackTags.WriteToFile(path, other, field);

            var read = TrackTags.Of(importer.ImportFile(path)!);
            Assert.Equal(field, TrackTags.Differences(Everything, read));
            var song = new Track();
            TrackTags.ApplyTo(song, Everything);
            TrackTags.ApplyTo(song, other, field);
            Assert.Equal(read, TrackTags.Of(song));
        }
    }

    // A comma is as likely part of a name as between two.
    [Fact]
    public void A_name_with_a_comma_is_written_as_the_one_name_it_is()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");

        TrackTags.WriteToFile(path, new TrackTagsDto(
            Artists: "Earth, Wind & Fire", AlbumArtists: "Tyler, The Creator", Composers: "Writer, A.",
            ArtistsSort: "Beatles, The", ComposersSort: "Bach, J. S."));

        using var file = TagLib.File.Create(path);
        Assert.Equal(["Earth, Wind & Fire"], file.Tag.Performers);
        Assert.Equal(["Tyler, The Creator"], file.Tag.AlbumArtists);
        Assert.Equal(["Writer, A."], file.Tag.Composers);
        Assert.Equal(["Beatles, The"], file.Tag.PerformersSort);
        Assert.Equal(["Bach, J. S."], file.Tag.ComposersSort);
    }

    // UF-37: a v2.3 tag joins several names with "/", so a name split at its
    // comma came back as "Tyler/The Creator".
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void A_name_with_a_comma_reads_back_from_an_mp3_as_it_was_typed(byte version)
    {
        var path = SyntheticMp3.Create(_root, "song.mp3", "Before", TimeSpan.FromSeconds(1));
        using (var file = TagLib.File.Create(path))
        {
            ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, create: true)).Version = version;
            file.Tag.Performers = ["Before"];
            file.Save();
        }

        TrackTags.WriteToFile(path, new TrackTagsDto(
            Artists: "Tyler, The Creator", AlbumArtists: "Earth, Wind & Fire", Composers: "Writer, A.",
            ArtistsSort: "Beatles, The"));

        var track = new Flower.Importer.Importer(NullLogger<Flower.Importer.Importer>.Instance).ImportFile(path)!;
        Assert.Equal("Tyler, The Creator", track.Artists);
        Assert.Equal("Earth, Wind & Fire", track.AlbumArtists);
        Assert.Equal("Writer, A.", track.Composers);
        Assert.Equal("Beatles, The", track.ArtistsSort);
        using (var file = TagLib.File.Create(path))
            Assert.Equal(version, ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2)).Version);
    }

    [Fact]
    public void Several_names_in_a_file_stay_several_until_the_text_shown_for_them_changes()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");
        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Performers = ["One", "Two"];
            file.Save();
        }

        TrackTags.WriteToFile(path, new TrackTagsDto(Artists: "One, Two"), TrackTagFieldSet.Artists);
        using (var file = TagLib.File.Create(path))
            Assert.Equal(["One", "Two"], file.Tag.Performers);

        TrackTags.WriteToFile(path, new TrackTagsDto(Artists: "One, Three"), TrackTagFieldSet.Artists);
        using (var file = TagLib.File.Create(path))
            Assert.Equal(["One, Three"], file.Tag.Performers);
    }

    // ── A server taking edits ────────────────────────────────────────────

    [Fact]
    public void A_server_writes_an_edit_into_its_file_and_dates_it()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");
        var track = new Track { Title = "Before", Path = path, PlayCount = 5 };
        var library = new Library([track]);
        var at = DateTimeOffset.UtcNow;

        var response = TrackTags.ApplyEdits(
            library, [new TrackTagEditDto(track.Id.ToKey(), at, Everything, TrackTagFieldSet.All)], NullLogger.Instance);

        Assert.Equal(1, response.Applied);
        Assert.Empty(response.NotWritten);
        Assert.Equal("Title", track.Title);
        Assert.Equal(at, track.TagsEditedAt);
        Assert.Equal(5, track.PlayCount);
        using var file = TagLib.File.Create(path);
        Assert.Equal("Title", file.Tag.Title);
    }

    [Fact]
    public void An_edit_older_than_one_the_server_already_has_is_dropped()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Newer");
        var newer = DateTimeOffset.UtcNow;
        var track = new Track { Title = "Newer", Path = path, TagEdits = TagEdits.Of(TrackTagFieldSet.All, newer) };
        var library = new Library([track]);

        var response = TrackTags.ApplyEdits(
            library, [new TrackTagEditDto(track.Id.ToKey(), newer.AddMinutes(-5), Everything, TrackTagFieldSet.All)], NullLogger.Instance);

        Assert.Equal(0, response.Applied);
        Assert.Equal("Newer", track.Title);
        Assert.Equal(newer, track.TagsEditedAt);
    }

    // The file is what the next scan reads. A library that took an edit its
    // file never got would agree with the file again only by losing the edit.
    [Fact]
    public void An_edit_whose_file_cannot_be_written_changes_nothing_and_is_reported_back()
    {
        var track = new Track { Title = "Before", Path = Path.Combine(_root, "not-there.wav") };
        var library = new Library([track]);

        var response = TrackTags.ApplyEdits(
            library, [new TrackTagEditDto(track.Id.ToKey(), DateTimeOffset.UtcNow, Everything, TrackTagFieldSet.All)], NullLogger.Instance);

        Assert.Equal(0, response.Applied);
        Assert.Equal([track.Id.ToKey()], response.NotWritten);
        Assert.Equal("Before", track.Title);
        Assert.Null(track.TagsEditedAt);
    }

    // UF-57: an older edit of two songs writes the first and stalls on the
    // second; a newer edit of the first finishes meanwhile. The file and the
    // library must still end up agreeing, on the newer.
    [Fact]
    public async Task An_older_edit_held_up_halfway_does_not_undo_a_newer_one_in_the_library()
    {
        var first = TaggedAudioFile.Create(_root, "first.wav", "Before");
        var second = TaggedAudioFile.Create(_root, "second.wav", "Before");
        var one = new Track { Title = "Before", Path = first };
        var two = new Track { Title = "Before", Path = second };
        var library = new Library([one, two]);
        var at = DateTimeOffset.UtcNow.AddMinutes(-2);
        static string TitleIn(string path)
        {
            using var file = TagLib.File.Create(path);
            return file.Tag.Title;
        }

        Task older;
        Task newer;
        using (TagFileSave.Hold(second))
        {
            older = Task.Run(() => TrackTags.ApplyEdits(library,
            [
                new TrackTagEditDto(one.Id.ToKey(), at, new TrackTagsDto(Title: "Older"), TrackTagFieldSet.Title),
                new TrackTagEditDto(two.Id.ToKey(), at, new TrackTagsDto(Title: "Older"), TrackTagFieldSet.Title),
            ], NullLogger.Instance), TestContext.Current.CancellationToken);
            SpinWait.SpinUntil(() => TitleIn(first) == "Older", TimeSpan.FromSeconds(1));
            newer = Task.Run(() => TrackTags.ApplyEdits(library,
                [new TrackTagEditDto(one.Id.ToKey(), at.AddMinutes(1), new TrackTagsDto(Title: "Newer"), TrackTagFieldSet.Title)],
                NullLogger.Instance), TestContext.Current.CancellationToken);
            // Not awaited: a hold is let go on the thread that took it.
            newer.Wait(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        }
        await Task.WhenAll(older, newer);

        Assert.Equal("Newer", TitleIn(first));
        Assert.Equal("Newer", one.Title);
        Assert.Equal(at.AddMinutes(1), one.TagEdits.At(TrackTagFieldSet.Title));
        Assert.Equal("Older", two.Title);
    }

    // Which is newer is asked of each tag.
    [Fact]
    public void An_edit_older_than_another_tags_is_applied_all_the_same()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");
        var at = DateTimeOffset.UtcNow;
        var track = new Track { Title = "Before", Genre = "Newer", Path = path, TagEdits = TagEdits.Of(TrackTagFieldSet.Genre, at) };
        var library = new Library([track]);

        TrackTags.ApplyEdits(library,
            [new TrackTagEditDto(track.Id.ToKey(), at.AddMinutes(-5), Everything, TrackTagFieldSet.Title | TrackTagFieldSet.Genre)], NullLogger.Instance);

        Assert.Equal("Title", track.Title);
        Assert.Equal("Newer", track.Genre);
        Assert.Equal(at.AddMinutes(-5), track.TagEdits.At(TrackTagFieldSet.Title));
        Assert.Equal(at, track.TagEdits.At(TrackTagFieldSet.Genre));
    }

    // An edit to one tag arriving from a device leaves the server's other
    // values as its file has them - lyrics ending in a newline included.
    [Fact]
    public void A_server_applying_one_edited_tag_leaves_the_others_exactly_as_they_were()
    {
        var path = TaggedAudioFile.Create(_root, "song.wav", "Before");
        var track = new Track { Title = "Before", Path = path, Lyrics = "La la\n", Comment = " spaced " };
        var library = new Library([track]);

        TrackTags.ApplyEdits(library,
            [new TrackTagEditDto(track.Id.ToKey(), DateTimeOffset.UtcNow, Everything, TrackTagFieldSet.Title)], NullLogger.Instance);

        Assert.Equal("Title", track.Title);
        Assert.Equal("La la\n", track.Lyrics);
        Assert.Equal(" spaced ", track.Comment);
    }

    // ── Whose tags a device ends up with ─────────────────────────────────

    private static Track FromServer(string title, DateTimeOffset? editedAt, string? comment = null) => new()
    {
        Title = title,
        Artists = "Artist",
        Album = "Album",
        Comment = comment,
        Duration = TimeSpan.FromSeconds(200),
        OriginDeviceFingerprint = "server",
        OriginTrackId = "s1",
        TagEdits = editedAt is { } at ? TagEdits.Of(TrackTagFieldSet.All, at) : TagEdits.None,
    };

    private static Track Mine(string title, string? path, DateTimeOffset? editedAt = null) => new()
    {
        Title = title,
        Artists = "Artist",
        Album = "Album",
        Duration = TimeSpan.FromSeconds(200),
        Path = path,
        OriginDeviceFingerprint = "server",
        OriginTrackId = "s1",
        TagEdits = editedAt is { } at ? TagEdits.Of(TrackTagFieldSet.All, at) : TagEdits.None,
    };

    [Fact]
    public void A_placeholder_takes_every_tag_of_a_song_the_server_says_was_edited()
    {
        var at = DateTimeOffset.UtcNow;
        var placeholder = Mine("Old", path: null);
        var library = new Library([placeholder]);

        library.MergeSyncedTracks("server", [FromServer("New", at, comment: "a note")]);

        Assert.Equal("New", placeholder.Title);
        Assert.Equal("a note", placeholder.Comment);
        Assert.Equal(at, placeholder.TagsEditedAt);
    }

    // The edit is on its way up. Taking the catalog's older tags now would
    // undo it on screen until the push lands.
    [Fact]
    public void An_owners_placeholder_with_a_newer_edit_of_its_own_is_not_overwritten_by_the_pull()
    {
        var mine = DateTimeOffset.UtcNow;
        var placeholder = Mine("My Edit", path: null, editedAt: mine);
        var library = new Library([placeholder]);

        library.MergeSyncedTracks("server", [FromServer("Server's", mine.AddHours(-1))], ownersDevice: true);

        Assert.Equal("My Edit", placeholder.Title);
        Assert.Equal(mine, placeholder.TagsEditedAt);
    }

    // A guest's edit goes nowhere, so it does not get to stick either.
    [Fact]
    public void A_listeners_placeholder_always_reads_as_the_server_has_it()
    {
        var placeholder = Mine("My Edit", path: null, editedAt: DateTimeOffset.UtcNow);
        var library = new Library([placeholder]);

        library.MergeSyncedTracks("server", [FromServer("Server's", editedAt: null)]);

        Assert.Equal("Server's", placeholder.Title);
        Assert.Null(placeholder.TagsEditedAt);
    }

    // A file's tags are the caller's to write, so the merge hands these back
    // rather than applying them - and only where the server's edit is news.
    [Fact]
    public void A_file_is_offered_the_servers_tags_only_when_the_server_has_an_edit_this_device_lacks()
    {
        var earlier = DateTimeOffset.UtcNow.AddHours(-1);
        var later = DateTimeOffset.UtcNow;

        int Offered(Track local, Track remote, bool owner)
        {
            var work = new SyncedFileWork();
            new Library([local]).MergeSyncedTracks("server", [remote], ownersDevice: owner, fileWork: work);
            return work.NewerTags.Count;
        }

        // Never edited anywhere: a file's tags are whatever its scan read.
        Assert.Equal(0, Offered(Mine("Local", "/m/a.mp3"), FromServer("Local", null), owner: true));
        // The server's is newer than none, and newer than an older one.
        Assert.Equal(1, Offered(Mine("Local", "/m/a.mp3"), FromServer("Server", later), owner: true));
        Assert.Equal(1, Offered(Mine("Local", "/m/a.mp3", earlier), FromServer("Server", later), owner: true));
        // An owner's device with the newer edit keeps it: it is on its way up.
        Assert.Equal(0, Offered(Mine("Local", "/m/a.mp3", later), FromServer("Server", earlier), owner: true));
        // The same edit is not news.
        Assert.Equal(0, Offered(Mine("Local", "/m/a.mp3", later), FromServer("Local", later), owner: true));

        // A guest gets an owner's edit like anyone else - into a copy it
        // downloaded, and into a file of its own that is the server's song.
        Assert.Equal(1, Offered(Mine("Local", "/m/a.mp3"), FromServer("Server", later), owner: false));
        // And has no edit of a server's song to protect: it may not make one.
        Assert.Equal(1, Offered(Mine("Local", "/m/a.mp3", later), FromServer("Server", earlier), owner: false));
    }

    // ── Who may edit what ────────────────────────────────────────────────

    [Fact]
    public void A_song_of_the_servers_is_an_administrators_to_edit_and_a_song_of_ones_own_is_anybodys()
    {
        var mine = new Track { Title = "Mine", Path = "/m/mine.mp3" };
        var theirsStreamed = Mine("Streamed", path: null);
        var theirsDownloaded = Mine("Downloaded", "/downloads/a.mp3");
        theirsDownloaded.IsLocallyDownloaded = true;
        var theirsAlsoMine = Mine("Both", "/m/both.mp3");
        var nowhere = new Track { Title = "No file, no server" };

        // A guest: only what is purely its own.
        Assert.True(SyncRolePolicy.MayEditSong(mine, "server", administersPairedServer: false));
        Assert.False(SyncRolePolicy.MayEditSong(theirsStreamed, "server", administersPairedServer: false));
        Assert.False(SyncRolePolicy.MayEditSong(theirsDownloaded, "server", administersPairedServer: false));
        Assert.False(SyncRolePolicy.MayEditSong(theirsAlsoMine, "server", administersPairedServer: false));

        // An administrator: all of the server's, file here or not.
        Assert.True(SyncRolePolicy.MayEditSong(mine, "server", administersPairedServer: true));
        Assert.True(SyncRolePolicy.MayEditSong(theirsStreamed, "server", administersPairedServer: true));
        Assert.True(SyncRolePolicy.MayEditSong(theirsDownloaded, "server", administersPairedServer: true));
        Assert.True(SyncRolePolicy.MayEditSong(theirsAlsoMine, "server", administersPairedServer: true));

        // Nowhere for an edit to live.
        Assert.False(SyncRolePolicy.MayEditSong(nowhere, "server", administersPairedServer: true));

        // Not paired with that server any more: a file is just a file again.
        Assert.True(SyncRolePolicy.MayEditSong(theirsAlsoMine, "another", administersPairedServer: false));
        Assert.True(SyncRolePolicy.MayEditSong(theirsAlsoMine, null, administersPairedServer: false));
    }

    // ── A file the server moved, and artwork it changed ──────────────────

    [Fact]
    public void A_file_whose_server_copy_moved_is_handed_back_to_be_moved_and_a_first_match_is_not_a_move()
    {
        var local = Mine("Song", "/m/old/a.mp3");
        var library = new Library([local]);

        var first = new SyncedFileWork();
        var remote = FromServer("Song", null);
        remote.OriginRelativePath = "old/a.mp3";
        library.MergeSyncedTracks("server", [remote], fileWork: first);
        Assert.Empty(first.Moved);

        var second = new SyncedFileWork();
        var moved = FromServer("Song", null);
        moved.OriginRelativePath = "new/a.mp3";
        library.MergeSyncedTracks("server", [moved], fileWork: second);

        var (track, from, to) = Assert.Single(second.Moved);
        Assert.Same(local, track);
        Assert.Equal(("old/a.mp3", "new/a.mp3"), (from, to));
        Assert.Equal("new/a.mp3", local.OriginRelativePath);
    }

    // A whole new file brings its tags and its picture with it, so a song
    // whose file was replaced is in that list and neither of the others.
    [Fact]
    public void A_replaced_file_is_handed_back_once_and_settles_its_tags_and_artwork_with_it()
    {
        var at = DateTimeOffset.UtcNow;
        var local = Mine("Song", "/m/a.mp3");
        var library = new Library([local]);
        var remote = FromServer("New Title", at);
        remote.ArtEditedAt = at;
        remote.FileReplacedAt = at;

        var work = new SyncedFileWork();
        library.MergeSyncedTracks("server", [remote], fileWork: work);

        Assert.Same(local, Assert.Single(work.NewerFile).Local);
        Assert.Empty(work.NewerTags);
        Assert.Empty(work.NewerArt);

        // A copy already of that version is not fetched again.
        local.FileReplacedAt = at;
        var again = new SyncedFileWork();
        library.MergeSyncedTracks("server", [remote], fileWork: again);
        Assert.Empty(again.NewerFile);
    }

    [Fact]
    public void Newer_artwork_is_handed_back_for_a_file_and_marked_stale_for_a_song_with_none()
    {
        var at = DateTimeOffset.UtcNow;
        var file = Mine("File", "/m/a.mp3");
        var placeholder = Mine("Streamed", path: null);
        placeholder.OriginTrackId = "s2";
        var library = new Library([file, placeholder]);
        var newFile = FromServer("File", null);
        newFile.ArtEditedAt = at;
        var newStreamed = FromServer("Streamed", null);
        newStreamed.OriginTrackId = "s2";
        newStreamed.ArtEditedAt = at;

        var work = new SyncedFileWork();
        library.MergeSyncedTracks("server", [newFile, newStreamed], fileWork: work);

        Assert.Same(file, Assert.Single(work.NewerArt).Local);
        Assert.Same(placeholder, Assert.Single(work.StaleArt));
        Assert.Equal(at, placeholder.ArtEditedAt);

        // The file's date is the caller's to set, once the picture is in it.
        Assert.Null(file.ArtEditedAt);
    }

    // Announced as somebody else's change, or it would be stamped as an edit
    // made here and sent straight back.
    [Fact]
    public void Tags_that_arrived_are_not_announced_as_an_edit_made_here()
    {
        var track = Mine("Old", "/m/a.mp3");
        var library = new Library([track]);
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        TrackChangedEventArgs? raised = null;
        library.TrackChanged += (_, e) => raised = e;

        library.ApplySyncedTags([(track, Everything, TrackTagFieldSet.All, TagEdits.Of(TrackTagFieldSet.All, at))]);

        Assert.Equal(ChangeSource.Remote, raised!.Source);
        Assert.Equal(at, track.TagsEditedAt);
        Assert.Equal("Title", track.Title);
    }

    // By a clock that is ahead: the edit made now is the newer one all the same.
    [Fact]
    public void An_edit_is_dated_after_the_one_it_replaces()
    {
        var ahead = DateTimeOffset.UtcNow.AddDays(400);
        var track = Mine("Old", "/m/a.mp3", ahead);
        track.ArtEditedAt = ahead;
        var library = new Library([track]);

        library.NotifyTagsEdited([track], TrackTagFieldSet.Title);
        library.NotifyTrackChanged(track, TrackChange.Artwork);

        Assert.True(track.TagEdits.At(TrackTagFieldSet.Title) > ahead);
        Assert.Equal(ahead, track.TagEdits.At(TrackTagFieldSet.Album));
        Assert.True(track.ArtEditedAt > ahead);
    }

    [Fact]
    public void Dates_of_tags_survive_being_written_down()
    {
        var early = DateTimeOffset.UtcNow.AddTicks(1);
        var edits = TagEdits.Of(TrackTagFieldSet.Title | TrackTagFieldSet.Lyrics, early).With(TrackTagFieldSet.IsCompilation, early.AddHours(1));

        Assert.Equal(edits, TagEdits.Parse(edits.ToString()));
        Assert.Equal(TagEdits.None, TagEdits.Parse(""));
        Assert.Equal(TagEdits.None, TagEdits.Parse("3@nonsense"));
        Assert.Equal(TrackTagFieldSet.Lyrics, edits.With(TrackTagFieldSet.Title, early.AddHours(2)).NewerThan(
            TagEdits.Of(TrackTagFieldSet.Title | TrackTagFieldSet.IsCompilation, early.AddHours(3))));
    }

    [Fact]
    public void A_tag_edit_made_here_is_dated_when_it_is_announced()
    {
        var track = Mine("Old", "/m/a.mp3");
        var library = new Library([track]);

        track.Title = "New";
        library.NotifyTagsEdited([track], TrackTagFieldSet.Title);

        Assert.Equal(TrackTagFieldSet.Title, track.TagFieldsEdited);
        Assert.NotNull(track.TagsEditedAt);

        // And only a tag edit is: new artwork is not one.
        var other = Mine("Other", "/m/b.mp3");
        library = new Library([other]);
        library.NotifyTrackChanged(other, TrackChange.Artwork);
        Assert.Null(other.TagsEditedAt);
    }
}
