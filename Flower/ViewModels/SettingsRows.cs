using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

using Flower.Services;

using Material.Icons;

namespace Flower.ViewModels;

// The row types the Settings and server pages bind to, whichever
// ISettingsBackend produced them.

// One row in the library-folders list. SongCount is how many of the library's
// current tracks live under Path, so a user can tell at a glance whether a folder
// actually contributed anything to the scan. Negative means "not counted" - the
// remote/server backend has no cheap way to attribute a track to a folder without
// pulling the whole catalog over the wire, and a wrong count is worse than none.
//
// IsFlowers marks a folder Flower scans without it being a library folder - a
// paired server's - which is shown and cannot be removed.
public sealed record LibraryPathRow(string Path, int SongCount, bool IsFlowers = false)
{
    public bool HasSongCount => SongCount >= 0;
    public string SongCountDisplay => SongCount switch
    {
        < 0 => "",
        1 => "1 song",
        _ => $"{SongCount:N0} songs",
    };
}

// One file in the Library tab's "Removed Songs": removed from the library with
// its file kept, and so left out of every scan until it is restored (see
// Library.ExcludedPaths). Shown by its whole path, which may be the
// server's rather than this machine's.
//
// Or a file set aside when its song's was replaced (Library.ReplacedFiles):
// ReplacedTitle and ReplacedQuality say whose and which.
public sealed record RemovedFileRow(
    string Path, DateTimeOffset RemovedAt, bool StillOnDisk, string? ReplacedTitle = null, string? ReplacedQuality = null)
{
    public bool IsReplaced => ReplacedTitle != null;

    private string What => IsReplaced ? "Replaced" : "Removed";
    private string ReplacedNote => IsReplaced ? $" · old file of “{ReplacedTitle}” ({ReplacedQuality})" : "";

    // The line under the path: when it went, which reads down the list as a
    // column of dates, and the note when the file is gone already.
    public string Detail => StillOnDisk
        ? $"{What} {RemovedAt.LocalDateTime:g}{ReplacedNote}"
        : $"{What} {RemovedAt.LocalDateTime:g}{ReplacedNote} · no longer on disk, restoring only clears it from this list";
}

// Extends ViewModelBase (not a plain record) for IsConfirmingForget alone - the
// inline "Forget?" state below needs to notify. Alias is the name the peer
// reported for itself at pairing time and is shown as-is: the roster only ever
// renders against a server, which has no alias override to write.
public sealed class TrustedPeerRow : ViewModelBase
{
    public required string Fingerprint { get; init; }

    public required string Alias { get; init; }

    public required DateTimeOffset ApprovedAt { get; init; }

    public bool IsAdmin { get => _isAdmin; set => SetProperty(ref _isAdmin, value); }
    private bool _isAdmin;

    // This very device, which its server does not let forget itself.
    public bool IsThisDevice { get; init; }
    public bool CanForget => !IsThisDevice;

    // When the server last let a request from this device in. What tells two
    // rows with one name apart: a reinstalled app pairs again under a new key,
    // and its old row stays behind.
    public DateTimeOffset? LastSeenAt
    {
        get => _lastSeenAt;
        set
        {
            _lastSeenAt = value;
            OnPropertyChanged(nameof(LastSeenDisplay));
        }
    }
    private DateTimeOffset? _lastSeenAt;

    public string LastSeenDisplay => IsThisDevice ? "Connected"
        : LastSeenAt is { } seen ? $"Seen {SpokenTime.Ago(seen, DateTimeOffset.Now)}" : "Not seen yet";

    // Whether this device has pushed a log to the server, which decides
    // whether it is listed on the Logs tab.
    public bool HasLog { get; set; }

