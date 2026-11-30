using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

using Microsoft.Extensions.Logging;

namespace Flower.Services;

// A cover pasted from the clipboard, for Paste in both heads' Track Info: a
// copied image file, the image itself (a screenshot, one copied from a browser
// or Photos), or text that is the path or web address of one. The desktop's
// drop targets use EncodePng for an image dragged in as a picture, not a file.
public static class ClipboardArt
{
    public const string MimeType = "image/png";

    // The largest scans the cover sources serve are around 30MB; past this it
    // is some other file.
    private const int MaxBytes = 64 * 1024 * 1024;

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);

    private const string UnreadableFile = "That file couldn't be read.";
    private const string FileIsNoImage = "That file isn't an image format Flower can read.";

    private static readonly HttpClient Http = OnlineLookup.CreateClient();

    // The picture, as the tags take it, or why what was copied gave none.
    public sealed record Pasted(byte[]? Bytes, string? MimeType, string? Problem)
    {
        public static Pasted Failed(string problem) => new(null, null, problem);
    }

    // Null when the clipboard holds nothing that could be a cover. A copied
    // file comes first: the platform may offer its icon as an image beside it
    // and its bare name as text. onDownload is called before a link is fetched.
    public static async Task<Pasted?> ReadAsync(
        IClipboard? clipboard, ILogger logger, Action? onDownload = null, CancellationToken ct = default)
    {
        if (clipboard is null)
            return null;

        var files = await TryAsync(clipboard.TryGetFilesAsync) ?? [];
        try
        {
            if (files.FirstOrDefault() is { } item && await FromFileAsync(item, logger, ct) is { } copied)
                return copied;
        }
        finally
        {
            foreach (var file in files)
                file.Dispose();
        }

        using (var bitmap = await TryAsync(clipboard.TryGetBitmapAsync))
        {
            if (EncodePng(bitmap) is { } png)
                return new Pasted(png, MimeType, null);
        }

        if (files.Length > 0)
            return Pasted.Failed(UnreadableFile);

        return await FromTextAsync(await TryAsync(clipboard.TryGetTextAsync), Http, logger, onDownload, ct);
    }

    // A path or web address, alone on the clipboard; any other text is null.
    public static async Task<Pasted?> FromTextAsync(
        string? text, HttpClient http, ILogger logger, Action? onDownload = null, CancellationToken ct = default)
    {
        var (path, address) = Locate(text);
        if (address is not null)
        {
            onDownload?.Invoke();
            return await DownloadAsync(address, http, logger, ct);
        }
        if (path is null)
            return null;

        try
        {
            var bytes = await Task.Run(async () =>
            {
                await using var stream = File.OpenRead(path);
                return await ReadCappedAsync(stream, ct);
            }, ct);
            return await AsPastedAsync(bytes, FileIsNoImage);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the image file whose path was pasted");
            return Pasted.Failed(UnreadableFile);
        }
    }

    // Quoted is how Windows' Copy as path gives one.
    private static (string? Path, Uri? Address) Locate(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length > 1 && trimmed[0] is '"' or '\'' && trimmed[^1] == trimmed[0])
            trimmed = trimmed[1..^1].Trim();
        if (trimmed.AsSpan().IndexOfAny('\r', '\n') >= 0)
            return (null, null);

        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
            trimmed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), trimmed[2..]);
        // Before it is parsed as a URI: a path may hold a "#" or "%20" of its own.
        if (Path.IsPathFullyQualified(trimmed))
            return (trimmed, null);

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return (null, null);
        if (uri.IsFile)
            return (uri.LocalPath, null);
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? (null, uri) : (null, null);
    }

    private static async Task<Pasted> DownloadAsync(Uri address, HttpClient http, ILogger logger, CancellationToken ct)
    {
        // HttpClient's own timeout stops at the headers here.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DownloadTimeout);
        try
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var bytes = await Task.Run(() => ReadCappedAsync(stream, limit.Token), limit.Token);
            return await AsPastedAsync(bytes, "That link isn't to an image Flower can read.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not download the image whose link was pasted");
            return Pasted.Failed("The image at that link couldn't be downloaded.");
        }
    }

    // Null for a file that cannot be opened, which a phone's sandbox can do to
    // one copied in another app that also copied the image itself.
    private static async Task<Pasted?> FromFileAsync(IStorageItem item, ILogger logger, CancellationToken ct)
    {
        if (item is not IStorageFile file)
            return Pasted.Failed(FileIsNoImage);

        try
        {
            await using var stream = await file.OpenReadAsync();
            var bytes = await Task.Run(() => ReadCappedAsync(stream, ct), ct);
            return await AsPastedAsync(bytes, FileIsNoImage);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the copied image file");
            return null;
        }
    }

    // Null once there is more than any cover.
    private static async Task<byte[]?> ReadCappedAsync(Stream stream, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (copy.Length + read > MaxBytes)
                return null;
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }

    private static async Task<Pasted> AsPastedAsync(byte[]? bytes, string problem) =>
        bytes is not null && await Task.Run(() => AsCover(bytes)) is var (cover, mimeType)
            ? new Pasted(cover, mimeType, null)
            : Pasted.Failed(problem);

    // A format the tags have a name for goes in as it is; anything else Skia
    // can decode goes in as PNG. Null for what is no image.
    public static (byte[] Bytes, string MimeType)? AsCover(byte[] bytes)
    {
        if (LocalAlbumArtReader.MimeTypeForBytes(bytes) is { } mimeType)
            return (bytes, mimeType);

        try
        {
            using var stream = new MemoryStream(bytes);
            using var bitmap = new Bitmap(stream);
            return EncodePng(bitmap) is { } png ? (png, MimeType) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static byte[]? EncodePng(Bitmap? bitmap)
    {
        if (bitmap is null)
            return null;

        try
        {
            using var png = new MemoryStream();
            bitmap.Save(png, PngBitmapEncoderOptions.Default);
            return png.ToArray();
        }
        catch (Exception)
        {
            // An image Skia cannot encode is no image either.
            return null;
        }
    }

    // A clipboard the platform cannot read is the same to the user as an
    // empty one.
    private static async Task<T?> TryAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
