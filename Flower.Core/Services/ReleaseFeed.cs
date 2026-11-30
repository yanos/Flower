using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Flower.Services
{
    // One file of a GitHub release: the version it carries, and what is needed
    // to fetch it and hold it to what GitHub says it is (UpdateDownload).
    public sealed record ReleaseAsset(string Version, string Name, string Url, long Size, string? Sha256);

    // The newest build an update channel offers, read from GitHub's releases.
    // Shared by the Mac, by Velopack's source on the other two desktops, and
    // by the server.
    //
    // Not `releases/latest`, which only ever names the newest stable release
    // and so cannot serve the other channels. Read with JsonDocument rather
    // than a serializer, because the heads this runs in are trimmed.
    public sealed class ReleaseFeed(HttpClient http, string repository = ReleaseFeed.Repository)
    {
        public const string Repository = "yanos/Flower";

        // The one release dev builds are published to
        // (scripts/publish-dev-build.py). Its tag never moves and is not a
        // version, so the other channels, and MinVer, pass over it; which
        // build it holds is in its files' names.
        public const string DevTag = "dev";

        // GitHub's largest page. The list comes newest first, so a channel's
        // release is missed only behind a hundred newer ones it skips.
        public const int ListedReleases = 100;

        // GitHub refuses an API request with no User-Agent.
        public static HttpClient CreateClient(HttpMessageHandler? handler = null)
        {
            var http = handler is null ? new HttpClient() : new HttpClient(handler);
            http.Timeout = TimeSpan.FromSeconds(30);
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Flower", AppVersion.Display));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return http;
        }

        // The newest file ending in `assetSuffix` that `channel` offers, or
        // null when nothing does. Throws when it cannot tell.
        public async Task<ReleaseAsset?> NewestAsync(UpdateChannel channel, string assetSuffix, CancellationToken ct = default) =>
            (await NewestReleaseAsync(channel, assetSuffix, ct))?.Asset;

        // The same, with the release it belongs to, for Velopack, which reads
        // the release's other files too.
        public async Task<(ReleaseAsset Asset, JsonElement Release)?> NewestReleaseAsync(
            UpdateChannel channel, string assetSuffix, CancellationToken ct = default)
        {
            var releases = await GetAsync($"releases?per_page={ListedReleases}", ct);
            JsonElement? dev = channel == UpdateChannel.Dev ? await GetAsync($"releases/tags/{DevTag}", ct) : null;
            return Newest(releases, dev, channel, assetSuffix);
        }

        // No release at all yet is null, not a failure.
        private async Task<JsonElement?> GetAsync(string path, CancellationToken ct)
        {
            using var response = await http.GetAsync($"https://api.github.com/repos/{repository}/{path}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();

            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            return document.RootElement.Clone();
        }

        // By version rather than by date, so a fix to an older line published
        // after a newer one is not taken for the newest. A release without
        // the file is passed over: its build for this platform does not exist.
        public static (ReleaseAsset Asset, JsonElement Release)? Newest(
            JsonElement? releases, JsonElement? dev, UpdateChannel channel, string assetSuffix)
        {
            (ReleaseAsset Asset, JsonElement Release)? best = null;

            void Consider(ReleaseAsset asset, JsonElement release)
            {
                if (best is null || ReleaseVersion.IsNewer(asset.Version, best.Value.Asset.Version))
                    best = (asset, release);
            }

            if (releases is { ValueKind: JsonValueKind.Array } list)
            {
                foreach (var release in list.EnumerateArray())
                {
                    // Drafts are never listed without a token, but are skipped anyway.
                    if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                        continue;
                    if (Text(release, "tag_name") is not { } tag || !channel.Offers(tag))
                        continue;

                    foreach (var asset in Assets(release, assetSuffix))
                    {
                        Consider(asset with { Version = tag.TrimStart('v', 'V') }, release);
                        break;
                    }
                }
            }

            // Dev builds keep the last few, so every file is a candidate.
            if (channel == UpdateChannel.Dev && dev is { ValueKind: JsonValueKind.Object } devRelease)
            {
                foreach (var asset in Assets(devRelease, assetSuffix))
                {
                    if (ReleaseVersion.TryGetPreRelease(asset.Version, out _))
                        Consider(asset, devRelease);
                }
            }

            return best;
        }

        // A release's files ending in `suffix`, the version read from the
        // name: Flower-<version><suffix>, what scripts/package-*.sh write.
        private static IEnumerable<ReleaseAsset> Assets(JsonElement release, string suffix)
        {
            const string prefix = "Flower-";
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                yield break;

            foreach (var asset in assets.EnumerateArray())
            {
                if (Text(asset, "name") is not { } name
                    || !name.StartsWith(prefix, StringComparison.Ordinal)
                    || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    || name.Length <= prefix.Length + suffix.Length
                    || Text(asset, "browser_download_url") is not { } url)
                    continue;

                // "uploaded" once it is whole; one still arriving is "starter".
                if (Text(asset, "state") is { } state && state != "uploaded")
                    continue;

                var digest = Text(asset, "digest");
                yield return new ReleaseAsset(
                    name[prefix.Length..^suffix.Length],
                    name,
                    url,
                    asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0,
                    digest?.StartsWith("sha256:", StringComparison.Ordinal) == true ? digest["sha256:".Length..] : null);
            }
        }

        private static string? Text(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
