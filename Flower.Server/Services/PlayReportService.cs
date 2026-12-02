using Flower.Models;
using Flower.Persistence.Sql;
using Flower.Services;

namespace Flower.Server.Services;

// Deduplication and the resulting count share a SQLite transaction. The
// bounded retry window survives restarts, just as the count itself does.
public sealed class PlayReportService(Library library, TrackRepository tracks, ILogger<PlayReportService> logger)
{
    private static readonly TimeSpan RetainFor = TimeSpan.FromHours(6);
    internal const int MaxRememberedPerDevice = PlayReportDto.MaxEvents * 10;

    public int Apply(PlayReportDto report, string deviceFingerprint, bool callerIsAdmin, DateTimeOffset now)
    {
        var applied = 0;
        foreach (var play in report.Plays)
        {
            if (library.RecordPlayEvent(play, deviceFingerprint, callerIsAdmin, now,
                updated => tracks.TryRecordPlayEvent(deviceFingerprint, play.EventId, updated, now,
                    RetainFor, MaxRememberedPerDevice)))
                applied++;
            else
                logger.LogDebug("Play event {EventId} was already applied, or its track is missing", play.EventId);
        }
        return applied;
    }
}
