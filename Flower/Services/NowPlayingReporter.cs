using System;
using System.ComponentModel;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using Microsoft.Extensions.Logging;

using Flower.ViewModels;

namespace Flower.Services;

// Tells the server what this device is playing, for its administrators
// (NowPlayingReportDto): when a song starts, pauses or stops, and again every
// minute while one plays, so that the server can drop a device that went away
// and one that restarted hears of it. AppSettings.ShareNowPlaying turns it off,
// which is itself told once, as stopped.
//
// The server's own device-list row is all this feeds, so nothing here retries
// beyond that minute, and a failure is worth no more than a debug line.
public sealed class NowPlayingReporter(
    Func<NowPlayingReportDto> now,
    Func<bool> shares,
    Func<Uri?> server,
    IPeerCredentials credentials,
    HttpClient http,
    bool closesConnection,
    ILogger<NowPlayingReporter> logger) : IDisposable
{
    // One change of song raises several property changes.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(750);

    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly SubscriptionBag _subscriptions = new();
    private DispatcherTimer? _settle;
    private DispatcherTimer? _repeat;
    private (NowPlayingReportDto Report, Uri Server)? _told;

    public static NowPlayingReportDto Describe(PlaylistControlViewModel playback) =>
        playback.CurrentlyPlayingTrack is { } track
            ? new(playback.IsPlaying ? NowPlayingStates.Playing : NowPlayingStates.Paused, track.Title, track.Artists)
            : new(NowPlayingStates.Stopped);

    public void Follow(PlaylistControlViewModel playback)
    {
        _settle = new DispatcherTimer { Interval = Settle };
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            _ = ReportAsync();
        };
        _repeat = new DispatcherTimer { Interval = NowPlayingReportDto.RepeatEvery };
        _repeat.Tick += (_, _) => _ = ReportAsync();
        _repeat.Start();

        _subscriptions.Add<PropertyChangedEventHandler>((_, e) =>
        {
            if (e.PropertyName is nameof(PlaylistControlViewModel.IsPlaying) or nameof(PlaylistControlViewModel.CurrentlyPlayingTrack))
                Dispatcher.UIThread.Post(ReportSoon);
        }, h => playback.PropertyChanged += h, h => playback.PropertyChanged -= h);
    }

    public void ReportSoon()
    {
        _settle?.Stop();
        _settle?.Start();
    }

    // Sends what is playing now, unless the server has heard it already and it
    // is not a song still going, which has to be said again.
    public async Task ReportAsync()
    {
        var report = shares() ? now() : new NowPlayingReportDto(NowPlayingStates.Stopped);
        if (server() is not { } origin)
            return;

        await _sending.WaitAsync();
        try
        {
            if (report.State != NowPlayingStates.Playing && _told == (report, origin))
                return;
            // Nothing playing since launch is nothing to take back.
            if (report.State == NowPlayingStates.Stopped && _told == null)
                return;

            var body = JsonSerializer.SerializeToUtf8Bytes(report, NowPlayingJsonContext.Default.NowPlayingReportDto);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, NowPlayingReportDto.Path))
            {
                Content = new ByteArrayContent(body),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            await request.AddPeerCredentialsAsync(credentials, body);
            if (closesConnection)
                request.Headers.ConnectionClose = true;

            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            _told = (report, origin);
        }
        catch (Exception ex)
        {
            logger.LogDebug("Could not tell the server what is playing: {Error}", ex.Message);
        }
        finally
        {
            _sending.Release();
        }
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        _settle?.Stop();
        _repeat?.Stop();
    }
}
