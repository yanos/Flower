using System.Collections.Concurrent;

using Flower.Services;

namespace Flower.Server.Services;

// The song each device last said it is playing, in memory only: it answers
// "who is listening right now" for administrators, and is no history. A report
// is dropped once it has gone stale - a playing device repeats itself every
// minute, and a pause that goes on is a listener who has left.
public sealed class NowPlayingStore(TimeProvider time)
{
    // Two repeats may go missing before the device is taken to be gone.
    public static readonly TimeSpan PlayingFor = NowPlayingReportDto.RepeatEvery * 3;
    public static readonly TimeSpan PausedFor = TimeSpan.FromMinutes(30);

    private const int MaxTextLength = 300;

    private readonly ConcurrentDictionary<string, (AdminNowPlayingDto Song, DateTimeOffset Until)> _reports = new();

    // False for a state it does not know.
    public bool Report(string fingerprint, NowPlayingReportDto report)
    {
        switch (report.State)
        {
            case NowPlayingStates.Stopped:
                Forget(fingerprint);
                return true;
            case NowPlayingStates.Playing:
                Keep(PlayingFor);
                return true;
            case NowPlayingStates.Paused:
                Keep(PausedFor);
                return true;
            default:
                return false;
        }

        void Keep(TimeSpan lasts) => _reports[fingerprint] = (
            new AdminNowPlayingDto(report.State, Shorten(report.Title), Shorten(report.Artist)),
            time.GetUtcNow() + lasts);
    }

    public AdminNowPlayingDto? Get(string fingerprint)
    {
        if (!_reports.TryGetValue(fingerprint, out var report))
            return null;
        if (time.GetUtcNow() < report.Until)
            return report.Song;

        // This report only, not one that arrived meanwhile.
        _reports.TryRemove(KeyValuePair.Create(fingerprint, report));
        return null;
    }

    public void Forget(string fingerprint) => _reports.TryRemove(fingerprint, out _);

    private static string? Shorten(string? text) =>
        text is { Length: > MaxTextLength } ? text[..MaxTextLength] : text;
}
