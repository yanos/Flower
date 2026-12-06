using System.Net;

using Flower.Logging;
using Flower.Server.Tests.TestSupport;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Flower.Server.Tests.Endpoints;

public class TicketLogEndpointTests
{
    [Fact]
    public async Task Verbose_framework_request_logs_do_not_store_stream_tickets()
    {
        await using var fixture = new FlowerServerFixture();
        await using var server = fixture.WithWebHostBuilder(builder =>
            builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics", "Trace"));
        var ticket = Guid.NewGuid().ToString("N");

        await server.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = "/api/flower/v1/stream";
            context.Request.QueryString = new QueryString($"?id=missing&ticket={ticket}");
        }, TestContext.Current.CancellationToken);

        var entries = server.Services.GetRequiredService<InMemoryLogStore>().Snapshot();
        Assert.Contains(entries, entry => entry.SourceContext == "Microsoft.AspNetCore.Hosting.Diagnostics"
            && entry.Message.Contains("Request starting", StringComparison.Ordinal)
            && entry.Message.Contains("ticket=<redacted>", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Message.Contains(ticket, StringComparison.Ordinal)
            || entry.Exception?.Contains(ticket, StringComparison.Ordinal) == true);

        var data = server.Services.GetRequiredService<IConfiguration>()["Flower:DataDirectory"]!;
        var files = Directory.GetFiles(Path.Combine(data, "logs"), "flower-*.log");
        Assert.NotEmpty(files);
        foreach (var path in files)
            Assert.DoesNotContain(ticket, await ReadLiveLogAsync(path));
    }

    // The server's file sink still holds the log open for writing, which Windows
    // refuses to File.ReadAllText's FileShare.Read.
    static async Task<string> ReadLiveLogAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
