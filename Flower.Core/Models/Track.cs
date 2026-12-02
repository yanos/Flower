using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;

namespace Flower.Models
{
    // A plain sealed class, deliberately not a record, even though every
    // property below is a mutable auto-property that would have made `record`
    // look like the natural choice.
    //
    // A record synthesizes value-based Equals/GetHashCode across *every*
    // property, and that synthesized equality is what List<Track>.IndexOf/
    // Contains/Remove and HashSet<Track> actually use - so Playlist.
    // Playlist navigation/RemoveTrack, the Track Info window's
    // prev/next navigation, PlaylistControlViewModel's shuffle re-roll, and
    // Library.MergeSyncedTracks were all silently deciding "same track?" by
    // comparing ~40 fields including a Dictionary (which compares by
    // reference, so two logically identical tracks never matched on it
    // anyway). Two genuinely different tracks that happen to share tag data -
    // untagged files, "Track 01", silence tracks, two rips of one song -
    // were indistinguishable to all of them, and every lookup cost O(n x 40
    // field comparisons) on a 16k-track queue. Records also promise
    // immutability this type has never had: nothing here uses `with` for
    // anything but a deliberate copy, and PlayCount++/tag edits/Path being
    // set after a download all mutate in place, on purpose, because the same
    // instance is shared between Library.Tracks, a Playlist's Tracks, and
    // whatever ViewModel is showing it.
    //
    // Id below is the identity instead - see its own comment.
    public sealed class Track : IEquatable<Track>
    {
        // Stable surrogate identity, minted once when a Track is first
        // constructed (import, sync placeholder, test) and carried forward
        // across rescans by Library.UpdateTracks the same way DateAdded is.
        //
        // Everything else that has ever been used to identify a track is
        // derived from mutable data and only valid within one layer: Path is
        // a local filesystem path that doesn't exist on a not-yet-downloaded
        // track and changes out from under iOS on a reinstall; SyncKey is a
        // cross-device *matching heuristic* built from tags and a rounded
        // duration. Both are still needed for what they do - matching a fresh
        // scan against the previous library, and matching this device's
        // library against a peer's - but neither is an identity, and using
        // them as one is what made a track's identity depend on whether its
        // file happened to be downloaded yet.
        //
        // Minted at construction so every Track has one from the moment it
        // exists, whether it came from a scan, a peer's catalog, or a
        // deserialized library.json; the id in the file wins on load.
        public Guid Id { get; set; } = Guid.NewGuid();

        // Core identity
        // Backed rather than auto-implemented so SyncKey's cache can be
        // invalidated - see SyncKey.
        public string? Title { get => _title; set { _title = value; ClearSyncKey(); } }
        private string? _title;
        public string? Subtitle { get; set; }
        public string? Artists { get => _artists; set { _artists = value; ClearSyncKey(); } }
        private string? _artists;
        public string? AlbumArtists { get; set; }

        // "Sort as" overrides - the ID3v2 TSOT/TSOP/TSOC sort frames (and their
        // MP4/Xiph equivalents), which TagLib surfaces as Tag.TitleSort/
        // PerformersSort/ComposersSort. AlbumSort, the fourth of the set, was
        // already read below; these three complete it.
        //
        // Real tags, not app state: they live in the file, a rescan re-reads
        // them, and other players honour them. What they are for is a sort
        // order the displayed text cannot produce on its own - "Beatles, The"
        // for a band displayed as "The Beatles", "Bowie, David" for "David
        // Bowie". See SortAs below and TrackListBuilder, which is what actually
        // consults them; a sort override nothing sorts by would just be a
        // field.
        public string? TitleSort { get; set; }
        public string? ArtistsSort { get; set; }
        public string? ComposersSort { get; set; }

        // The text a given field should sort under: its override when one is
        // set, otherwise the field itself. Here rather than at each call site
        // so "blank means fall back" is decided once - a sort tag left as an
        // empty string (which is what clearing the box in Track Info's Options
        // tab produces before NullIfEmpty runs, and what some taggers write)
        // must not sort the track to the very top.
        public static string? SortAs(string? sortValue, string? displayValue) =>
            string.IsNullOrWhiteSpace(sortValue) ? displayValue : sortValue;

        [JsonIgnore] public string? TitleSortValue => SortAs(TitleSort, Title);
        [JsonIgnore] public string? ArtistsSortValue => SortAs(ArtistsSort, Artists);
        [JsonIgnore] public string? AlbumSortValue => SortAs(AlbumSort, Album);
        [JsonIgnore] public string? ComposersSortValue => SortAs(ComposersSort, Composers);

