using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Flower.Services;

using Xunit;

namespace Flower.Tests.Network;

// The client half of a cover change on the server: one request for every
// album and song, and the streamed lines counted as they arrive.
public class ServerAdminClientCoverArtTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private sealed class LinesHandler(string body) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, byte[] Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson"),
            };
        }
    }

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static ServerAdminClient Client(HttpMessageHandler handler) =>
        new(new HttpClient(handler), new Uri("https://server.test/"), (_, _) => Task.CompletedTask);

    [Fact]
    public async Task A_cover_for_several_ids_is_one_request_counted_line_by_line()
    {
        var handler = new LinesHandler(
            "{\"done\":0,\"total\":3}\n{\"done\":1,\"total\":3}\n{\"done\":2,\"total\":3}\n{\"done\":3,\"total\":3}\n"
            + "{\"done\":3,\"total\":3,\"written\":2}\n");
        var reports = new List<int>();

        var result = await Client(handler).SetCoverArtAsync(
            ["al-1", "song-2"], Png, "image/png", progress: new InlineProgress(reports.Add), ct: TestContext.Current.CancellationToken);

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Contains("ids=al-1%2Csong-2", request.RequestUri!.Query);
        Assert.Equal(Png, body);
        Assert.Equal([0, 1, 2, 3], reports);
        Assert.Equal(2, result.Written);
        Assert.Equal(3, result.Total);
    }

    // A stream cut off before its last line said nothing about how it went.
    [Fact]
    public async Task An_answer_that_stops_before_its_result_is_a_failure()
    {
        var handler = new LinesHandler("{\"done\":0,\"total\":3}\n{\"done\":1,\"total\":3}\n");

        await Assert.ThrowsAsync<ServerAdminException>(
            () => Client(handler).RemoveCoverArtAsync(["al-1"], ct: TestContext.Current.CancellationToken));
    }
}
