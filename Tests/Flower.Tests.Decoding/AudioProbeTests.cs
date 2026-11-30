using System;
using System.IO;

using Flower.Services;
using Flower.Tests.Decoding.Scenarios;

using Xunit;

namespace Flower.Tests.Decoding;

// What the fake probe in the fast suites stands in for: that decoding sees
// what a container's own length hides, and that tags are no part of the audio.
[Trait("Category", "RequiresFfmpeg")]
public sealed class AudioProbeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flower-probe").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Copy(string fixture)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + Path.GetExtension(fixture));
        File.WriteAllBytes(path, Array.Find(Fixture.All, f => f.ResourceName == fixture)!.Bytes());
        return path;
    }

    [Theory]
    [InlineData("sine-44k.flac")]
    [InlineData("sine-44k.mp3")]
    [InlineData("sine-44k-alac.m4a")]
    [InlineData("sine-44k-aac.m4a")]
    public void A_retagged_file_has_the_same_audio(string fixture)
    {
        var path = Copy(fixture);
        var before = new FfmpegAudioProbe().Decode(path)!;

        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Title = new string('x', 5000);
            file.Tag.Comment = "A new comment";
            file.Save();
        }

        Assert.True(before.Length > TimeSpan.FromMilliseconds(200));
        Assert.Equal(before, new FfmpegAudioProbe().Decode(path));
    }

    // The upload is staged under a name that says nothing of what it is.
    [Fact]
    public void A_file_is_decoded_whatever_it_is_called()
    {
        var path = Copy("sine-44k.flac");
        var staged = path + ".part";
        File.Copy(path, staged);

        Assert.Equal(new FfmpegAudioProbe().Decode(path), new FfmpegAudioProbe().Decode(staged));
    }

    [Theory]
    [InlineData("sine-44k.flac")]
    [InlineData("sine-44k.mp3")]
    public void Half_a_file_plays_for_about_half_as_long(string fixture)
    {
        var path = Copy(fixture);
        var whole = new FfmpegAudioProbe().Decode(path)!.Length;
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);

        var half = new FfmpegAudioProbe().Decode(path)!.Length;

        Assert.True(half < whole * 0.8, $"{half} of {whole}");
    }

    [Fact]
    public void Half_a_wav_plays_for_half_of_what_its_header_says()
    {
        var bytes = SyntheticWav.Build(TimeSpan.FromSeconds(10), SyntheticWav.Ramp());
        var path = Path.Combine(_folder, "half.wav");
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
        using (var file = TagLib.File.Create(path))
            Assert.Equal(10, file.Properties.Duration.TotalSeconds, 1.0);

        Assert.Equal(5, new FfmpegAudioProbe().Decode(path)!.Length.TotalSeconds, 0.1);
    }

    [Fact]
    public void What_is_not_audio_plays_for_no_time_at_all()
    {
        var path = Path.Combine(_folder, "noise.flac");
        File.WriteAllBytes(path, new byte[5000]);

        Assert.Equal(TimeSpan.Zero, new FfmpegAudioProbe().Decode(path)!.Length);
    }
}