        // The tag's own "part of a compilation" flag (ID3 TCMP / MP4 cpil) - the
        // conventional signal tagging software uses for a various-artists album,
        // independent of whether AlbumArtists was also filled in. See
        // EffectiveAlbumArtist below: many real compilations in the wild have
        // this flag set but AlbumArtists left blank, so the flag is needed as
        // its own fallback rather than trusting AlbumArtists alone.
        public bool IsCompilation { get; set; }

        // The artist to group/display an album by. Prefers, in order: the tag's
        // own AlbumArtists (conventionally consistent across every track on the
        // album, e.g. "Various Artists"); then, if the compilation flag is set
        // but AlbumArtists was left blank, a literal "Various Artists" so every
        // track in the compilation still resolves to the same grouping key; then
        // falls back to the per-track Artists for an ordinary single-artist
        // album with neither tag populated. See CatalogIdentity/
        // AlbumGridBuilder/LibraryDtoMapper, which all group or label
        // albums by this rather than by Artists directly - otherwise a various-
        // artists compilation (same Album, differing per-track Artists) would
        // fragment into one tile/entry per distinct track artist.
        [JsonIgnore]
        public string EffectiveAlbumArtist =>
            !string.IsNullOrWhiteSpace(AlbumArtists) ? AlbumArtists
            : IsCompilation ? "Various Artists"
            : Artists ?? "";

        public string? Album { get => _album; set { _album = value; ClearSyncKey(); } }
        private string? _album;
        public string? AlbumSort { get; set; }
        public string? Year { get; set; }
        public uint TrackNumber { get; set; }
        public uint TrackCount { get; set; }
        public uint DiscNumber { get; set; }
        public uint DiscCount { get; set; }

        // People
        public string? Composers { get; set; }
        public string? Conductor { get; set; }
        public string? RemixedBy { get; set; }

        // Classification
        public string? Genre { get; set; }
        public uint BeatsPerMinute { get; set; }
        public string? InitialKey { get; set; }
        public string? Grouping { get; set; }
        public string? Publisher { get; set; }
        public string? ISRC { get; set; }

        // Descriptions
        public string? Comment { get; set; }
        public string? Description { get; set; }
        public string? Copyright { get; set; }
        public string? Lyrics { get; set; }

        // Audio technical
        [JsonConverter(typeof(TimeSpanTicksConverter))]
        public TimeSpan Duration { get => _duration; set { _duration = value; ClearSyncKey(); } }
        private TimeSpan _duration;
        public int Bitrate { get; set; }
        public int SampleRate { get; set; }
        public int Channels { get; set; }
        public int BitsPerSample { get; set; }
        public string? Codec { get; set; }

        // How the encoder was told to encode, as the encoder itself recorded it
        // - "LAME 3.100, VBR (V0)", "LAME 3.100, CBR 320 kbps". Read at import
        // from the MP3 Xing/Info + LAME header (see Importer/EncodingProfile);
        // null for every other format, none of which records an equivalent, and
        // for an MP3 written by an encoder that left no LAME extension.
        //
        // Stored rather than parsed on demand in the one window that shows it,
        // for the reason every other technical field is: a field that only
        // exists while a file is under the cursor cannot be a column, cannot be
        // sorted, and cannot be told to a device that has the catalog but not
        // the file.
        public string? EncoderProfile { get; set; }

        // The pixel size of this file's own picture - its embedded one, or else
        // a cover.*/folder.* image beside it, which is what the app draws for
        // it (LocalAlbumArtReader.ForFile). Zero for a file with neither, and
        // for a picture whose size cannot be read from its header, which is
        // also one nothing here can draw (see ArtworkDimensions).
        //
        // Stored for the reason EncoderProfile above is: a smart playlist asks
        // "which songs have no cover, or a small one" of the whole library at
        // once, and of a phone's placeholders, which have no file to look in.
        // Measured at scan and again wherever a picture is written into a file.
        public int ArtWidth { get; set; }
        public int ArtHeight { get; set; }

        // Which picture that is - a short hash of its bytes, null for none -
        // measured with ArtWidth. Two songs of one album with the same hash
        // carry the same cover, which is what lets each song show its own
        // without an album's dozen identical ones being fetched and decoded a
        // dozen times (AlbumArtLoader keys on it), and what tells the server
        // that a song's cover is not its album's (AlbumCover.CoverArtId). Only
        // for a file of this device's own: a placeholder's comes named by the
        // server instead (OriginAlbumArtId).
        public string? ArtHash { get; set; }

        // File
        public string? Path { get; set; }

