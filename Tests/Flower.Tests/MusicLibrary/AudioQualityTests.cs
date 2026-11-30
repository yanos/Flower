using Flower.Services;

namespace Flower.Tests.MusicLibrary;

public class AudioQualityTests
{
    private static AudioQuality Lossless(int bits, int rate) => new("FLAC", true, bits, rate, 900);
    private static AudioQuality Lossy(int bitrate) => new("MP3", false, 0, 44100, bitrate);

    [Fact]
    public void Lossy_is_worse_than_lossless_whatever_its_bitrate()
    {
        Assert.True(Lossy(320).IsWorseThan(Lossless(16, 44100)));
        Assert.False(Lossless(16, 44100).IsWorseThan(Lossy(320)));
    }

    [Fact]
    public void Lossless_is_ordered_by_depth_and_then_by_rate()
    {
        Assert.True(Lossless(16, 96000).IsWorseThan(Lossless(24, 44100)));
        Assert.True(Lossless(24, 44100).IsWorseThan(Lossless(24, 96000)));
        Assert.False(Lossless(24, 96000).IsWorseThan(Lossless(24, 96000)));
    }

    // A retag moves a computed bitrate by a little.
    [Fact]
    public void Lossy_is_ordered_by_bitrate_give_or_take_a_little()
    {
        Assert.True(Lossy(192).IsWorseThan(Lossy(320)));
        Assert.False(Lossy(245).IsWorseThan(Lossy(250)));
    }

    [Fact]
    public void What_is_not_known_is_not_worse()
    {
        Assert.False(Lossy(0).IsWorseThan(Lossy(320)));
        Assert.False(Lossless(0, 0).IsWorseThan(Lossless(24, 96000)));
    }

    [Theory]
    [InlineData("MPEG-4 Audio (alac)", 16, true)]
    [InlineData("MPEG-4 Audio (mp4a)", 0, false)]
    public void An_m4a_is_lossless_only_when_it_holds_alac(string codec, int bits, bool lossless)
    {
        var quality = AudioQuality.Of(new Flower.Models.Track { Path = "/a.m4a", Codec = codec, BitsPerSample = bits });

        Assert.Equal(lossless, quality.IsLossless);
    }
}