    // What it last said it plays, while that holds.
    public AdminNowPlayingDto? NowPlaying
    {
        get => _nowPlaying;
        set
        {
            if (!SetProperty(ref _nowPlaying, value))
                return;
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(SongDisplay));
        }
    }
    private AdminNowPlayingDto? _nowPlaying;

    public bool IsPlaying => NowPlaying?.State == NowPlayingStates.Playing;
    public bool IsPaused => NowPlaying?.State == NowPlayingStates.Paused;
    public bool IsIdle => !IsPlaying && !IsPaused;

    public string? SongDisplay => NowPlaying is not { Title: { Length: > 0 } title } playing ? null
        : playing.Artist is { Length: > 0 } artist ? $"{title} · {artist}" : title;

    // The server knows a device's name and nothing else about it, so the name
    // is what says which picture to draw.
    public MaterialIconKind Icon
    {
        get
        {
            bool Says(params string[] words) => Array.Exists(words, w => Alias.Contains(w, StringComparison.OrdinalIgnoreCase));
            return Says("iphone", "phone", "pixel", "galaxy") ? MaterialIconKind.Cellphone
                : Says("ipad", "tablet") ? MaterialIconKind.Tablet
                : Says("browser", "chrome", "safari", "firefox", "edge") ? MaterialIconKind.Web
                : Says("mac", "laptop", "book", "thinkpad") ? MaterialIconKind.Laptop
                : IsThisDevice ? MaterialIconKind.Laptop
                : MaterialIconKind.Devices;
        }
    }

    // Takes in what a later look at the same device found, so a poll does not
    // replace the row under somebody answering its Forget.
    public void Update(TrustedPeerRow fresh)
    {
        IsAdmin = fresh.IsAdmin;
        LastSeenAt = fresh.LastSeenAt;
        HasLog = fresh.HasLog;
        NowPlaying = fresh.NowPlaying;
    }

    // Set while this row is asking "forget this device?" in place. An inline
    // confirmation rather than a modal: this list is rendered both in a desktop
    // window and in the browser, where Avalonia is single-view and there is no
    // Window to own a dialog at all (which is what used to make Forget silently
    // do nothing outside a window).
    private bool _isConfirmingForget;
    public bool IsConfirmingForget
    {
        get => _isConfirmingForget;
        set
        {
            if (SetProperty(ref _isConfirmingForget, value))
                OnPropertyChanged(nameof(IsNotConfirmingForget));
        }
    }

    public bool IsNotConfirmingForget => !_isConfirmingForget;
}

// One row in the Logs tab's list of whose log to read: the server itself, or a
// device on its roster. A null Fingerprint is the server - it answers its own
// admin route rather than one keyed by fingerprint, and it is the row the tab
// lands on.
// Detail is the line under the name; see TrustedPeerRow.LastSeenDisplay for why
// a device's row needs one.
public sealed record LogSourceRow(string Name, string? Fingerprint, string? Detail = null);

// Where an address reaches the server from.
public enum ServerAddressKind
{
    LocalNetwork,
    Tailscale,
    Internet,
}

// What an address is written as, in the order they are listed.
public enum ServerAddressForm
{
    Name,
    IPv4,
    IPv6,
}

// The server's addresses of one form, nearest network first.
public sealed record ServerAddressGroup(ServerAddressForm Form, IReadOnlyList<ServerAddressRow> Rows)
{
    public string Title => Form switch
    {
        ServerAddressForm.Name => "Names",
        ServerAddressForm.IPv4 => "IPv4",
        _ => "IPv6",
    };

    public static IReadOnlyList<ServerAddressGroup> From(IEnumerable<string> addresses) =>
        addresses.Select(a => new ServerAddressRow(a))
            .GroupBy(r => r.Form)
            .OrderBy(g => g.Key)
            .Select(g => new ServerAddressGroup(g.Key, g.OrderBy(r => r.Kind).ToList()))
            .ToList();
}

// One origin this server can be dialled at, scheme and all: which of the two
// schemes it is decides what an operator hands out.
public sealed record ServerAddressRow(string Address)
{
    private Uri? Parsed => Uri.TryCreate(Address, UriKind.Absolute, out var uri) ? uri : null;

    // Plain HTTP is what every one of them is unless it says otherwise.
    public string Display => Parsed is { } uri && !IsSecure ? uri.Authority : Address;

    public bool IsSecure => Parsed?.Scheme == Uri.UriSchemeHttps;

    public ServerAddressKind Kind
    {
        get
        {
            if (Parsed is not { } uri)
                return ServerAddressKind.Internet;

            var host = uri.IdnHost;
            if (!IPAddress.TryParse(host, out var address))
            {
                return host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) ? ServerAddressKind.Tailscale
                    : host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || !host.Contains('.') ? ServerAddressKind.LocalNetwork
                    : ServerAddressKind.Internet;
            }

            return TailscaleRanges.Any(r => r.Contains(address)) ? ServerAddressKind.Tailscale
                : LocalRanges.Any(r => r.Contains(address)) ? ServerAddressKind.LocalNetwork
                : ServerAddressKind.Internet;
        }
    }

    public ServerAddressForm Form =>
        Parsed is not { } uri || !IPAddress.TryParse(uri.IdnHost, out var address) ? ServerAddressForm.Name
        : address.AddressFamily == AddressFamily.InterNetworkV6 ? ServerAddressForm.IPv6
        : ServerAddressForm.IPv4;

    private static readonly IPNetwork[] TailscaleRanges =
        [IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("fd7a:115c:a1e0::/48")];

    private static readonly IPNetwork[] LocalRanges =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("fe80::/10"), IPNetwork.Parse("::1/128"),
    ];

    public string KindLabel => Kind switch
    {
        ServerAddressKind.LocalNetwork => "Local network",
        ServerAddressKind.Tailscale => "Tailscale",
        _ => "Internet",
    };

    // Null for anything that didn't parse - HyperlinkButton needs a real Uri, and
    // a dead link is worse than plain text.
    public Uri? NavigateUri => Parsed;
}
