using System;
using System.Text.Json.Serialization;

namespace Flower.Services;

// POST /api/flower/v1/now-playing - what a device is playing, for the server's
// administrators to see (AdminDeviceDto.NowPlaying). Sent when a song starts,
// pauses or stops, and again every RepeatEvery while one plays: a server that
// stops hearing it takes the device to have gone. State is one of
// NowPlayingStates.
public sealed record NowPlayingReportDto(string State, string? Title = null, string? Artist = null)
{
    public const string Path = "/api/flower/v1/now-playing";

    public static readonly TimeSpan RepeatEvery = TimeSpan.FromMinutes(1);
}

public static class NowPlayingStates
{
    public const string Playing = "Playing";
    public const string Paused = "Paused";
    public const string Stopped = "Stopped";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(NowPlayingReportDto))]
public partial class NowPlayingJsonContext : JsonSerializerContext;