        // Set only for a placeholder track (Path == null) known via library sync
        // but not yet downloaded (see LibrarySyncService, SYNC-PLAN.md Phase 3) -
        // which peer currently holds the real file, so a later download request
        // goes to that device instead of guessing. Meaningless once Path is set,
        // and never set on a track this device actually imported itself.
        public string? OriginDeviceFingerprint { get; set; }

        // The id the origin peer (or a third-party OpenSubsonic server) gave
        // this track in its own catalog - the TrackDto.Id this track was built
        // from, kept verbatim, because OpenSubsonic ids are opaque to a client
        // by specification: the only correct thing to do with one is hand it
        // back. It is what /api/flower/v1/stream and /download are asked for -
        // and what /rest/stream is asked for by a third-party client (see
        // LibraryDownloadService, MainViewModel.GetStreamUrl).
        //
        // This used to be re-derived on demand as this device's own SyncKey
        // instead, on the assumption that the far side would recompute the
        // same string from the same tags. Two ways that was wrong: a tag edit
        // on the serving device changes its SyncKey, so every reference a peer
        // was still holding silently 404'd; and a standalone Flower.Server
        // (whose ids are database row ids - see LibraryDtoMapper.ToTrackDto) never
        // computed a SyncKey for anything, so it could not have matched one at
        // all. Storing what the peer actually said removes the guess. Same
        // lifetime/meaning as OriginDeviceFingerprint.
        public string? OriginTrackId { get; set; }

        // The origin peer's file extension (no leading dot - see
        // LibraryDtoMapper.ToTrackDto's Suffix field), needed at download
        // time to give the saved file a real extension since Path is null until
        // then. Same lifetime/meaning as OriginDeviceFingerprint.
        public string? OriginFileExtension { get; set; }

        // The origin peer's path for this file, relative to whichever library
        // folder it sits under and separated by '/' - see TrackDto.RelativePath,
        // which is where it comes from and why only that part of the path
        // travels. What a download names the file it saves, so a downloaded
        // track lands at "<downloads>/Angine de Poitrine/Vol.II/01 Fabienk.mp3"
        // rather than under this device's own opaque track id. Null when the
        // origin is a third-party server that sends no such field, which is what
        // OriginFileExtension above still covers. Same lifetime/meaning as
        // OriginDeviceFingerprint.
        public string? OriginRelativePath { get; set; }

        // The origin's own id for this track's album art - TrackDto.CoverArt as it
        // arrived at last sync, which Flower.Server fills with the album id, or
        // with the song's own id when it carries a picture that is not its
        // album's (AlbumCover.CoverArtId). Used as the local disk cache key for
        // synced art; see AlbumArtLoader's remote-fetch path.
        //
        // It identifies the album, deliberately, and not the bytes. The app's own
        // embedded host - since removed - used to stamp a SHA256 of the art here
        // instead, so that replacing a cover produced a new key and re-fetched on
        // its own. That is the wrong trade at this end: it keeps one cached file
        // per version of every cover the library has ever had, and it can only
        // ever ask for a version some earlier sync happened to name. One key per
        // album is bounded and always addresses the current art. Noticing that
        // the current art has changed is revalidation's job, not the key's, and
        // AlbumArtLoader.Invalidate is what drops an entry when something does
        // notice. Same lifetime as OriginDeviceFingerprint.
        public string? OriginAlbumArtId { get; set; }

        // True when *this* device fetched this file from a peer and put it
        // where it now sits (see LibraryDownloadService) - as opposed to a file
        // the importer found by scanning a folder the user configured.
        //
        // The distinction exists for one question, asked once per rescan: a
        // scan that did not produce this track, does that mean the track is
        // gone? For a scanned file, yes - the folder list is the whole of what
        // the user asked Flower to scan, so a file no longer in it is no longer
        // in the library (see Library.UpdateTracks). For a downloaded one, no:
        // it can live in platform-private storage no scan ever looks at
        // (Android's app-private Downloads folder in particular), so the scan
        // was never going to find it and its silence proves nothing.
        //
        // That question used to be answered with OriginDeviceFingerprint != null
        // instead, on the strength of that field's own documented promise just
        // above - "never set on a track this device actually imported itself".
        // MergeSyncedTracks broke the promise deliberately and for a good reason
        // (it stamps the origin onto a local file the paired server also has, so
        // the delete-downloaded-file warning can tell "safe, re-downloadable"
        // from "permanent"), which quietly turned the predicate into "every
        // track" on any paired device - and a library that can never be emptied,
        // no matter what is on disk. This field answers the question directly
        // rather than through a proxy that something else is free to redefine.
        public bool IsLocallyDownloaded { get; set; }

