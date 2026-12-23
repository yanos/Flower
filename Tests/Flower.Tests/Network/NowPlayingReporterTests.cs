using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Services;

using Xunit;

namespace Flower.Tests.Network;

// What the server is told this device is playing, and when it is told again.
public class NowPlayingReporterTests
{
    private sealed class NoCredentials : IPeerCredentials
    {
        public Task<IReadOnlyList<(string Key, string Value)>> AuthorizeAsync(
            string method, string absolutePath, IEnumerable<(string Key, string Value)> query, byte[] body) =>
            Task.FromResult<IReadOnlyList<(string Key, string Value)>>([]);
    }

    private sealed class Server : HttpMessageHandler
    {
        public List<NowPlayingReportDto> Heard { get; } = [];
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.NoContent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Heard.Add(JsonSerializer.Deserialize(
                await request.Content!.ReadAsStringAsync(ct), NowPlayingJsonContext.Default.NowPlayingReportDto)!);
            return new HttpResponseMessage(Answer);
        }
    }

    private static readonly NowPlayingReportDto Playing = new(NowPlayingStates.Playing, "Angel", "Massive Attack");
    private static readonly NowPlayingReportDto Paused = Playing with { State = NowPlayingStates.Paused };

    private readonly Server _server = new();
    private NowPlayingReportDto _now = new(NowPlayingStates.Stopped);
    private bool _shares = true;

    private NowPlayingReporter Reporter() => new(
        () => _now, () => _shares, () => new Uri("http://lambda.test/"), new NoCredentials(), new HttpClient(_server),
        closesConnection: false, NullLogger<NowPlayingReporter>.Instance);

    [Fact]
    public async Task A_playing_song_is_said_again_and_a_paused_one_once()
    {
        using var reporter = Reporter();
        await reporter.ReportAsync();
        Assert.Empty(_server.Heard);

        _now = Playing;
        await reporter.ReportAsync();
        await reporter.ReportAsync();
        _now = Paused;
        await reporter.ReportAsync();
        await reporter.ReportAsync();

        Assert.Equal([Playing, Playing, Paused], _server.Heard);
    }

    [Fact]
    public async Task Turning_it_off_takes_back_what_was_said_and_says_nothing_more()
    {
        using var reporter = Reporter();
        _now = Playing;
        await reporter.ReportAsync();

        _shares = false;
        await reporter.ReportAsync();
        await reporter.ReportAsync();

        Assert.Equal([Playing, new NowPlayingReportDto(NowPlayingStates.Stopped)], _server.Heard);
    }

    [Fact]
    public async Task A_report_that_did_not_arrive_is_sent_again()
    {
        using var reporter = Reporter();
        _now = Playing;
        await reporter.ReportAsync();
        _now = Paused;
        _server.Answer = HttpStatusCode.ServiceUnavailable;
        await reporter.ReportAsync();

        _server.Answer = HttpStatusCode.NoContent;
        await reporter.ReportAsync();

        Assert.Equal([Playing, Paused, Paused], _server.Heard);
    }
}
