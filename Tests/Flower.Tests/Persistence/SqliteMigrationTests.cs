using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.Data.Sqlite;

using Flower.Persistence.Sql;
using Flower.Services;

using Xunit;

namespace Flower.Tests.Persistence;

// The schema runner: a fresh database is built from the baseline, a database
// that is current but short of a column folded in since gets the column, and a
// database from before the baseline is refused rather than half-read.
public class SqliteMigrationTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "flower-migrations-" + Guid.NewGuid().ToString("N"));

    public SqliteMigrationTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A pooled handle outliving the test is not what is under test.
        }
    }

    private SqliteConnection OpenNew(string name)
    {
        var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, name)}");
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> ColumnsOf(SqliteConnection connection, string table)
    {
        var columns = new List<string>();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(1));

        return columns;
    }

    [Fact]
    public void A_fresh_database_is_created_at_the_latest_version()
    {
        using var connection = OpenNew("fresh.db");

        SqliteMigrations.Apply(connection);

        Assert.Equal(SqliteMigrations.LatestVersion, SqliteMigrations.ReadVersion(connection));
        Assert.Contains("origin_album_art_id", ColumnsOf(connection, "tracks"));
        Assert.Contains("listener", ColumnsOf(connection, "playlists"));
        Assert.NotEmpty(ColumnsOf(connection, "removed_tracks"));
        Assert.NotEmpty(ColumnsOf(connection, "excluded_paths"));
    }

    // A column added by editing the baseline in place reaches a fresh database and no
    // existing one, while user_version says there is nothing to do. On a phone
    // that was album_artist (since retired) - LibraryStore caught the "no such column", logged
    // it, and started with an empty library, and every save after it failed the
    // same way. An empty library reads as a sync fault, so the search starts in
    // the wrong place entirely.
    //
    // Simulated by dropping the column back out of an up-to-date database,
    // which is exactly the shape the phone was in: latest version, missing a
    // column the baseline grew later.
    [Fact]
    public void A_column_folded_into_the_baseline_reaches_a_database_that_already_existed()
    {
        using var connection = OpenNew("folded.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, "ALTER TABLE tracks DROP COLUMN is_compilation;");
        Assert.DoesNotContain("is_compilation", ColumnsOf(connection, "tracks"));

        SqliteMigrations.Apply(connection);

        Assert.Contains("is_compilation", ColumnsOf(connection, "tracks"));
        Assert.Equal(SqliteMigrations.LatestVersion, SqliteMigrations.ReadVersion(connection));
    }

    // Every table, not only tracks.
    [Fact]
    public void Columns_folded_into_any_table_reach_a_database_that_already_existed()
    {
        using var connection = OpenNew("other-tables.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, "ALTER TABLE removed_tracks DROP COLUMN deliberate;");
        Execute(connection, "ALTER TABLE tracks DROP COLUMN moved_from_path;");
        Execute(connection, "ALTER TABLE tracks DROP COLUMN origin_file_stamp;");
        Execute(connection, "ALTER TABLE tracks DROP COLUMN file_stamp;");
        Execute(connection, "ALTER TABLE tracks DROP COLUMN art_edited_at;");
        Execute(connection, "ALTER TABLE tracks DROP COLUMN file_replaced_at;");

        SqliteMigrations.Apply(connection);

        Assert.Contains("file_stamp", ColumnsOf(connection, "tracks"));
        Assert.Contains("art_edited_at", ColumnsOf(connection, "tracks"));
        Assert.Contains("file_replaced_at", ColumnsOf(connection, "tracks"));
        Assert.Contains("deliberate", ColumnsOf(connection, "removed_tracks"));
        Assert.Contains("moved_from_path", ColumnsOf(connection, "tracks"));
        Assert.Contains("origin_file_stamp", ColumnsOf(connection, "tracks"));
    }

    // And it has to survive the round trip that matters: the repaired column is
    // NOT NULL DEFAULT 0, so an ALTER that got the default wrong would add it
    // and then fail on the first insert - which is the same silent-empty-library
    // failure one step further along.
    [Fact]
    public void A_repaired_database_can_be_written_to_again()
    {
        using var connection = OpenNew("repaired.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, "ALTER TABLE tracks DROP COLUMN is_compilation;");

        SqliteMigrations.Apply(connection);

        Execute(connection, "INSERT INTO tracks (id, path, title, date_added) VALUES ('t1', '/music/a.mp3', 'A', 0);");
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT is_compilation FROM tracks WHERE id = 't1';";
        Assert.Equal(0L, read.ExecuteScalar());
    }

    // Step 12. A database the baseline built at version 11 keyed excluded_paths
    // ignoring case, so on a filesystem where "Song.flac" and "song.flac" are
    // two files, removing one excluded both. The rows it held are kept.
    [Fact]
    public void Excluded_paths_stop_ignoring_case_and_keep_what_they_held()
    {
        using var connection = OpenNew("nocase.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, """
            DROP TABLE excluded_paths;
            CREATE TABLE excluded_paths (path TEXT NOT NULL PRIMARY KEY COLLATE NOCASE, excluded_at INTEGER NOT NULL);
            INSERT INTO excluded_paths (path, excluded_at) VALUES ('/music/Song.flac', 5);
            ALTER TABLE tracks ADD COLUMN starred_at INTEGER;
            ALTER TABLE tracks ADD COLUMN album_artist TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN artist_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN album_id TEXT NOT NULL DEFAULT '';
            PRAGMA user_version = 11;
            """);
        UndoStep23(connection);

        SqliteMigrations.Apply(connection);

        Execute(connection, "INSERT INTO excluded_paths (path, excluded_at) VALUES ('/music/song.flac', 6);");
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM excluded_paths WHERE path = '/music/Song.flac' AND excluded_at = 5;";
        Assert.Equal(1L, count.ExecuteScalar());
        count.CommandText = "SELECT COUNT(*) FROM excluded_paths;";
        Assert.Equal(2L, count.ExecuteScalar());
    }

    // Step 13. Track.StarredAt went with the "Date Starred" smart playlist
    // field it fed; the star itself stays.
    [Fact]
    public void When_a_track_was_starred_is_dropped_and_the_star_kept()
    {
        using var connection = OpenNew("starred-at.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, """
            ALTER TABLE tracks ADD COLUMN starred_at INTEGER;
            INSERT INTO tracks (id, path, title, date_added, starred, starred_at) VALUES ('t1', '/music/a.mp3', 'A', 0, 1, 7);
            ALTER TABLE tracks ADD COLUMN album_artist TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN artist_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN album_id TEXT NOT NULL DEFAULT '';
            PRAGMA user_version = 12;
            """);
        UndoStep23(connection);

        SqliteMigrations.Apply(connection);

        Assert.DoesNotContain("starred_at", ColumnsOf(connection, "tracks"));
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT starred FROM tracks WHERE id = 't1';";
        Assert.Equal(1L, read.ExecuteScalar());
    }

    // Step 18. A playlist's rows survive being given ids, each its own.
    [Fact]
    public void Playlist_rows_keep_their_songs_and_order_and_gain_an_id_each()
    {
        using var connection = OpenNew("entry-ids.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, """
            DROP TABLE playlist_tracks;
            CREATE TABLE playlist_tracks (
                playlist_id TEXT NOT NULL, position INTEGER NOT NULL, track_id TEXT NOT NULL,
                PRIMARY KEY (playlist_id, position),
                FOREIGN KEY (playlist_id) REFERENCES playlists (id) ON DELETE CASCADE
            );
            INSERT INTO playlists (id, name, updated_at) VALUES ('p1', 'Mix', 0);
            INSERT INTO playlist_tracks (playlist_id, position, track_id) VALUES ('p1', 0, 't1'), ('p1', 1, 't2'), ('p1', 2, 't1');
            ALTER TABLE tracks ADD COLUMN album_artist TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN artist_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN album_id TEXT NOT NULL DEFAULT '';
            PRAGMA user_version = 17;
            """);
        UndoStep23(connection);

        SqliteMigrations.Apply(connection);

        using var read = connection.CreateCommand();
        read.CommandText = "SELECT track_id, entry_id FROM playlist_tracks ORDER BY position;";
        using var reader = read.ExecuteReader();
        var rows = new List<(string Track, string Entry)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        Assert.Equal(["t1", "t2", "t1"], rows.Select(r => r.Track));
        Assert.Equal(3, rows.Select(r => r.Entry).Distinct().Count());
        Assert.All(rows, r => Guid.ParseExact(r.Entry, "N"));
    }

    // A database from before tags had dates of their own, for a test that
    // starts from an earlier version.
    private static void UndoStep23(SqliteConnection connection) => Execute(connection, """
        ALTER TABLE tracks DROP COLUMN tag_edits;
        ALTER TABLE tracks DROP COLUMN withdrawn_track_id;
        ALTER TABLE tracks ADD COLUMN withdrawn_by_origin INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE tracks ADD COLUMN tags_edited_at INTEGER;
        ALTER TABLE tracks ADD COLUMN tag_fields_edited INTEGER NOT NULL DEFAULT 0;
        """);

    // Step 23. An edit keeps its date, now each of its tags', and a withdrawn
    // song is still withdrawn.
    [Fact]
    public void An_edit_keeps_its_date_and_a_withdrawn_song_stays_withdrawn()
    {
        using var connection = OpenNew("tag-dates.db");
        SqliteMigrations.Apply(connection);
        UndoStep23(connection);
        Execute(connection, """
            INSERT INTO tracks (id, title, date_added, tags_edited_at, tag_fields_edited, withdrawn_by_origin) VALUES
                ('11111111111111111111111111111111', 'Edited', 0, 638000000000000000, 5, 0),
                ('22222222222222222222222222222222', 'Withdrawn', 0, NULL, 0, 1),
                ('33333333333333333333333333333333', 'Neither', 0, NULL, 0, 0);
            PRAGMA user_version = 22;
            """);

        SqliteMigrations.Apply(connection);

        var tracks = TrackRepository.LoadAll(connection).ToDictionary(t => t.Title!);
        Assert.Equal(
            TagEdits.Of(TrackTagFieldSet.Title | TrackTagFieldSet.Album, new DateTimeOffset(638000000000000000, TimeSpan.Zero)),
            tracks["Edited"].TagEdits);
        Assert.True(tracks["Withdrawn"].WithdrawnByOrigin);
        Assert.Equal(TagEdits.None, tracks["Neither"].TagEdits);
        Assert.False(tracks["Neither"].WithdrawnByOrigin);
    }

    // A column folded into the baseline may be missing from a database that
    // was made before it, and a step can still name it.
    [Fact]
    public void A_step_can_name_a_column_the_database_was_made_without()
    {
        using var connection = OpenNew("before-tag-fields.db");
        SqliteMigrations.Apply(connection);
        UndoStep23(connection);
        Execute(connection, """
            INSERT INTO tracks (id, title, date_added, tags_edited_at) VALUES
                ('11111111111111111111111111111111', 'Edited', 0, 638000000000000000);
            ALTER TABLE tracks DROP COLUMN tag_fields_edited;
            PRAGMA user_version = 22;
            """);

        SqliteMigrations.Apply(connection);

        Assert.Equal("Edited", Assert.Single(TrackRepository.LoadAll(connection)).Title);
        Assert.DoesNotContain("tag_fields_edited", ColumnsOf(connection, "tracks"));
    }

    [Fact]
    public void Retired_catalog_projections_are_dropped_without_losing_songs_or_stars()
    {
        using var connection = OpenNew("projections.db");
        SqliteMigrations.Apply(connection);
        Execute(connection, """
            ALTER TABLE tracks ADD COLUMN album_artist TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN artist_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE tracks ADD COLUMN album_id TEXT NOT NULL DEFAULT '';
            CREATE INDEX ix_tracks_album_id ON tracks (album_id);
            CREATE INDEX ix_tracks_path ON tracks (path);
            INSERT INTO tracks (id, title, date_added, starred) VALUES ('song', 'Still here', 0, 1);
            PRAGMA user_version = 20;
            """);
        UndoStep23(connection);
        SqliteMigrations.Apply(connection);
        Assert.DoesNotContain("album_artist", ColumnsOf(connection, "tracks"));
        Assert.DoesNotContain("artist_id", ColumnsOf(connection, "tracks"));
        Assert.DoesNotContain("album_id", ColumnsOf(connection, "tracks"));
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT title FROM tracks WHERE starred = 1;";
        Assert.Equal("Still here", read.ExecuteScalar());
        read.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name LIKE 'ix_tracks_%';";
        Assert.Equal(0L, read.ExecuteScalar());
    }

    // Applying twice is what every startup after the first one does.
    [Fact]
    public void Applying_again_changes_nothing()
    {
        using var connection = OpenNew("twice.db");

        SqliteMigrations.Apply(connection);
        var afterFirst = ColumnsOf(connection, "tracks");
        SqliteMigrations.Apply(connection);

        Assert.Equal(afterFirst, ColumnsOf(connection, "tracks"));
        Assert.Equal(SqliteMigrations.LatestVersion, SqliteMigrations.ReadVersion(connection));
    }

    // Nothing migrates from before the baseline. Refused outright, because
    // reading such a database as current is the "no such column" failure the
    // reconciling pass exists to prevent, arriving by another door.
    [Fact]
    public void A_database_from_before_the_baseline_is_refused()
    {
        using var connection = OpenNew("old.db");
        Execute(connection, "CREATE TABLE tracks (id TEXT NOT NULL PRIMARY KEY);");
        Execute(connection, "PRAGMA user_version = 6;");

        var refused = Assert.Throws<ObsoleteSchemaException>(() => SqliteMigrations.Apply(connection));

        Assert.Equal(6, refused.Version);
    }

    // ...and FlowerDb sets it aside for a fresh one, the way it does an
    // unreadable file, rather than letting the refusal take startup down.
    [Fact]
    public void FlowerDb_sets_a_database_from_before_the_baseline_aside()
    {
        var path = Path.Combine(_directory, "flower.db");
        using (var old = new SqliteConnection($"Data Source={path}"))
        {
            old.Open();
            Execute(old, "CREATE TABLE tracks (id TEXT NOT NULL PRIMARY KEY);");
            Execute(old, "PRAGMA user_version = 6;");
        }
        SqliteConnection.ClearAllPools();

        var db = new FlowerDb(path);

        Assert.True(File.Exists(FlowerDb.CorruptPath(path)));
        using var connection = db.Open();
        Assert.Equal(SqliteMigrations.LatestVersion, SqliteMigrations.ReadVersion(connection));
        Assert.Contains("is_compilation", ColumnsOf(connection, "tracks"));
    }
}
