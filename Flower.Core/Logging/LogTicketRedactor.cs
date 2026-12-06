using System;
using System.Text.RegularExpressions;

namespace Flower.Logging;

// A stream ticket is a bearer credential, even when an exception or the HTTP
// framework (rather than Flower) prints its URL. Keep the route and other
// parameters useful for diagnosis, but never persist the ticket's value.
public static class LogTicketRedactor
{
    // ASP.NET accepts case-insensitive and percent-encoded query keys. Match
    // those spellings too, including repeated ticket parameters in one URL.
    private static readonly Regex Parameter = new(
        @"(?<key>(?:[?&]|^)(?<name>[^?&=\s""'<>]+)=)[^&#\s""'<>)]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Text(string text) =>
        Parameter.Replace(text, match =>
            Uri.UnescapeDataString(match.Groups["name"].Value).Equals("ticket", StringComparison.OrdinalIgnoreCase)
                ? match.Groups["key"].Value + "<redacted>"
                : match.Value);
}
