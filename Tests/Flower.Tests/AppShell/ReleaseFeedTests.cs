using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Flower.Services;

using Xunit;

namespace Flower.Tests.AppShell;

// Picking the update from GitHub's releases: the newest build the channel
// offers, by version, and this platform's file out of it. A dev build is a
// file on the one `dev` release, its version read from its name.
public class ReleaseFeedTests
{
    private const string Dmg = "-macos-arm64.dmg";

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string AssetJson(string name, string? digest = null, string? state = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = name,
            ["browser_download_url"] = "https://example.test/" + name,
            ["size"] = 7,
            ["digest"] = digest,
            ["state"] = state,
        });

    private static string Release(string tag, params string[] assets) =>
        $$"""{ "tag_name": "{{tag.TrimStart('!')}}", "draft": {{(tag.StartsWith('!') ? "true" : "false")}}, "assets": [{{string.Join(",", assets)}}] }""";

    // A tag's release with its dmg, as the workflow publishes one.
    private static string Tagged(string tag) =>
        Release(tag, AssetJson($"Flower-{tag.TrimStart('!', 'v')}{Dmg}"));

    private static ReleaseAsset? Newest(UpdateChannel channel, string[] releases, JsonElement? dev = null) =>
        ReleaseFeed.Newest(Json($"[{string.Join(",", releases)}]"), dev, channel, Dmg)?.Asset;

    private static string? NewestTag(UpdateChannel channel, params string[] tags) =>
        Newest(channel, tags.Select(Tagged).ToArray())?.Version;

    [Fact]
    public void Stable_takes_the_newest_release_and_skips_every_pre_release() =>
        Assert.Equal("0.11.0", NewestTag(UpdateChannel.Stable, "v0.12.0-beta.1", "v0.12.0-alpha.3", "v0.11.0", "v0.10.1"));

    [Fact]
    public void Beta_takes_a_beta_newer_than_the_newest_release() =>
        Assert.Equal("0.12.0-beta.2", NewestTag(UpdateChannel.Beta, "v0.12.0-alpha.3", "v0.12.0-beta.2", "v0.12.0-beta.1", "v0.11.0"));

    [Fact]
    public void Beta_takes_the_release_once_it_passes_its_betas() =>
        Assert.Equal("0.12.0", NewestTag(UpdateChannel.Beta, "v0.12.0", "v0.12.0-beta.2", "v0.11.0"));

    [Fact]
    public void Beta_never_takes_another_pre_release_however_new() =>
        Assert.Equal("0.11.0", NewestTag(UpdateChannel.Beta, "v0.13.0-alpha.1", "v0.12.0-rc.1", "v0.11.0"));

    [Fact]
    public void A_fix_to_an_older_line_published_last_is_not_the_newest() =>
        Assert.Equal("0.12.0-beta.1", NewestTag(UpdateChannel.Beta, "v0.11.1", "v0.12.0-beta.1", "v0.11.0"));

    [Fact]
    public void A_draft_is_never_offered() =>
        Assert.Equal("0.11.0", NewestTag(UpdateChannel.Stable, "!v0.12.0", "v0.11.0"));

    [Fact]
    public void Nothing_offered_is_no_release() =>
        Assert.Null(NewestTag(UpdateChannel.Stable, "v0.12.0-beta.1"));

    [Fact]
    public void This_platforms_file_is_the_one_taken()
    {
        var asset = Newest(UpdateChannel.Stable,
        [
            Release("v0.5.0",
                AssetJson("Flower-0.5.0-win-x64-Setup.exe", "sha256:aa"),
                AssetJson("Flower-0.5.0-macos-arm64.dmg", "sha256:bb"),
                AssetJson("Flower.Desktop-0.5.0-full.nupkg", "sha256:cc")),
        ]);

        Assert.Equal(new ReleaseAsset("0.5.0", "Flower-0.5.0-macos-arm64.dmg",
            "https://example.test/Flower-0.5.0-macos-arm64.dmg", 7, "bb"), asset);
    }

    [Fact]
    public void A_release_without_this_platforms_file_is_passed_over() =>
        Assert.Equal("0.5.0", Newest(UpdateChannel.Stable,
            [Release("v0.6.0", AssetJson("Flower-0.6.0-win-x64-Setup.exe")), Tagged("v0.5.0")])?.Version);

    // Dev builds as MinVer versions master between two tags.
    private static readonly JsonElement DevRelease = Json(Release("dev",
        AssetJson("Flower-0.12.0-beta.7.9-macos-arm64.dmg"),
        AssetJson("Flower-0.12.0-beta.7.10-macos-arm64.dmg"),
        AssetJson("Flower-0.12.0-beta.7.11-macos-arm64.dmg", state: "starter"),
        AssetJson("Flower-0.12.0-beta.7.12-win-x64-Setup.exe")));

    [Fact]
    public void Dev_takes_the_newest_whole_build_for_this_platform() =>
        Assert.Equal("0.12.0-beta.7.10", Newest(UpdateChannel.Dev, [Tagged("v0.12.0-beta.7")], DevRelease)?.Version);

    [Theory]
    [InlineData("v0.12.0-beta.8")]
    [InlineData("v0.12.0")]
    public void Dev_takes_a_tagged_build_that_has_passed_it(string tag) =>
        Assert.Equal(tag[1..], Newest(UpdateChannel.Dev, [Tagged(tag)], DevRelease)?.Version);

    [Fact]
    public void Dev_with_no_dev_build_published_takes_betas() =>
        Assert.Equal("0.12.0-beta.7", Newest(UpdateChannel.Dev, [Tagged("v0.12.0-beta.7"), Tagged("v0.11.0")])?.Version);

    [Theory]
    [InlineData(UpdateChannel.Stable)]
    [InlineData(UpdateChannel.Beta)]
    public void No_other_channel_takes_a_dev_build(UpdateChannel channel) =>
        Assert.Equal("0.11.0", Newest(channel, [Release("dev", AssetJson("Flower-0.13.0-macos-arm64.dmg")), Tagged("v0.11.0")], DevRelease)?.Version);
}
