using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Data.Sqlite;

namespace Flower.Persistence.Sql
{
    // Schema versioning via PRAGMA user_version - SQLite's own built-in
    // four-byte slot in the database header, so there is no bookkeeping table
    // to create before the first step can run.
    //
    // A fresh database is built from Schema.Baseline in one go and stamped at
    // BaselineVersion. Changes after that are either folded into the baseline
    // or appended to Steps, each applied once, in order, inside a transaction
    // with its version bump. There is no down-migration and no model-diffing.
    //
    // The baseline is every step there used to be, collapsed (October 2026):
    // with no released users (CLAUDE.md, "No Users Yet") there is nothing to
    // carry forward from older schemas, so a database stamped below the
    // baseline is not migrated - Apply refuses it with ObsoleteSchemaException
    // and FlowerDb sets it aside for a fresh one. A database already at the
    // baseline, which is every one that kept up, carries on untouched.
    //
    // Which change goes where: fold an *addition* into the baseline - the
    // reconciling pass below adds the column to databases that already exist.
    // Append a step for a rename, a drop, a retype or a new table, because
    // folding one of those in only changes what a *fresh* database is created
    // with, and an existing one keeps the old shape while every query asks for
    // the new one. That mistake took a running server down once
    // (origin_album_art_hash, renamed in place) and an addition folded in
    // before the reconciling pass existed cost a phone its whole library.
    public static class SqliteMigrations
    {
        // The version Schema.Baseline stands for. Eleven because that is how
        // many steps it replaced, so every database that ran all of them is
        // already current.
        public const int BaselineVersion = 11;

