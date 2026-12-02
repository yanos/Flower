using Flower.Models;
using Flower.Persistence.Sql;
using Flower.Server.Services;
using Flower.Server.Tests.TestSupport;
using Flower.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flower.Server.Tests.MusicLibrary;

public class PlayReportDurabilityTests(FlowerServerFixture server) : IClassFixture<FlowerServerFixture>
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void A_lost_answer_can_be_retried_after_reloading_the_server(bool admin, bool skipped)
    {
        var library = server.Services.GetRequiredService<Library>();
        var tracks = new TrackRepository(server.Db);
        var id = server.Seeded[0].Id.ToKey();
        var report = new PlayReportDto([new PlayEventDto(Guid.NewGuid().ToString("N"), id, DateTimeOffset.UtcNow, skipped)]);
        var service = new PlayReportService(library, tracks, NullLogger<PlayReportService>.Instance);
        Assert.Equal(1, service.Apply(report, "browser", admin, DateTimeOffset.UtcNow));

        // No process-local objects are reused for the retry, only the database.
        var reloaded = new Library(tracks.LoadAll());
        var song = reloaded.Find(id)!;
        var before = song.Clone();
        var token = reloaded.ListeningToken;
        var restarted = new PlayReportService(reloaded, new TrackRepository(server.Db), NullLogger<PlayReportService>.Instance);
        Assert.Equal(0, restarted.Apply(report, "browser", admin, DateTimeOffset.UtcNow));
        Assert.Equal(before.PlayCount, song.PlayCount);
        Assert.Equal(before.SkipCount, song.SkipCount);
        Assert.Equal(before.RemotePlayCounts, song.RemotePlayCounts);
        Assert.Equal(before.RemoteSkipCounts, song.RemoteSkipCounts);
        Assert.Equal(token, reloaded.ListeningToken);
    }

    [Fact]
    public void A_failed_count_write_does_not_burn_the_event_or_publish_a_change()
    {
        var library = server.Services.GetRequiredService<Library>();
        var song = library.Find(server.Seeded[1].Id.ToKey())!;
        var before = song.PlayCount;
        var token = library.ListeningToken;
        var report = new PlayReportDto([new PlayEventDto(Guid.NewGuid().ToString("N"), song.Id.ToKey(), DateTimeOffset.UtcNow)]);
        var service = new PlayReportService(library, new TrackRepository(server.Db), NullLogger<PlayReportService>.Instance);
        using var connection = server.Db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_play BEFORE UPDATE ON tracks BEGIN SELECT RAISE(ABORT, 'test write failure'); END;";
        command.ExecuteNonQuery();
        try
        {
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => service.Apply(report, "browser", true, DateTimeOffset.UtcNow));
            Assert.Equal(before, song.PlayCount);
            Assert.Equal(token, library.ListeningToken);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER reject_play;";
            command.ExecuteNonQuery();
        }
        Assert.Equal(1, service.Apply(report, "browser", true, DateTimeOffset.UtcNow));
        Assert.Equal(before + 1, song.PlayCount);
    }
}
