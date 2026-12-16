using Avalonia;
using Avalonia.Media;

using Flower.Models;
using Flower.Services;

using Material.Icons;

namespace Flower.ViewModels;

// ServerSettings is the browser's row and only the browser's: a tab has no app
// menu and no second Window to put Settings in, so the settings of the server
// it was served from are a place in the sidebar instead - see
// MainViewModel.BuildSidebarItems and MainView's ServerSettingsPage.
public enum SidebarItemKind { Header, Home, Search, Queue, History, Songs, Albums, Artists, Duplicates, Playlist, Device, ServerSettings }

public class SidebarItem : ViewModelBase
{
    private string _name;
    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public SidebarItemKind Kind { get; }

    // Settable, not just init. It was written when a Device row's icon changed
    // in place as a peer flipped its advertised role; there is one kind of row
    // and one icon now (see DeviceSidebarSection), and this stays settable
    // because nothing wants an init-only property here.
    private MaterialIconKind _icon;
    public MaterialIconKind Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    public Playlist? Playlist { get; }

    // How many folders deep a playlist row sits (PlaylistTree.Flatten), which
    // the sidebar indents it by, and for a folder whether its playlists are
    // showing beneath it. Both are set when the row is built; a folder opened
    // or closed is a rebuild of the section (PlaylistManagementViewModel.
    // SetFolderExpanded), not a change to the row.
    public int Depth { get; init; }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; OnPropertyChanged(); }
    }

    public bool IsFolder => Playlist?.IsFolder == true;

    // Room on the right of a folder for its chevron. A server's card has
    // padding all round instead, the hairline inside it.
    public Thickness Indent =>
        IsServerCard ? new(12, 10, 12, 10) : new(12 + Depth * 16, 7, IsFolder ? 34 : 8, 7);

    // Settable (not just init) - see MainViewModel.FindDeviceSidebarItem: a
    // device row can end up re-pointed at a different DiscoveredDevice
    // instance than the one it was created with, once a Fingerprint collision
    // with an already-resolved device is ruled out.
    private DiscoveredDevice? _device;
    public DiscoveredDevice? Device
    {
        get => _device;
        set { _device = value; OnPropertyChanged(); }
    }

    // What the phone's playlist rows say on the right: how many songs this
    // playlist holds and how long they run (PlaylistPickerScreenView).
    // Computed from the playlist itself rather than stored, because adding a
    // song to one changes this without changing anything about the row - see
    // MobileMainViewModel's PlaylistsChanged subscription, which is what asks
    // for it to be read again.
    public string PlaylistSummary =>
        Playlist is { IsFolder: true } ? PlaylistSummaryText.Playlists(FolderSize)
        : Playlist is { } playlist ? PlaylistSummaryText.For(playlist.Tracks)
        : "";

    // How many playlists (and folders) sit directly in a folder's row - what
    // its summary says in place of a song count.
    public int FolderSize { get; init; }

    // A playlist's cover, made of the most played albums among its songs -
    // what the phone's Playlists tab shows where a song row's art goes. Built
    // on first read, so a desktop sidebar that never binds it never groups a
    // playlist's albums, let alone reads their art.
    private AlbumCollage? _playlistCover;
    public AlbumCollage PlaylistCover =>
        _playlistCover ??= Playlist is { } playlist ? AlbumCollage.ByAlbumAndArtist(playlist.Tracks) : AlbumCollage.Empty;

    // The download icon on the phone's playlist row: every song in it not yet
    // on the device, the way an album's is. Whether there is anything to fetch
    // is pushed in by MobileMainViewModel (RefreshPlaylistDownloads), which
    // owns the server's reachability; built on first read, like the cover.
    private BulkDownloadIndicatorViewModel? _playlistDownload;
    public BulkDownloadIndicatorViewModel PlaylistDownload => _playlistDownload ??= new();

    // The songs in it changed: what it says about them, and which albums its
    // cover is made of.
    public void NotifyPlaylistSummaryChanged()
    {
        OnPropertyChanged(nameof(PlaylistSummary));
        if (_playlistCover == null)
            return;
        _playlistCover = null;
        OnPropertyChanged(nameof(PlaylistCover));
    }

    public bool IsHeader => Kind == SidebarItemKind.Header;
    public bool IsSelectable => !IsHeader;

    // The heading that carries a New Playlist button beside it.
    public bool IsPlaylistsHeader => IsHeader && Name == "Playlists";

    // A server's row, drawn as a card under the Server heading.
    public bool IsServerCard => Kind == SidebarItemKind.Device;

    // The heading of the sidebar's last section, the server's - which, with
    // everything under it, sits at the foot of the column
    // (BottomPinnedStackPanel). "Servers" over a paired or discovered server,
    // "Server" over a browser tab's own settings row.
    public bool PinsToBottom => IsHeader && Name is "Servers" or "Server";

    // The row's glyph from the navigation set (NavIcons, App.axaml) that the
    // phone's tab bar draws too, so a place looks the same on both. Icon, the
    // Material glyph, is what a row falls back to without one, and what other
    // lists built from these rows (MoveToFolderView) still draw.
    public string? IconKey => Kind switch
    {
        SidebarItemKind.Header => null,
        SidebarItemKind.Home or SidebarItemKind.Search or SidebarItemKind.Queue or SidebarItemKind.History
            or SidebarItemKind.Songs or SidebarItemKind.Albums or SidebarItemKind.Artists
            or SidebarItemKind.Duplicates => NavIcons.Key(Kind.ToString()),
        SidebarItemKind.ServerSettings => NavIcons.Key("Settings"),
        SidebarItemKind.Device => NavIcons.Key("Server"),
        SidebarItemKind.Playlist when Playlist is { } playlist => NavIcons.Key(
            playlist.IsFolder ? "Folder"
            : playlist.IsSmart ? "SmartPlaylist"
            : playlist.IsVibe ? "VibePlaylist"
            : "Playlist"),
        _ => null,
    };

    private Geometry? _iconGeometry;
    public Geometry? IconGeometry => _iconGeometry ??= IconKey is { } key ? NavIcons.Find(key) : null;

    public bool UsesNavIcon => IconGeometry != null && !UsesServerEmoji && !UsesServerImage;
    public bool UsesMaterialIcon => IconGeometry == null && !UsesServerEmoji && !UsesServerImage;

    // A server's own icon in place of the generic glyph (ServerIcon): its
    // emoji, or for the paired server the picture it chose. Set by
    // DeviceSidebarSection, the one place that knows which server is which.
    private string _iconEmoji = "";
    public string IconEmoji
    {
        get => _iconEmoji;
        set
        {
            _iconEmoji = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UsesServerEmoji));
            OnPropertyChanged(nameof(UsesNavIcon));
            OnPropertyChanged(nameof(UsesMaterialIcon));
        }
    }

    private IImage? _iconImage;
    public IImage? IconImage
    {
        get => _iconImage;
        set
        {
            _iconImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UsesServerImage));
            OnPropertyChanged(nameof(UsesServerEmoji));
            OnPropertyChanged(nameof(UsesNavIcon));
            OnPropertyChanged(nameof(UsesMaterialIcon));
        }
    }

    public bool UsesServerImage => IconImage != null;
    public bool UsesServerEmoji => !UsesServerImage && IconEmoji.Length > 0;

    // Second line shown under Name in the sidebar - currently only used for a
    // Device row whose display name collides with another device's (see
    // MainViewModel.RefreshDeviceDisplayNames), showing that device's IP to
    // tell them apart; null everywhere else.
    private string? _subtitle;
    public string? Subtitle
    {
        get => _subtitle;
        set { _subtitle = value; OnPropertyChanged(); }
    }

    private bool _isEditing;
    public bool IsEditing
    {
        get => _isEditing;
        set { _isEditing = value; OnPropertyChanged(); }
    }

    // A playlist or folder created a moment ago whose name box has not been
    // committed yet. Its box opens empty, and committing it empty takes the
    // playlist back out rather than leaving one called "New Playlist" behind -
    // a name is what creating one asks for, on desktop as on the phone. See
    // SidebarRenameService.CommitAsync.
    public bool IsNewPlaylist { get; set; }

    // The line a playlist dragged over the sidebar would land at: along the
    // top or the bottom of this row, indented as deep as the place it marks
    // (PlaylistDropPlacement). Into a folder lights the whole row instead,
    // with IsDropTarget.
    private PlaylistDropEdge _dropEdge;
    public PlaylistDropEdge DropEdge
    {
        get => _dropEdge;
        set
        {
            if (_dropEdge == value)
                return;
            _dropEdge = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsDropLineAbove));
            OnPropertyChanged(nameof(ShowsDropLineBelow));
            OnPropertyChanged(nameof(DropLineMargin));
        }
    }

    public bool ShowsDropLineAbove => DropEdge == PlaylistDropEdge.Above;
    public bool ShowsDropLineBelow => DropEdge == PlaylistDropEdge.Below;

    // Under an open folder the line marks its first place inside, so it is
    // indented one step further.
    public Thickness DropLineMargin =>
        new(12 + (Depth + (DropEdge == PlaylistDropEdge.Below && IsFolder && IsExpanded ? 1 : 0)) * 16, 0, 8, 0);

    // Highlighted while a dragged track is hovering this row during a
    // drag-onto-playlist gesture - see MainView.axaml.cs's ContentGrid_DragOver.
    private bool _isDropTarget;
    public bool IsDropTarget
    {
        get => _isDropTarget;
        set { _isDropTarget = value; OnPropertyChanged(); }
    }

    // Only ever true for the Device row matching MainViewModel's one paired
    // Server, while a sync with it is in flight - see
    // MainViewModel.NotifyIsSyncingChanged/AddOrUpdateDeviceSidebarItem.
    private bool _isSyncing;
    public bool IsSyncing
    {
        get => _isSyncing;
        set { _isSyncing = value; OnPropertyChanged(); }
    }

    // True only for the one Device row representing MainViewModel's paired
    // Server (see AppSettings.PairedServerFingerprint) - that row is pinned
    // in place for the whole session (MainViewModel.BuildSidebarItems/
    // PairWithServer/RemoveDeviceItem) instead of disappearing the moment
    // it's no longer discovered like an ordinary Devices/Server row, so it
    // needs its own reachability glyph (ShowReachableIcon/
    // ShowUnreachableIcon below, MainView.axaml's check/exclamation icons)
    // to show whether it's actually reachable right now.
    private bool _isPairedServer;
    public bool IsPairedServer
    {
        get => _isPairedServer;
        set
        {
            _isPairedServer = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowReachableIcon));
            OnPropertyChanged(nameof(ShowUnreachableIcon));
        }
    }

    // Only meaningful while IsPairedServer - written exclusively by
    // MainViewModel.SyncPairedServerSidebarRow, which sources it from
    // PairedServerReachability (the single source of truth for this - see
    // that class's own doc comment).
    private bool _isReachable;
    public bool IsReachable
    {
        get => _isReachable;
        set
        {
            _isReachable = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowReachableIcon));
            OnPropertyChanged(nameof(ShowUnreachableIcon));
        }
    }

    public bool ShowReachableIcon   => IsPairedServer && IsReachable;
    public bool ShowUnreachableIcon => IsPairedServer && !IsReachable;

    // The one place a playlist row's glyph is decided, so the three sites that
    // build one (MainViewModel's initial sidebar, PlaylistManagementViewModel's
    // refresh and its create) cannot disagree about it. A smart playlist gets a
    // visibly different icon because the difference is not otherwise apparent
    // until the user tries to drag a track onto it and nothing happens.
    public static MaterialIconKind IconFor(Playlist playlist) =>
        playlist.IsFolder ? MaterialIconKind.FolderOutline
        : playlist.IsSmart ? MaterialIconKind.PlaylistStar
        : playlist.IsVibe ? MaterialIconKind.CreationOutline
        : MaterialIconKind.PlaylistPlay;

    public SidebarItem(SidebarItemKind kind, string name, MaterialIconKind icon = MaterialIconKind.MusicNote,
        Playlist? playlist = null, DiscoveredDevice? device = null)
    {
        Kind = kind;
        _name = name;
        Icon = icon;
        Playlist = playlist;
        Device = device;
    }
}