        // Steps after the baseline: index 0 brings a database to
        // BaselineVersion + 1, and so on. Only ever appended.
        private static readonly IReadOnlyList<string> Steps =
        [
            // 12: excluded_paths compared paths ignoring case, which on a
            // filesystem that respects it made "Song.flac" and "song.flac" one
            // row - removing one from the library excluded both. Library keys
            // them by PathRules now, and the table holds what it is given. A
            // collation cannot be altered in place, so the table is rebuilt; on
            // a database the baseline created without NOCASE this rebuilds an
            // identical one.
            """
            CREATE TABLE excluded_paths_exact (
                path        TEXT    NOT NULL PRIMARY KEY,
                excluded_at INTEGER NOT NULL
            );
            INSERT INTO excluded_paths_exact (path, excluded_at) SELECT path, excluded_at FROM excluded_paths;
            DROP TABLE excluded_paths;
            ALTER TABLE excluded_paths_exact RENAME TO excluded_paths;
            """,

            // 13: Track.StarredAt, which only ever fed a "Date Starred" smart
            // playlist field nobody wanted, went with it.
            """
            ALTER TABLE tracks DROP COLUMN starred_at;
            """,

            // 14: what CLAP heard in each song, for Vibe Playlists - see
            // SemanticAudioRepository and docs/VIBE-PLAYLIST-PLAN.md, "Storage".
            // Host-local derived data, never synced and never part of a Track.
            // track_id is not a foreign key into tracks, for the reason
            // playlist_tracks' isn't: the analyzer prunes what has left the
            // library itself, and a song that comes back under its old id
            // keeps what was heard of it while the file is the same. IF NOT
            // EXISTS because nothing about the tables depends on what ran
            // before, so a database whose version was set back runs this
            // again harmlessly (the migration tests do exactly that).
            """
            CREATE TABLE IF NOT EXISTS semantic_audio_songs (
                track_id       TEXT    NOT NULL PRIMARY KEY,
                -- Which export of the model heard it (SemanticAudioModelManifest.AnalysisModel).
                model          TEXT    NOT NULL,
                -- The file's length and modification time when it was heard.
                file_stamp     TEXT    NOT NULL,
                duration_ticks INTEGER NOT NULL,
                window_count   INTEGER NOT NULL,
                analysed_at    INTEGER NOT NULL,
                -- Why it could not be heard, for a file that cannot; NULL otherwise.
                failure        TEXT
            );

            CREATE TABLE IF NOT EXISTS semantic_audio_clips (
                track_id     TEXT    NOT NULL,
                -- The clip's index on the song's 10 s grid (ClipGrid).
                window_index INTEGER NOT NULL,
                -- 512 x fp16, little-endian, unit length (Embedding.ToStored).
                embedding    BLOB    NOT NULL,

                PRIMARY KEY (track_id, window_index),
                FOREIGN KEY (track_id) REFERENCES semantic_audio_songs (track_id) ON DELETE CASCADE
            );
            """,

            // 15: songs skipped early in a Vibe Playlist's endless queue, which
            // it then draws a quarter as often - see VibeSkipRepository and
            // docs/VIBE-PLAYLIST-PLAN.md, "The endless queue". Kept by the
            // device that played them, since a skip is about who was
            // listening. Neither id is a foreign key, for playlist_tracks'
            // reason; a playlist's rows go with it (VibeSkipRepository.Prune).
            """
            CREATE TABLE IF NOT EXISTS vibe_playlist_skips (
                playlist_id TEXT    NOT NULL,
                track_id    TEXT    NOT NULL,
                skipped_at  INTEGER NOT NULL,

                PRIMARY KEY (playlist_id, track_id)
            );
            """,

            // 16: Track.RemoteSkipCounts - track_remote_play_counts' twin, for
            // the skips each OTHER device has reported. A table of its own
            // rather than a column beside play_count, so a device that only
            // ever skipped a song is not a play count of zero.
            """
            CREATE TABLE IF NOT EXISTS track_remote_skip_counts (
                track_id           TEXT    NOT NULL,
                device_fingerprint TEXT    NOT NULL,
                skip_count         INTEGER NOT NULL,

                PRIMARY KEY (track_id, device_fingerprint),
                FOREIGN KEY (track_id) REFERENCES tracks (id) ON DELETE CASCADE
            );
            """,

            // 17: the playlists a server knows were deleted, per listener -
            // see PlaylistDeletionRepository. A device reads a playlist missing
            // from the server as deleted only when it is named here, so a
            // server restored from a backup, which is missing whatever was made
            // since, does not delete those playlists off every device.
            """
            CREATE TABLE IF NOT EXISTS deleted_playlists (
                listener    TEXT    NOT NULL,
                playlist_id TEXT    NOT NULL,
                deleted_at  INTEGER NOT NULL,

                PRIMARY KEY (listener, playlist_id)
            );
            """,

            // 18: a playlist row has an identity of its own (PlaylistEntry),
            // and knows what song it is even while this library lacks it, so
            // track_id can be empty. Rebuilt because a NOT NULL cannot be
            // altered away. The song fields fill in on the next save, from
            // the library's tracks.
            """
            CREATE TABLE playlist_tracks_new (
                playlist_id TEXT    NOT NULL,
                position    INTEGER NOT NULL,
                entry_id    TEXT    NOT NULL,
                track_id    TEXT,
                title       TEXT,
                artists     TEXT,
                album       TEXT,
                seconds     INTEGER,
                origin_id   TEXT,

                PRIMARY KEY (playlist_id, position),
                FOREIGN KEY (playlist_id) REFERENCES playlists (id) ON DELETE CASCADE
            );
            INSERT INTO playlist_tracks_new (playlist_id, position, entry_id, track_id)
                SELECT playlist_id, position, lower(hex(randomblob(16))), track_id FROM playlist_tracks;
            DROP TABLE playlist_tracks;
            ALTER TABLE playlist_tracks_new RENAME TO playlist_tracks;
            """,

            // 19: a server's playlists have revisions, and a deletion is one of
            // them - see PlaylistRevisions. Replaces deleted_playlists, whose
            // rows become deletions at the millisecond they were recorded (the
            // ticks of 1970-01-01 subtracted). The CREATE IF NOT EXISTS is for
            // a database that already ran this once and has its version set
            // back, which has no deleted_playlists left to read.
            """
            CREATE TABLE IF NOT EXISTS playlist_revisions (
                listener    TEXT    NOT NULL,
                playlist_id TEXT    NOT NULL,
                revision    INTEGER NOT NULL,
                deleted     INTEGER NOT NULL,
                -- PlaylistVersion of the content, NULL for a deletion.
                version     TEXT,

                PRIMARY KEY (listener, playlist_id, revision)
            );
            CREATE TABLE IF NOT EXISTS deleted_playlists (
                listener    TEXT    NOT NULL,
                playlist_id TEXT    NOT NULL,
                deleted_at  INTEGER NOT NULL,

                PRIMARY KEY (listener, playlist_id)
            );
            INSERT OR IGNORE INTO playlist_revisions (listener, playlist_id, revision, deleted, version)
                SELECT listener, playlist_id, (deleted_at - 621355968000000000) / 10000, 1, NULL FROM deleted_playlists;
            DROP TABLE deleted_playlists;
            """,

            // 20: what a device last agreed with each server about each
            // playlist - see PlaylistAgreementRepository. Replaces
            // sync-state.json, which held only when it agreed, not on what.
            // copy is the agreed version as PlaylistSyncPlaylistDto JSON, NULL
            // for a deletion this device kept the playlist over.
            """
            CREATE TABLE IF NOT EXISTS playlist_agreements (
                server      TEXT    NOT NULL,
                playlist_id TEXT    NOT NULL,
                revision    INTEGER NOT NULL,
                copy        TEXT,

                PRIMARY KEY (server, playlist_id)
            );
            """,
            // 21: browsing and membership are resolved by LibrarySnapshot.
            // Only song ids reach the store; these projections and scan-era
            // indexes no longer serve any query.
            """
            DROP INDEX IF EXISTS ix_tracks_path;
            DROP INDEX IF EXISTS ix_tracks_date_added;
            DROP INDEX IF EXISTS ix_tracks_album;
            DROP INDEX IF EXISTS ix_tracks_artist_id;
            DROP INDEX IF EXISTS ix_tracks_album_id;
            ALTER TABLE tracks DROP COLUMN album_artist;
            ALTER TABLE tracks DROP COLUMN artist_id;
            ALTER TABLE tracks DROP COLUMN album_id;
            """,

            // 22: files set aside by a replacement (Library.ReplacedFiles).
            // track_id is not a foreign key, for playlist_tracks' reason: the
            // file outlives its song's row.
            """
            CREATE TABLE IF NOT EXISTS replaced_files (
                path          TEXT    NOT NULL PRIMARY KEY,
                track_id      TEXT    NOT NULL,
                original_path TEXT    NOT NULL,
                title         TEXT    NOT NULL,
                quality       TEXT    NOT NULL,
                replaced_at   INTEGER NOT NULL
            );
            """,

            // 23: each edited tag has a date of its own (Track.TagEdits), and a
            // withdrawn song keeps the id the server knew it by
            // (Track.WithdrawnTrackId), where each was one value for the song.
            """
            ALTER TABLE tracks ADD COLUMN tag_edits TEXT;
            UPDATE tracks SET tag_edits = tag_fields_edited || '@' || tags_edited_at
                WHERE tags_edited_at IS NOT NULL AND tag_fields_edited <> 0;
            ALTER TABLE tracks DROP COLUMN tags_edited_at;
            ALTER TABLE tracks DROP COLUMN tag_fields_edited;
            ALTER TABLE tracks ADD COLUMN withdrawn_track_id TEXT;
            UPDATE tracks SET withdrawn_track_id = '' WHERE withdrawn_by_origin <> 0;
            ALTER TABLE tracks DROP COLUMN withdrawn_by_origin;
            """,
            // 24: browser play idempotency must survive a server restart.
            """
            CREATE TABLE IF NOT EXISTS play_events (
                device_fingerprint TEXT NOT NULL,
                event_id TEXT NOT NULL,
                received_at INTEGER NOT NULL,
                PRIMARY KEY (device_fingerprint, event_id)
            );
            CREATE INDEX IF NOT EXISTS play_events_received ON play_events(received_at);
            """,

            // 25: what a removed file looked like (ExcludedPath.FileStamp), so
            // Delete Files leaves alone another file put at its path since. A
            // rebuild rather than ADD COLUMN, so it runs on a table that has the
            // column already. Rows from before have no stamp, and Delete Files
            // leaves their files alone too.
            """
            CREATE TABLE excluded_paths_stamped (
                path        TEXT    NOT NULL PRIMARY KEY,
                excluded_at INTEGER NOT NULL,
                file_stamp  TEXT
            );
            INSERT INTO excluded_paths_stamped (path, excluded_at) SELECT path, excluded_at FROM excluded_paths;
            DROP TABLE excluded_paths;
            ALTER TABLE excluded_paths_stamped RENAME TO excluded_paths;
            """,
        ];

