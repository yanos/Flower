using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using Flower.Persistence;
using Flower.Server.Services;
using Flower.Services;

using Flower.Server.Tests.TestSupport;

namespace Flower.Server.Tests.Endpoints;

// Updating and restarting the server from an administrator's app, against a
// GitHub that is a handler and a process that only says it was replaced. Each
// test has its own server: these end with it stopping.
public sealed class ServerUpdateEndpointTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly FlowerServerFixture _server = new() { OwnVersion = "0.0.1" };
    private DeviceSigningKey _admin = null!;

    public async ValueTask InitializeAsync()
    {
        await _server.InitializeAsync();
        _admin = await DeviceAsync(isAdmin: true);
    }

    public async ValueTask DisposeAsync()
    {
        _admin.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<DeviceSigningKey> DeviceAsync(bool isAdmin)
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdsa.ExportParameters(false).Q;
        var device = new DeviceSigningKey(ecdsa, [0x04, .. q.X!, .. q.Y!]);
        await _server.Services.GetRequiredService<TrustedPeerStore>()
            .ApproveAsync(device.Fingerprint, "Device", device.PublicKeyBase64, isAdmin);
        return device;
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(
        string method, string path, (string Key, string Value)? query = null, DeviceSigningKey? device = null)
    {
        device ??= _admin;
        var identity = new List<(string Key, string Value)>
        {
            ("X-Flower-Fingerprint", device.Fingerprint),
            ("X-Flower-PublicKey", device.PublicKeyBase64),
        };
        IEnumerable<(string, string)> signed = query is { } pair ? [pair, .. identity] : identity;
        var (signature, timestamp, nonce) = device.Sign(method, path, signed, []);

        var context = await _server.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            if (query is { } q)
                c.Request.QueryString = new QueryString($"?{q.Key}={q.Value}");
            c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.50");
            foreach (var (key, value) in identity)
                c.Request.Headers[key] = value;
            c.Request.Headers["X-Flower-Signature"] = signature;
            c.Request.Headers["X-Flower-Timestamp"] = timestamp;
            c.Request.Headers["X-Flower-Nonce"] = nonce;
        });
        using var reader = new StreamReader(context.Response.Body);
        return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private async Task<ServerUpdateDto> OkAsync(string method, string path, (string, string)? query = null)
    {
        var (status, body) = await SendAsync(method, path, query);
        Assert.Equal(HttpStatusCode.OK, status);
        return JsonSerializer.Deserialize<ServerUpdateDto>(body, Json)!;
    }

    // This very build, as the release publishes one.
    private static byte[] Package(bool withServer = true)
    {
        var folder = Directory.CreateTempSubdirectory("flower-package-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "appsettings.json"), "{}");
            if (withServer)
                File.Copy(typeof(Program).Assembly.Location, Path.Combine(folder, InstalledUpdate.ServerDllName));

            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                TarFile.CreateFromDirectory(folder, gzip, includeBaseDirectory: false);
            return packed.ToArray();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private void Publish(byte[] package, string? digest = null, string? tag = null)
    {
        var version = tag ?? AppVersion.Display;
        var release = JsonSerializer.Serialize(new
        {
            tag_name = ReleaseFeed.DevTag,
            assets = new[]
            {
                new
                {
                    name = $"Flower-{version}{ServerUpdates.AssetSuffix}",
                    browser_download_url = "https://example.test/package",
                    size = package.Length,
                    digest = "sha256:" + (digest ?? Convert.ToHexString(SHA256.HashData(package))),
                },
            },
        });
        _server.Online = request => request.RequestUri!.AbsolutePath switch
        {
            "/package" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) },
            var path when path.EndsWith("/tags/dev") => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release) },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") },
        };
    }

    private async Task InstallAsync()
    {
        await OkAsync("POST", "/api/admin/update/install");
        await _server.Services.GetRequiredService<ServerUpdates>().Installing.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    private Task<string?> RelaunchedAsync() =>
        _server.Process.Relaunched.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Picking_a_channel_offers_what_it_has()
    {
        Publish(Package());
        Assert.Null((await OkAsync("POST", "/api/admin/update/check")).Available);

        var status = await OkAsync("POST", "/api/admin/update/channel", ("channel", "Dev"));

        Assert.Equal("Dev", status.Channel);
        Assert.Equal(AppVersion.Display, status.Available);
        Assert.Equal("Dev", (await OkAsync("GET", "/api/admin/update")).Channel);
    }

    [Fact]
    public async Task A_channel_that_does_not_exist_is_refused() =>
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync("POST", "/api/admin/update/channel", ("channel", "Nightly"))).Status);

    [Fact]
    public async Task Installing_puts_the_build_in_place_backs_up_and_restarts_into_it()
    {
        Publish(Package());
        await OkAsync("POST", "/api/admin/update/channel", ("channel", "Dev"));
        var installed = _server.Services.GetRequiredService<InstalledUpdate>();

        await InstallAsync();

        var dll = Path.Combine(installed.FolderFor(AppVersion.Display), InstalledUpdate.ServerDllName);
        Assert.Equal(dll, await RelaunchedAsync());
        Assert.True(File.Exists(dll));
        Assert.True(File.Exists(installed.DatabaseBackup));
        // Nothing of the download left.
        Assert.Equal([AppVersion.Display], Directory.GetDirectories(installed.Root).Select(Path.GetFileName));
        Assert.False(File.Exists(Path.Combine(installed.Root, "package.tar.gz")));
    }

    [Fact]
    public async Task A_package_that_is_not_what_github_lists_is_not_installed()
    {
        Publish(Package(), digest: new string('0', 64));
        await OkAsync("POST", "/api/admin/update/channel", ("channel", "Dev"));

        await InstallAsync();

        await AssertNotInstalledAsync();
    }

    [Fact]
    public async Task Nor_is_one_with_no_server_in_it()
    {
        Publish(Package(withServer: false));
        await OkAsync("POST", "/api/admin/update/channel", ("channel", "Dev"));

        await InstallAsync();

        await AssertNotInstalledAsync();
    }

    [Fact]
    public async Task Nor_is_one_that_is_another_version_than_it_says()
    {
        Publish(Package(), tag: "999.0.0");
        await OkAsync("POST", "/api/admin/update/channel", ("channel", "Dev"));

        await InstallAsync();

        await AssertNotInstalledAsync();
    }

    private async Task AssertNotInstalledAsync()
    {
        var status = await OkAsync("GET", "/api/admin/update");
        Assert.Equal(ServerUpdateStates.Failed, status.State);
        Assert.NotNull(status.Error);
        Assert.False(_server.Process.Relaunched.IsCompleted);
        var root = _server.Services.GetRequiredService<InstalledUpdate>().Root;
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public async Task A_server_built_from_source_says_why_it_cannot_and_does_not()
    {
        await using var source = new FlowerServerFixture { UpdateSupport = ServerUpdateSupport.ForThisBuild() };
        await source.InitializeAsync();

        var updates = source.Services.GetRequiredService<ServerUpdates>();

        Assert.NotNull(updates.Describe(null).CannotInstallReason);
        Assert.False(updates.TryStartInstall());
    }

    [Fact]
    public async Task Restarting_replaces_the_process_with_the_same_build()
    {
        await OkAsync("POST", "/api/admin/restart");
        Assert.Null(await RelaunchedAsync());
    }

    [Theory]
    [InlineData("/api/admin/restart")]
    [InlineData("/api/admin/update/install")]
    public async Task A_listener_can_do_neither(string path)
    {
        using var listener = await DeviceAsync(isAdmin: false);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync("POST", path, device: listener)).Status);
        Assert.False(_server.Process.Relaunched.IsCompleted);
    }
}