        // True for a file of this device's own that the paired server used to
        // list and stopped listing - set where Library.MergeSyncedTracks clears
        // the origin, and cleared again the moment a pull matches it.
        //
        // It exists because an admin device offers the server every file of
        // its own the server lacks (see LibraryMirrorService), and "lacks" has
        // two meanings that look identical once the origin is cleared: never
        // had, and had and removed. A song the owner removed on the desktop
        // would otherwise be handed straight back by the laptop that still
        // holds a copy, and no removal would ever stay removed. The file is
        // still this device's and still plays; it is only not offered.
        [JsonIgnore]
        public bool WithdrawnByOrigin => WithdrawnTrackId != null;

        // The id that server knew it by, for as long as it is withdrawn. A
        // server whose music folder was missing for one scan lists the song
        // again under that id, by when its tags here may have been edited.
        // Empty for one withdrawn before this was kept.
        public string? WithdrawnTrackId { get; set; }

        // Where this file was before a scan found it somewhere else, kept until
        // the paired server has been told - null for a file that has not moved,
        // or whose move the server already has. Set by Library.UpdateTracks when
        // it recognises a file at a new path as one it already knew, and only
        // for a file of this device's own that the server holds a copy of.
        //
        // It is the record of a *change*, which is what makes it different from
        // simply comparing this device's path with the server's. Two machines
        // that were each handed the same album long ago may file it differently,
        // and neither layout is news; a file that was at one path yesterday and
        // is at another today is. Only the second is sent (see
        // LibraryMirrorService), so a device never reorganises a server's
        // folders just by pairing with it.
        public string? MovedFromPath { get; set; }

        // What this device's file looked like - length and modification time -
        // when the paired server last held the same bytes: stamped when the
        // file was uploaded, or, for a song both already had, the first time
        // the two were matched. A file that no longer looks like this has been
        // changed here since - its tags edited, its artwork replaced, the file
        // re-ripped - and is sent again (LibraryMirrorService). Tags live in
        // the file, so sending the file is how a tag edit travels.
        //
        // A write of Flower's own carries it along (Library.WritingTo): the
        // edit reaches the server as an edit, so the file is otherwise still
        // the one the server has. A file that had already changed stays changed.
        public string? OriginFileStamp { get; set; }

        // What this file looked like when its tags were last read, or written
        // by Flower. Null for a placeholder.
        public string? FileStamp { get; set; }

        // When, on this process's clock, these tags were last read from the
        // file or written to it. A scan takes minutes; one that read the file
        // before an edit must not put the old tags back (Library.UpdateTracks).
        [JsonIgnore]
        internal long? KnownAt { get; set; }

        // Presence of the optional catalog Tags object on an incoming track.
        // Only the mapper/merge uses it; absence must not blank metadata that
        // this client already knows. It is not an edit or persisted state.
        [JsonIgnore]
        internal bool HasCatalogMetadata { get; set; }

        // Which of this song's tags a person has edited, in Flower, on any
        // device, and when - nothing for a song nobody has edited, whose tags
        // are simply whatever its file arrived with.
        //
        // It is what lets a tag edit travel. Stamped where the edit is made
        // (Library.NotifyTagsEdited), carried up to the paired server, and
        // served from there with the catalog; every device then compares each
        // tag's date with its own. A server's that is newer means the server's
        // value is the one to have, and it is applied - to a placeholder's
        // metadata, and into the file of a device that has one. A device's own
        // that is newer is an edit still on its way up. The newest edit of each
        // tag wins, whichever device made it.
        public Flower.Services.TagEdits TagEdits { get; set; } = Flower.Services.TagEdits.None;

        [JsonIgnore]
        public DateTimeOffset? TagsEditedAt => TagEdits.Latest;

        [JsonIgnore]
        public Flower.Services.TrackTagFieldSet TagFieldsEdited => TagEdits.Fields;

        // The tags edited on this device that the server has not taken yet:
        // all a push sends. The other values on a streamed song may simply
        // never have been sent to this device.
        public Flower.Services.TrackTagFieldSet TagFieldsToSend { get; set; }

        // The same for the artwork: when this song's picture was last changed
        // by a person, in Flower, on any device. Travels the way TagEdits
        // does - stamped where the change is made, sent to the server with the
        // picture, served with the catalog - and a device whose own is older
        // fetches the picture and puts it into its copy of the file.
        public DateTimeOffset? ArtEditedAt { get; set; }

        // When the paired server's file for this song was last replaced by a
        // new version of it - a re-rip, a re-encode, a file edited in another
        // program - and, on a device, which of those versions its own copy is.
        // Null for a song whose file is the one it has always been.
        //
        // The third date of the same kind, for the change the other two cannot
        // describe: not "these tags" or "this picture" but "these bytes". A
        // device whose copy is of an older version fetches the file again and
        // puts it where its copy was (LibrarySyncService), so every copy of a
        // song is the same file. Dated by the server, which is the only place
        // a replacement happens (LibraryIngest), and handed back to the device
        // that sent it so that it does not fetch its own file back.
        public DateTimeOffset? FileReplacedAt { get; set; }