        public static int LatestVersion => BaselineVersion + Steps.Count;

        public static void Apply(FlowerDb db)
        {
            using var connection = db.Open();
            Apply(connection);
        }

        public static void Apply(SqliteConnection connection)
        {
            var current = ReadVersion(connection);
            if (current == 0)
            {
                Run(connection, Schema.Baseline, BaselineVersion);
                current = BaselineVersion;
            }
            else if (current < BaselineVersion)
            {
                throw new ObsoleteSchemaException(current);
            }

            // Before the steps as well: one may name a column folded in since
            // this database was made (step 23 does).
            if (current < LatestVersion)
                ReconcileFoldedInColumns(connection, current);

            for (var version = current; version < LatestVersion; version++)
                Run(connection, Steps[version - BaselineVersion], version + 1);

            // Even when there was nothing to run: a database at the current
            // version is exactly the one a folded-in addition leaves short.
            ReconcileFoldedInColumns(connection, LatestVersion);
        }

        private static void Run(SqliteConnection connection, string sql, int version)
        {
            using var transaction = connection.BeginTransaction();

            using (var script = connection.CreateCommand())
            {
                script.Transaction = transaction;
                script.CommandText = sql;
                script.ExecuteNonQuery();
            }

            using (var bump = connection.CreateCommand())
            {
                bump.Transaction = transaction;
                // user_version takes no parameter binding - it is a pragma,
                // not a statement. The value is a constant or a loop counter,
                // never user input.
                bump.CommandText = $"PRAGMA user_version = {version};";
                bump.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        // Adds any column the schema has grown since this database was created.
        //
        // A folded-in column reaches a *fresh* database and no existing one, and
        // user_version cannot tell: the database is current, there is nothing
        // to run, and the first query naming the column throws "no such
        // column". On a phone that was album_artist, and LibraryStore caught
        // the exception and started with an empty library - which looks like a
        // sync problem, and sends you to look at a sync that is fine.
        //
        // So the runner makes the rule unnecessary for the case it applies to.
        // A fresh in-memory database built from the same scripts is the
        // reference; any column it has that this one does not is added here.
        //
        // Only additions, deliberately. A rename, a drop or a retype still has
        // to be an appended step, because the reference cannot tell a renamed
        // column from a new one beside an abandoned old one - the difference is
        // intent, and intent has to be written down.
        // The reference is the schema as of `version`, so a column a later step
        // adds or an earlier one dropped is left to that step.
        private static void ReconcileFoldedInColumns(SqliteConnection connection, int version)
        {
            using var reference = new SqliteConnection("Data Source=:memory:");
            reference.Open();
            foreach (var sql in Steps.Take(version - BaselineVersion).Prepend(Schema.Baseline))
            {
                using var script = reference.CreateCommand();
                script.CommandText = sql;
                script.ExecuteNonQuery();
            }

            foreach (var table in TableNames(reference))
            {
                var live = new HashSet<string>(
                    ColumnsOf(connection, table).ConvertAll(c => c.Name),
                    StringComparer.OrdinalIgnoreCase);

                // A table the live database has never heard of is not a folded-in
                // column - it is a table an appended script was supposed to
                // create, and inventing it here would paper over that.
                if (live.Count == 0)
                    continue;

                foreach (var column in ColumnsOf(reference, table))
                {
                    if (live.Contains(column.Name))
                        continue;

                    // SQLite cannot add a NOT NULL column without a default to
                    // put in the rows that already exist. The baseline always gives one
                    // (see album_artist's DEFAULT ''), so this is a guard
                    // against a future schema edit rather than a live case -
                    // and it throws, because the alternative is the silent
                    // half-repaired database this whole method exists to stop.
                    if (column.NotNull && column.Default == null)
                    {
                        throw new InvalidOperationException(
                            $"Cannot add {table}.{column.Name} to an existing database: it is NOT NULL with no default. "
                            + "Append it as a step that backfills a value instead of folding it into the baseline.");
                    }

                    using var alter = connection.CreateCommand();
                    var nullability = column.NotNull ? " NOT NULL" : string.Empty;
                    var fallback = column.Default is { } value ? $" DEFAULT {value}" : string.Empty;
                    alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column.Name} {column.Type}{nullability}{fallback};";
                    alter.ExecuteNonQuery();
                }
            }
        }

        private sealed record ColumnInfo(string Name, string Type, bool NotNull, string? Default);

        private static List<string> TableNames(SqliteConnection connection)
        {
            var names = new List<string>();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(0));
            return names;
        }

        private static List<ColumnInfo> ColumnsOf(SqliteConnection connection, string table)
        {
            var columns = new List<ColumnInfo>();
            using var command = connection.CreateCommand();
            // Interpolated because SQLite binds values, not
            // identifiers, and these names come from sqlite_master rather than
            // from anything a user typed.
            command.CommandText = $"PRAGMA table_info({table});";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                columns.Add(new ColumnInfo(
                    Name: reader.GetString(1),
                    Type: reader.IsDBNull(2) ? "TEXT" : reader.GetString(2),
                    NotNull: reader.GetInt32(3) != 0,
                    Default: reader.IsDBNull(4) ? null : reader.GetString(4)));
            }

            return columns;
        }

        public static int ReadVersion(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    // A database stamped below SqliteMigrations.BaselineVersion: built by a
    // schema older than anything this code migrates from.
    public sealed class ObsoleteSchemaException(int version)
        : Exception($"Database schema version {version} predates the baseline ({SqliteMigrations.BaselineVersion}) and is not migrated.")
    {
        public int Version { get; } = version;
    }
}
