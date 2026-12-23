using System;

namespace Flower.Services;

// Times and lengths of time as a sentence says them.
public static class SpokenTime
{
    // "just now", "8 min ago", "2 hours ago", or the date once a week old.
    public static string Ago(DateTimeOffset at, DateTimeOffset now) => (now - at) switch
    {
        { TotalSeconds: < 60 } => "just now",
        { TotalMinutes: < 60 } ago => $"{(int)ago.TotalMinutes} min ago",
        { TotalHours: < 24 } ago => $"{Count((int)ago.TotalHours, "hour")} ago",
        { TotalDays: < 7 } ago => $"{Count((int)ago.TotalDays, "day")} ago",
        _ => at.LocalDateTime.ToString("d"),
    };

    // "today at 06:00", "yesterday at 06:00", or the date and time.
    public static string On(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.LocalDateTime;
        return (now.LocalDateTime.Date - local.Date).Days switch
        {
            0 => $"today at {local:t}",
            1 => $"yesterday at {local:t}",
            _ => local.ToString("g"),
        };
    }

    // "less than a minute", "12 min", "5 hours", "3 days".
    public static string Length(TimeSpan length) => length switch
    {
        { TotalSeconds: < 60 } => "less than a minute",
        { TotalMinutes: < 60 } => $"{(int)length.TotalMinutes} min",
        { TotalHours: < 24 } => Count((int)length.TotalHours, "hour"),
        _ => Count((int)length.TotalDays, "day"),
    };

    private static string Count(int count, string unit) => count == 1 ? $"1 {unit}" : $"{count} {unit}s";
}