        // ── Per-track playback options ─────────────────────────────────────
        //
        // Flower's own state, not tags: none of the three has a standard tag
        // frame (iTunes keeps its equivalents in its library database too), and
        // a rescan must not reset them - see Library.CarryForwardMutableState.

        // Resume where this track left off instead of starting it from the
        // beginning - the podcast/audiobook/DJ-set case, where a two-hour file
        // is listened to over several sittings. Off by default: for an ordinary
        // song, restarting from the middle is a bug, not a feature.
        public bool RememberPlaybackPosition { get; set; }

        // Where it left off, kept only while RememberPlaybackPosition is on.
        // Written when playback of this track stops for any reason other than
        // reaching the end (pause, stop, skipping away) and cleared when it does
        // reach the end, so finishing a podcast starts the next listen at the
        // top rather than at the last second - see
        // PlaylistControlViewModel.RememberPositionOf.
        [JsonConverter(typeof(TimeSpanTicksConverter))]
        public TimeSpan? ResumePosition { get; set; }

        // Never pick this track when shuffling. It still plays when it is
        // reached in order, and Next/Previous still walk onto it - this is about
        // what a random pick is allowed to land on, which is where an interlude,
        // a spoken intro or a 40-minute live set is unwelcome. See
        // PlaylistControlViewModel.GetNextEntry.
        public bool IgnoreWhenShuffling { get; set; }

        // Percentage points added to the output volume while this track plays,
        // -100..+100, iTunes's "Volume Adjustment" - for the one track on an
        // album that was mastered far quieter or louder than the rest. Zero
        // means "leave the volume alone", which is why this is a plain int
        // rather than a nullable: there is no difference between "no
        // adjustment" and "an adjustment of nothing".
        //
        // Applied as an offset on top of the user's own volume setting rather
        // than by replacing it, and taken back off when the track stops - see
        // IAudioManager.VolumeOffset. The slider keeps showing the user's
        // setting throughout: this changes how loud the track is, not what the
        // volume is set to.
        public int VolumeAdjustment { get; set; }

        // Stats. PlayCount is Flower's own count, incremented once enough
        // of the track has been heard (see ListenMeter); ImportedPlayCount comes
        // from iTunes/Music.app's library export when that sync is enabled
        // (see ITunesPlayCountImporter) - kept as separate fields so re-running
        // (or disabling) the import can never clobber plays Flower itself
        // recorded. TrackRowViewModel.PlayCountDisplay is what sums the two
        // for display.
        //
        // They travel apart too. PlayCount is this device's tally, filed on the
        // server under its own name; ImportedPlayCount is the library's one
        // Music.app count for the song, the highest any admin device read, which
        // a pull brings back to every device (TrackDto.ImportedPlayCount) - the
        // owner's Macs usually share one Music.app history, and summing each
        // Mac's would count it once per Mac.
        public int PlayCount { get; set; }
        public int ImportedPlayCount { get; set; }

        // When this track was last played - null if never. Stamped in the same
        // step as PlayCount above (Library.IncrementPlayCount), once nine
        // tenths of it has been heard, so a song started and skipped is in
        // neither History nor any count: the two used to have separate
        // triggers, start and heard, and a "Plays is 0" smart playlist showed
        // songs History said were played. Library.UpdateTracks carries it
        // forward across rescans the same way DateAdded/PlayCount are.
        public DateTimeOffset? LastPlayedAt { get; set; }

        // A "starred" flag, inherited from the OpenSubsonic surface that first
        // carried it and outliving it (docs/SYNC-PLAN.md), reported back on
        // every song the server serves. On the Track model rather than in a server-only
        // table because it is a property of the track everywhere - the client
        // has no UI for it yet, but a liked-songs view is the obvious next
        // consumer, and CarryForwardMutableState already named Starred as the
        // example of the kind of field a rescan must not reset.
        public bool Starred { get; set; }

        // Latest known play count reported by each OTHER device, keyed by
        // DeviceIdentity.Fingerprint - see LibraryDtoMapper.ToTrackDto's
        // PlayCounts field and Library.MergeSyncedTracks. Never contains this
        // device's own fingerprint: this device's own contribution always lives
        // in PlayCount/ImportedPlayCount above, live-incremented locally, never
        // written here via a sync merge (LibrarySyncMapper.ToPlaceholderTrack
        // strips it out of an incoming report before it gets this far). Merged
        // per-key by max - a device's own reported count only ever grows, so
        // applying the same (or a relayed, multi-hop) report more than once, in
        // any order, converges instead of double-counting or regressing.
        public Dictionary<string, int> RemotePlayCounts { get; set; } = new();

