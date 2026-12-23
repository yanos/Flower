using Flower.Server.Services;
using Flower.Services;

namespace Flower.Server.Tests.Playback;

// What administrators are told a device is playing, and for how long it is
// believed.
public class NowPlayingStoreTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly NowPlayingStore _store;

    public NowPlayingStoreTests() => _store = new NowPlayingStore(_clock);

    [Fact]
    public void A_device_that_stops_repeating_itself_is_no_longer_playing()
    {
        _store.Report("fp", new NowPlayingReportDto(NowPlayingStates.Playing, "Angel", "Massive Attack"));

        _clock.Now += NowPlayingStore.PlayingFor - TimeSpan.FromSeconds(1);
        Assert.Equal("Angel", _store.Get("fp")?.Title);

        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Null(_store.Get("fp"));
    }

    [Fact]
    public void Each_repeat_keeps_a_long_song_playing()
    {
        for (var minute = 0; minute < 20; minute++)
        {
            _store.Report("fp", new NowPlayingReportDto(NowPlayingStates.Playing, "Echoes"));
            _clock.Now += NowPlayingReportDto.RepeatEvery;
        }

        Assert.Equal(NowPlayingStates.Playing, _store.Get("fp")?.State);
    }

    [Fact]
    public void A_pause_is_kept_a_while_and_then_dropped()
    {
        _store.Report("fp", new NowPlayingReportDto(NowPlayingStates.Paused, "Angel"));

        _clock.Now += TimeSpan.FromMinutes(10);
        Assert.Equal(NowPlayingStates.Paused, _store.Get("fp")?.State);

        _clock.Now += NowPlayingStore.PausedFor;
        Assert.Null(_store.Get("fp"));
    }

    [Fact]
    public void Stopping_drops_it_at_once_and_an_unknown_state_changes_nothing()
    {
        _store.Report("fp", new NowPlayingReportDto(NowPlayingStates.Playing, "Angel"));

        Assert.False(_store.Report("fp", new NowPlayingReportDto("Dancing", "Teardrop")));
        Assert.Equal("Angel", _store.Get("fp")?.Title);

        Assert.True(_store.Report("fp", new NowPlayingReportDto(NowPlayingStates.Stopped)));
        Assert.Null(_store.Get("fp"));
    }
}
