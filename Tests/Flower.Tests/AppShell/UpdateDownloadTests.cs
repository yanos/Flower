using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Flower.Services;

using Xunit;

namespace Flower.Tests.AppShell;

// What an update downloads is run next, so only exactly what GitHub lists is
// kept.
public sealed class UpdateDownloadTests : IDisposable
{
    private static readonly byte[] Published = [1, 2, 3, 4, 5];

    private readonly string _path = Path.Combine(Path.GetTempPath(), "flower-update-test-" + Guid.NewGuid());

    public void Dispose() => File.Delete(_path);

    private sealed class Serves(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    private Task FetchAsync(byte[] served, bool hashed = true) => UpdateDownload.FetchAsync(
        new HttpClient(new Serves(served)),
        new ReleaseAsset("1.0.0", "Flower.dmg", "https://example.test/Flower.dmg", Published.Length,
            hashed ? Convert.ToHexString(SHA256.HashData(Published)).ToLowerInvariant() : null),
        _path, ct: TestContext.Current.CancellationToken);

    [Fact]
    public async Task What_was_published_is_kept()
    {
        await FetchAsync(Published);
        Assert.Equal(Published, await File.ReadAllBytesAsync(_path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3, 4, 6 })]
    [InlineData(new byte[] { 1, 2, 3, 4 })]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6 })]
    public async Task Anything_else_is_refused_and_deleted(byte[] served)
    {
        await Assert.ThrowsAsync<UpdateFailedException>(() => FetchAsync(served));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public async Task A_file_with_no_published_hash_is_refused() =>
        await Assert.ThrowsAsync<UpdateFailedException>(() => FetchAsync(Published, hashed: false));
}
