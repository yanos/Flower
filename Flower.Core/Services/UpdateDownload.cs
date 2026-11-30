using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Flower.Services
{
    // An update that could not be installed, with a message meant to be shown.
    public sealed class UpdateFailedException(string message, Exception? inner = null) : Exception(message, inner);

    // Fetches a release's file and holds it to the size and SHA-256 GitHub
    // lists for it. What it fetches is about to be run, so a file GitHub
    // lists no hash for is refused rather than trusted.
    public static class UpdateDownload
    {
        // Between one read and the next. The whole download has no limit: a
        // slow line is not a failure, a silent one is.
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

        public static async Task FetchAsync(
            HttpClient http, ReleaseAsset asset, string path, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            if (asset.Sha256 is null || asset.Size <= 0)
                throw new UpdateFailedException($"GitHub lists no checksum for {asset.Name}, so it was not installed.");

            try
            {
                var hash = await CopyAsync(http, asset, path, progress, ct);
                if (!string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateFailedException($"{asset.Name} did not arrive as published, so it was not installed.");
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }

        private static async Task<string> CopyAsync(
            HttpClient http, ReleaseAsset asset, string path, IProgress<double>? progress, CancellationToken ct)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallTimeout);

            try
            {
                // The client's own timeout covers only up to the headers here.
                using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                response.EnsureSuccessStatusCode();

                await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
                await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long done = 0;
                while (true)
                {
                    stall.CancelAfter(StallTimeout);
                    var read = await source.ReadAsync(buffer, stall.Token);
                    if (read == 0)
                        break;

                    done += read;
                    if (done > asset.Size)
                        throw new UpdateFailedException($"{asset.Name} is larger than published, so it was not installed.");
                    sha.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                    progress?.Report((double)done / asset.Size);
                }

                return Convert.ToHexString(sha.GetHashAndReset());
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new UpdateFailedException("The download stopped. Try again.", ex);
            }
        }
    }
}
