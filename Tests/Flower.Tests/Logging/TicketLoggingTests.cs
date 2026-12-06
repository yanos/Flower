using System;
using System.Collections.Generic;
using System.IO;

using Flower.Logging;
using Flower.Tests.TestSupport;

using Serilog;
using Serilog.Events;
using Serilog.Parsing;

namespace Flower.Tests.Logging;

[Collection("PlatformDataDirectory")]
public class TicketLoggingTests : PinnedDataDirectory
{
    [Theory]
    [InlineData("?ticket=secret")]
    [InlineData("?id=song&ticket=secret&format=raw")]
    [InlineData("?TICKET=secret#fragment")]
    [InlineData("?%74%69%63%6B%65%74=secret")]
    [InlineData("?%54%49%43%4B%45%54=secret")]
    [InlineData("?ticket=secret&ticket=second-secret")]
    public void Full_URLs_are_safe_in_file_and_live_logs_at_verbose_levels(string query)
    {
        var store = new InMemoryLogStore();
        var (logger, path) = AppLogging.Build(store, minimumLevel: LogEventLevel.Verbose,
            categoryOverrides: new Dictionary<string, LogEventLevel> { ["Microsoft"] = LogEventLevel.Verbose });
        using (logger)
        {
            logger.ForContext("SourceContext", "Microsoft.AspNetCore.Hosting.Diagnostics")
                .Information("Request starting {Method} {Url}", "GET", "https://music.example/api/flower/v1/stream" + query);
        }

        var file = File.ReadAllText(path);
        var entry = Assert.Single(store.Snapshot());
        foreach (var message in new[] { file, entry.Message })
        {
            Assert.DoesNotContain("secret", message);
            Assert.Contains("<redacted>", message);
            Assert.Contains("/api/flower/v1/stream", message);
            if (query.Contains("format=raw", StringComparison.Ordinal))
                Assert.Contains("&format=raw", message);
        }
    }

    [Fact]
    public void Literal_URLs_and_nested_exception_URLs_are_redacted_in_every_output_format()
    {
        var store = new InMemoryLogStore();
        var (logger, path) = AppLogging.Build(store);
        using (logger)
        {
            logger.Error(new IOException("Reading https://music.example/stream?ticket=outer-secret",
                    new InvalidOperationException("Retry /stream?id=song&ticket=inner-secret")),
                "Failed https://music.example/stream?ticket=literal-secret");
        }

        var entry = Assert.Single(store.Snapshot());
        Assert.DoesNotContain("secret", entry.Message);
        Assert.DoesNotContain("secret", entry.Exception!);
        Assert.Contains("System.IO.IOException", entry.Exception);
        Assert.Contains("System.InvalidOperationException", entry.Exception);
        Assert.DoesNotContain("secret", File.ReadAllText(path));

        using var output = new StringWriter();
        var formatter = new TicketRedactingTextFormatter("{Message:lj}{NewLine}{Exception}");
        formatter.Format(new LogEvent(DateTimeOffset.Now, LogEventLevel.Error,
            new IOException("/stream?ticket=exception-secret"),
            new MessageTemplateParser().Parse("Opening {Url}"),
            [new LogEventProperty("Url", new ScalarValue("/stream?ticket=property-secret"))]), output);
        Assert.DoesNotContain("secret", output.ToString());
        Assert.Contains("<redacted>", output.ToString());
    }

    [Fact]
    public void Ordinary_URLs_and_diagnostics_are_preserved()
    {
        const string message = "GET https://music.example/library?since=123&limit=50 failed with 503";
        Assert.Equal(message, LogTicketRedactor.Text(message));
    }

    [Fact]
    public void A_log_already_redacted_on_a_device_is_unchanged_when_logged_again()
    {
        const string message = "GET /stream?ticket=<redacted>&id=song";
        Assert.Equal(message, LogTicketRedactor.Text(message));
    }
}