        // The combined total across every device this track's play count is
        // known for. One shared computation so TrackRowViewModel.PlayCountDisplay
        // and TrackListBuilder's PlayCount sort can't independently drift on the
        // formula the way two copies of it eventually would.
        [JsonIgnore]
        public int TotalPlayCount => Total(PlayCount, ImportedPlayCount, RemotePlayCounts);

        // Added up as long and held at int.MaxValue. Every count but this
        // device's own comes from another device (/track-state, a pulled
        // catalog), trusted only to be positive, so a listener reporting a
        // huge one overflowed the sum - and LINQ's int Sum throws on overflow,
        // out of the smart playlist refresh the app runs at startup.
        private static int Total(int own, int imported, Dictionary<string, int> remote) =>
            (int)Math.Min(int.MaxValue, (long)own + imported + remote.Values.Sum(count => (long)count));

        // Skips, kept exactly as plays are above and travelling the same roads:
        // SkipCount is this device's own tally, ImportedSkipCount is Music.app's
        // "Skip Count" for the song (the library's one number, highest any admin
        // device read), and RemoteSkipCounts every other device's tally by
        // fingerprint, merged per-key by max. A skip is Next pressed in a song's
        // first SkipWithin, before it counted as a play (ListenMeter.Skip) - the
        // same rule a Vibe Playlist's queue draws less often by.
        public int SkipCount { get; set; }
        public int ImportedSkipCount { get; set; }
        public Dictionary<string, int> RemoteSkipCounts { get; set; } = new();

        [JsonIgnore]
        public int TotalSkipCount => Total(SkipCount, ImportedSkipCount, RemoteSkipCounts);

        // When this track first appeared in the library. Defaults to "now" for a
        // freshly-imported Track; Library.UpdateTracks carries the original value
        // forward across rescans by matching Path, so it only reflects the first
        // import, not the most recent one. Drives the "Recently Added" sidebar section.
        public DateTimeOffset DateAdded { get; set; } = DateTimeOffset.UtcNow;

        // Cross-device identity for playlist sync (see PlaylistSyncService): Path is
        // a local filesystem path and never matches between two devices' libraries,
        // so playlist track membership is matched by this fingerprint instead. Not
        // persisted - computed on demand, ignored by both library.json and the sync
        // wire DTOs (which carry the same fields directly).
        //
        // Rounded, not truncated - confirmed against a real Music.app export where
        // TagLib's own parse of a file's duration (172.01s) and iTunes's recorded
        // Total Time for the same file (171.96s) straddled a whole-second boundary;
        // truncating both put them on opposite sides (172 vs 171), so the sync key
        // never matched and that track's "Date Added"/play count silently never
        // synced. Rounding both to the nearest second still isn't foolproof against
        // every possible boundary case, but it fixes the one actually observed and
        // narrows the remaining risk window to values within ~5ms of an exact .5s.
        //
        // Cached, because this is read in tight loops over the whole library -
        // Library.UpdateTracks and MergeSyncedTracks both build SyncKey-keyed
        // dictionaries and HashSets over every track, as do both iTunes
        // importers - and recomputing it allocates four normalized strings plus
        // the joined result every single read: ~100k allocations per rescan for
        // nothing. Invalidated by the setters of the four fields it derives
        // from (see ClearSyncKey), so a tag edit in TrackInfoWindow still takes
        // effect. See docs/ARCHITECTURE-REVIEW.md Tier 1.5.
        [JsonIgnore]
        public string SyncKey => _syncKey ??= BuildSyncKey(Title, Artists, Album, RoundedSeconds(Duration));

        private string? _syncKey;

        private void ClearSyncKey() => _syncKey = null;

        // Shared with PlaylistSyncPlanner, which builds the same key from the wire
        // DTO (PlaylistSyncTrackDto) on the other side of a sync - both must
        // normalize identically or every cross-device track match silently fails.
        public static string BuildSyncKey(string? title, string? artists, string? album, int durationSeconds) =>
            $"{Normalize(title)}|{Normalize(artists)}|{Normalize(album)}|{durationSeconds}";

