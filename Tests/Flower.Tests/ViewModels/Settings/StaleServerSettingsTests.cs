using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Flower.Services;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

// A server's settings page left open while another administrator changes the
// same server: saving one setting used to put every other one back.
public class StaleServerSettingsTests
{
    private sealed class SettingsHandler : HttpMessageHandler
    {
        public List<JsonObject> Saved { get; } = [];

        private readonly JsonObject _settings = (JsonObject)JsonNode.Parse("""
            {
              "alias": "Home", "advertisedHost": "", "advertiseOnLan": true, "trustTailscaleRange": true,
              "allowedCidrs": [], "libraryPaths": ["/music"], "pathPolicy": { "defaultIgnoresCase": true, "roots": [], "rootParents": [] },
              "integrateWithITunes": false, "syncPlayCountFromITunes": false, "syncDateAddedFromITunes": false,
              "iTunesLibraryDescription": "", "dataDirectory": "/data", "allowPublicAccess": true, "addresses": []
            }
            """)!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/settings", StringComparison.Ordinal))
                return Answer("[]"); // the lists of devices and removed songs

            if (request.Method == HttpMethod.Put)
                Saved.Add((JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
            return Answer(_settings.ToJsonString());
        }

        private static HttpResponseMessage Answer(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    [Fact]
    public async Task Saving_sends_only_what_was_changed_on_this_page()
    {
        var handler = new SettingsHandler();
        var client = new ServerAdminClient(new HttpClient(handler), new Uri("https://server.test/"), (_, _) => Task.CompletedTask);
        var viewModel = new SettingsViewModel(new RemoteServerSettingsBackend(client));
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal("Home", viewModel.Alias);

        viewModel.Alias = "Den";
        await viewModel.SaveAsync(TestContext.Current.CancellationToken);

        var sent = Assert.Single(handler.Saved);
        Assert.Equal("Den", (string?)sent["alias"]);
        foreach (var (name, value) in sent)
            Assert.True(name == "alias" || value == null, $"{name} was sent as {value}");
    }

    [Fact]
    public async Task Turning_internet_access_off_is_sent()
    {
        var handler = new SettingsHandler();
        var client = new ServerAdminClient(new HttpClient(handler), new Uri("https://server.test/"), (_, _) => Task.CompletedTask);
        var viewModel = new SettingsViewModel(new RemoteServerSettingsBackend(client));
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);

        viewModel.AllowPublicAccess = false;
        await viewModel.SaveAsync(TestContext.Current.CancellationToken);

        Assert.False((bool?)Assert.Single(handler.Saved)["allowPublicAccess"]);
    }
}
