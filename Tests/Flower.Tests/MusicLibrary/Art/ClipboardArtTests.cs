using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Flower.Services;
using Flower.Tests.TestSupport;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.MusicLibrary.Art;

// Text pasted as a cover: the path or web address of an image.
public sealed class ClipboardArtTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flower-clipboard-art").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly byte[] Png = SyntheticPng.Build(4, 3);

    [Theory]
    [InlineData("{0}")]
    [InlineData("  {0}\n")]
    [InlineData("\"{0}\"")]
    public async Task A_path_gives_the_file(string format)
    {
        var path = Path.Combine(_folder, "Cover #1 100%25.png");
        File.WriteAllBytes(path, Png);

        var pasted = await PasteAsync(string.Format(format, path));

        Assert.Equal(Png, pasted!.Bytes);
        Assert.Equal("image/png", pasted.MimeType);
    }

    [Fact]
    public async Task A_file_address_gives_the_file()
    {
        var path = Path.Combine(_folder, "my cover.png");
        File.WriteAllBytes(path, Png);

        Assert.Equal(Png, (await PasteAsync(new Uri(path).AbsoluteUri))!.Bytes);
    }

    // Named by its bytes: neither the link's extension nor what the site calls
    // it is asked.
    [Fact]
    public async Task A_link_gives_the_image_it_leads_to()
    {
        var site = new Site(HttpStatusCode.OK, Png);
        var downloads = 0;

        var pasted = await PasteAsync("https://covers.test/a.jpg?size=big", site, () => downloads++);

        Assert.Equal(Png, pasted!.Bytes);
        Assert.Equal("image/png", pasted.MimeType);
        Assert.Equal("https://covers.test/a.jpg?size=big", site.Asked?.AbsoluteUri);
        Assert.Equal(1, downloads);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_link_to_no_image_says_why(HttpStatusCode status)
    {
        var pasted = await PasteAsync("https://covers.test/page", new Site(status, "<html>a page</html>"u8.ToArray()));

        Assert.Null(pasted!.Bytes);
        Assert.NotNull(pasted.Problem);
    }

    [Fact]
    public async Task A_path_to_no_image_says_why()
    {
        var notes = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(notes, "not a cover at all");

        foreach (var path in new[] { notes, _folder, Path.Combine(_folder, "gone.png") })
        {
            var pasted = await PasteAsync(path);
            Assert.Null(pasted!.Bytes);
            Assert.NotNull(pasted.Problem);
        }
    }

    // What names no one place is the same as nothing copied, and asks no site.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\"")]
    [InlineData("cover.png")]
    [InlineData("some words about a cover")]
    [InlineData("ftp://covers.test/a.png")]
    [InlineData("https://covers.test/a.png\nhttps://covers.test/b.png")]
    public async Task Other_text_is_nothing_to_paste(string? text)
    {
        var site = new Site(HttpStatusCode.OK, Png);

        Assert.Null(await PasteAsync(text, site));
        Assert.Null(site.Asked);
    }

    [Fact]
    public async Task A_download_stops_when_the_paste_is_dropped()
    {
        using var dropped = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClipboardArt.FromTextAsync(
            "https://covers.test/a.png", new HttpClient(new Site(HttpStatusCode.OK, Png)), NullLogger.Instance,
            dropped.Cancel, dropped.Token));
    }

    private static Task<ClipboardArt.Pasted?> PasteAsync(string? text, Site? site = null, Action? onDownload = null) =>
        ClipboardArt.FromTextAsync(text, new HttpClient(site ?? new Site(HttpStatusCode.NotFound, [])),
            NullLogger.Instance, onDownload);

    private sealed class Site(HttpStatusCode status, byte[] body) : HttpMessageHandler
    {
        public Uri? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Asked = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
        }
    }
}