        // The ONE place "seconds, rounded to the nearest whole one" gets computed -
        // every other spot that needs a duration as a bare int for identity
        // purposes (LibraryDtoMapper.ToTrackDto's Duration field,
        // PlaylistSyncMapper.ToDto, ITunesPlayCountImporter/ITunesDateAddedImporter)
        // calls this rather than re-deriving Math.Round(...) inline - a second,
        // independently-written copy of the same rounding rule is exactly how a
        // previous version of ToChild's Duration field ended up truncating
        // instead of rounding, silently mismatching this property for any
        // duration whose fractional part was >= .5s (confirmed on a real device:
        // a 369.888s track advertised as Duration: 369 while this property
        // correctly said 370, so a peer's later stream request carried a SyncKey
        // this device could never match against its own track). The double
        // overload exists because not every caller starts from a TimeSpan -
        // the iTunes importers parse milliseconds straight out of a plist.
        public static int RoundedSeconds(TimeSpan duration) => RoundedSeconds(duration.TotalSeconds);
        public static int RoundedSeconds(double totalSeconds) => (int)Math.Round(totalSeconds);

        // Fallback identity for ITunesDateAddedImporter/ITunesPlayCountImporter,
        // used only when BuildSyncKey finds no match and this resolves to exactly
        // one candidate. Confirmed necessary against a real VBR-encoded MP3 where
        // TagLib's parsed duration (1222.5s, matching file size/bitrate math) and
        // Music.app's own recorded Total Time (631.9s - almost exactly half, a
        // known old-iTunes VBR-header mis-parse) disagreed by ~10 minutes, not a
        // rounding-boundary fraction of a second - no amount of rounding closes a
        // gap that size, so duration has to be droppable entirely as a last
        // resort. Title+Artist+Album alone is already unique for the overwhelming
        // majority of a personal library; duration exists to disambiguate the
        // rare case of two genuinely different same-titled tracks, so this is
        // only safe when there is nothing left to disambiguate between.
        public static string BuildLooseKey(string? title, string? artists, string? album) =>
            $"{Normalize(title)}|{Normalize(artists)}|{Normalize(album)}";

        // Composed form (NFC) first, because the same visible text arrives in
        // two spellings: macOS and some taggers write "é" as "e" plus a
        // combining accent, most everything else as the one precomposed
        // character. Without it a client's own copy of "Café" and its server's
        // copy of the same file were two songs.
        private static string Normalize(string? value) =>
            value?.Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant() ?? "";

        // Identity is Id and nothing else. Note what this does NOT fix: adding
        // the same track to a playlist twice puts the same instance (hence the
        // same Id) in the list twice, so IndexOf still resolves to the first
        // occurrence. Telling those two apart needs the queue to track a
        // position rather than a track - see docs/ARCHITECTURE-REVIEW.md.
        public bool Equals(Track? other) => other is not null && Id == other.Id;

        public override bool Equals(object? obj) => Equals(obj as Track);

        public override int GetHashCode() => Id.GetHashCode();

        // Defined so the many existing `trackA == trackB` call sites keep
        // meaning "the same track" rather than silently switching to reference
        // equality the moment this stopped being a record.
        public static bool operator ==(Track? left, Track? right) =>
            left is null ? right is null : left.Equals(right);

        public static bool operator !=(Track? left, Track? right) => !(left == right);

        // Replaces the `with` expressions this type used to support. Keeps Id,
        // so a copy made to hand a peer stream URL to the audio manager (see
        // PlaylistControlViewModel.ResolveForPlayback) is still *the same track*
        // as far as the play queue is concerned - which the record-equality
        // version was not, since the differing Path made it compare unequal and
        // queue navigation then fell back to the front of the queue.
        public Track Clone()
        {
            var copy = (Track)MemberwiseClone();
            // MemberwiseClone is shallow, and this is the one reference-typed
            // field callers mutate (Library.MergeRemotePlayCounts writes into
            // it in place) - sharing it would make a copy's merges land on the
            // original too.
            copy.RemotePlayCounts = new Dictionary<string, int>(RemotePlayCounts);
            copy.RemoteSkipCounts = new Dictionary<string, int>(RemoteSkipCounts);
            return copy;
        }

        // Everything a scan reads from the file, as that song has it. A field
        // the importer fills goes here too; RescanCarryForwardGuardTests fails
        // until it does.
        internal void TakeScannedFrom(Track other)
        {
            Title = other.Title;
            Subtitle = other.Subtitle;
            Artists = other.Artists;
            AlbumArtists = other.AlbumArtists;
            TitleSort = other.TitleSort;
            ArtistsSort = other.ArtistsSort;
            ComposersSort = other.ComposersSort;
            IsCompilation = other.IsCompilation;
            Album = other.Album;
            AlbumSort = other.AlbumSort;
            Year = other.Year;
            TrackNumber = other.TrackNumber;
            TrackCount = other.TrackCount;
            DiscNumber = other.DiscNumber;
            DiscCount = other.DiscCount;
            Composers = other.Composers;
            Conductor = other.Conductor;
            RemixedBy = other.RemixedBy;
            Genre = other.Genre;
            BeatsPerMinute = other.BeatsPerMinute;
            InitialKey = other.InitialKey;
            Grouping = other.Grouping;
            Publisher = other.Publisher;
            ISRC = other.ISRC;
            Comment = other.Comment;
            Description = other.Description;
            Copyright = other.Copyright;
            Lyrics = other.Lyrics;
            Duration = other.Duration;
            Bitrate = other.Bitrate;
            SampleRate = other.SampleRate;
            Channels = other.Channels;
            BitsPerSample = other.BitsPerSample;
            Codec = other.Codec;
            EncoderProfile = other.EncoderProfile;
            ArtWidth = other.ArtWidth;
            ArtHeight = other.ArtHeight;
            ArtHash = other.ArtHash;
            FileStamp = other.FileStamp;
            KnownAt = other.KnownAt;
        }

        // Every stored field the same, where Equals asks only whether they are
        // the same song. What lets a rescan that found nothing new leave the
        // change token alone (Library.UpdateTracks). A field added to Track
        // goes here too; TrackTests fails until it does.
        public bool HasSameStateAs(Track other) =>
            Id == other.Id
            && Title == other.Title
            && Subtitle == other.Subtitle
            && Artists == other.Artists
            && AlbumArtists == other.AlbumArtists
            && TitleSort == other.TitleSort
            && ArtistsSort == other.ArtistsSort
            && ComposersSort == other.ComposersSort
            && IsCompilation == other.IsCompilation
            && Album == other.Album
            && AlbumSort == other.AlbumSort
            && Year == other.Year
            && TrackNumber == other.TrackNumber
            && TrackCount == other.TrackCount
            && DiscNumber == other.DiscNumber
            && DiscCount == other.DiscCount
            && Composers == other.Composers
            && Conductor == other.Conductor
            && RemixedBy == other.RemixedBy
            && Genre == other.Genre
            && BeatsPerMinute == other.BeatsPerMinute
            && InitialKey == other.InitialKey
            && Grouping == other.Grouping
            && Publisher == other.Publisher
            && ISRC == other.ISRC
            && Comment == other.Comment
            && Description == other.Description
            && Copyright == other.Copyright
            && Lyrics == other.Lyrics
            && Duration == other.Duration
            && Bitrate == other.Bitrate
            && SampleRate == other.SampleRate
            && Channels == other.Channels
            && BitsPerSample == other.BitsPerSample
            && Codec == other.Codec
            && EncoderProfile == other.EncoderProfile
            && ArtWidth == other.ArtWidth
            && ArtHeight == other.ArtHeight
            && ArtHash == other.ArtHash
            && Path == other.Path
            && OriginDeviceFingerprint == other.OriginDeviceFingerprint
            && OriginTrackId == other.OriginTrackId
            && OriginFileExtension == other.OriginFileExtension
            && OriginRelativePath == other.OriginRelativePath
            && OriginAlbumArtId == other.OriginAlbumArtId
            && IsLocallyDownloaded == other.IsLocallyDownloaded
            && WithdrawnTrackId == other.WithdrawnTrackId
            && MovedFromPath == other.MovedFromPath
            && OriginFileStamp == other.OriginFileStamp
            && FileStamp == other.FileStamp
            && TagEdits == other.TagEdits
            && TagFieldsToSend == other.TagFieldsToSend
            && ArtEditedAt == other.ArtEditedAt
            && FileReplacedAt == other.FileReplacedAt
            && RememberPlaybackPosition == other.RememberPlaybackPosition
            && ResumePosition == other.ResumePosition
            && IgnoreWhenShuffling == other.IgnoreWhenShuffling
            && VolumeAdjustment == other.VolumeAdjustment
            && PlayCount == other.PlayCount
            && ImportedPlayCount == other.ImportedPlayCount
            && LastPlayedAt == other.LastPlayedAt
            && Starred == other.Starred
            && DateAdded == other.DateAdded
            && RemotePlayCounts.Count == other.RemotePlayCounts.Count
            && RemotePlayCounts.All(kv => other.RemotePlayCounts.TryGetValue(kv.Key, out var n) && n == kv.Value)
            && SkipCount == other.SkipCount
            && ImportedSkipCount == other.ImportedSkipCount
            && RemoteSkipCounts.Count == other.RemoteSkipCounts.Count
            && RemoteSkipCounts.All(kv => other.RemoteSkipCounts.TryGetValue(kv.Key, out var n) && n == kv.Value);
    }
}
