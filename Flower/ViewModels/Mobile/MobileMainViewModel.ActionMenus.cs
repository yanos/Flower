using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using Flower.Models;
using Flower.Services;

namespace Flower.ViewModels.Mobile;

// ── Song and album menus ──────────────────────────────────────────────
//
// The two action sheets (TrackActionsView, AlbumActionsView) list what
// ActionMenus says - the same entries, in the same order, as the desktop's
// context menus - and each entry runs the command this view model already
// had for it, confirmation sheets and all.
public partial class MobileMainViewModel
{
    // The song menu, for ActionTarget. A phone has no file manager to show a
    // file in, so no Locate File. Raised on Home, it is over a Recently Played
    // song - the one list of songs Home has. Go to Album and Go to Artist
    // everywhere but the page they would go to.
    public IReadOnlyList<ActionMenuEntry> SongActions => ActionTarget is { } track
        ? ActionMenus.Flat(ActionMenus.ForSongs(
            Main.MenuFactsFor([track], Removal.Service),
            canRemoveFromQueue: CanRemoveActionTargetFromQueue,
            canLocateFiles: false,
            isRecentlyPlayed: IsShowingHome,
            canGoToAlbum: AlbumGroup.KeyOf(track) is { } album && !IsAtAlbum(album),
            canGoToArtist: !string.IsNullOrEmpty(track.Artists) && !IsAtArtist(track.Artists),
            canRemoveFromPlaylist: ActionTargetPlaylist is not null))
        : [];

    // The song sheet draws the first three as large buttons, and sets what
    // takes a song away apart from the rest; the album sheet only the second.
    public IReadOnlyList<ActionMenuEntry> SongQuickActions => SongActions.Where(IsQuick).ToList();
    public IReadOnlyList<ActionMenuEntry> SongMainActions => SongActions.Where(e => !IsQuick(e) && !e.IsDestructive).ToList();
    public IReadOnlyList<ActionMenuEntry> SongRemovalActions => SongActions.Where(e => e.IsDestructive).ToList();
    public IReadOnlyList<ActionMenuEntry> AlbumMainActions => AlbumActions.Where(e => !e.IsDestructive).ToList();
    public IReadOnlyList<ActionMenuEntry> AlbumRemovalActions => AlbumActions.Where(e => e.IsDestructive).ToList();

    private static bool IsQuick(ActionMenuEntry entry) =>
        entry.Action is MenuAction.PlayNext or MenuAction.AddToQueue or MenuAction.AddToPlaylist;

    private void RaiseSongActions()
    {
        OnPropertyChanged(nameof(SongActions));
        OnPropertyChanged(nameof(SongQuickActions));
        OnPropertyChanged(nameof(SongMainActions));
        OnPropertyChanged(nameof(SongRemovalActions));
    }

    private void RaiseAlbumActions()
    {
        OnPropertyChanged(nameof(AlbumActions));
        OnPropertyChanged(nameof(AlbumMainActions));
        OnPropertyChanged(nameof(AlbumRemovalActions));
    }

    // The playlist the song menu can take its song out of: the ordinary one
    // on screen, when the menu was raised on one of its rows - not on the
    // player's song, or the smart playlist editor's preview over it.
    private Playlist? ActionTargetPlaylist =>
        CurrentPlaylist is { IsOrdinary: true } playlist && _actionRow is { } row && Main.Rows.Contains(row)
            ? playlist
            : null;

    // The album menu, for AlbumActionTarget - or for the playlist whose row
    // raised the same sheet.
    public IReadOnlyList<ActionMenuEntry> AlbumActions => AlbumActionTarget is { } tile
        ? ActionMenus.Flat(ActionMenus.ForAlbum(
            Main.MenuFactsFor(AlbumActionTargetTracks(), Removal.Service),
            isContinuing: CanForgetAlbumActionTargetProgress,
            isPlaylist: IsActingOnAPlaylist,
            isArtist: _isActingOnAnArtist,
            isFolder: PlaylistActionTarget?.Playlist is { IsFolder: true },
            canMoveToFolder: CanMoveActionTargetToFolder,
            isSmart: PlaylistActionTarget?.Playlist is { IsSmart: true } && CanCreateSmartPlaylist,
            canGoToArtist: AlbumActionTargetArtist() is { } artist && !IsAtArtist(artist),
            isVibe: PlaysAsVibe(PlaylistActionTarget?.Playlist)))
        : [];

    // The one artist an album's menu can go to: an album's, not a playlist's
    // or an artist's own, and only when every song on it is by them - a
    // compilation's songs have no one artist page to land on.
    private string? AlbumActionTargetArtist()
    {
        if (AlbumActionTarget is not { } tile || PlaylistActionTarget != null || _isActingOnAnArtist)
            return null;

        return MainViewModel.ShareArtist(tile.Tracks) ? tile.Tracks[0].Artists : null;
    }

    public ICommand RunSongActionCommand => _runSongAction ??= new RelayCommand<ActionMenuEntry>(entry =>
    {
        var command = entry?.Action switch
        {
            MenuAction.PlayNext => PlayNextActionTargetCommand,
            MenuAction.AddToQueue => AddActionTargetToQueueCommand,
            MenuAction.AddToPlaylist => OpenAddToPlaylistCommand,
            MenuAction.RemoveFromQueue => RemoveActionTargetFromQueueCommand,
            MenuAction.RemoveFromPlaylist => RemoveActionTargetFromPlaylistCommand,
            MenuAction.HideFromRecentlyPlayed => HideActionTargetFromRecentlyPlayedCommand,
            MenuAction.GetInfo => ViewTrackInfoCommand,
            MenuAction.ReplaceFiles => ReplaceActionTargetFileCommand,
            MenuAction.Download => DownloadActionTargetCommand,
            MenuAction.DeleteLocalFiles => DeleteDownloadedFileCommand,
            MenuAction.RemoveFromLibrary => RemoveFromLibraryCommand,
            _ => null,
        };
        if (entry?.Action == MenuAction.GoToAlbum)
            GoToAlbumAsync(ActionTarget is { } song ? AlbumGroup.KeyOf(song) : null).Forget(_logger, "Going to a song's album");
        else if (entry?.Action == MenuAction.GoToArtist)
            GoToArtist(ActionTarget?.Artists);
        else
            command?.Execute(null);
    });

    public ICommand RunAlbumActionCommand => _runAlbumAction ??= new RelayCommand<ActionMenuEntry>(entry =>
    {
        var command = entry?.Action switch
        {
            MenuAction.Play => PlayAlbumActionTargetCommand,
            MenuAction.Resume => ResumeAlbumActionTargetCommand,
            MenuAction.Shuffle => ShuffleAlbumActionTargetCommand,
            MenuAction.PlayNext => PlayNextAlbumActionTargetCommand,
            MenuAction.AddToQueue => AddAlbumActionTargetToQueueCommand,
            MenuAction.AddToPlaylist => AddAlbumActionTargetToPlaylistCommand,
            MenuAction.GetInfo => ViewAlbumActionTargetTrackInfoCommand,
            MenuAction.ReplaceFiles => ReplaceAlbumActionTargetFilesCommand,
            MenuAction.Download => DownloadAlbumActionTargetCommand,
            MenuAction.ForgetProgress => ForgetAlbumActionTargetProgressCommand,
            MenuAction.RenamePlaylist => RenamePlaylistActionTargetCommand,
            MenuAction.EditRules => EditRulesActionTargetCommand,
            MenuAction.EditVibe => EditVibeActionTargetCommand,
            MenuAction.ConvertToOrdinary => ConvertActionTargetToOrdinaryCommand,
            MenuAction.NewPlaylistInFolder => NewPlaylistInFolderCommand,
            MenuAction.NewFolderInFolder => NewFolderInFolderCommand,
            MenuAction.MoveToFolder => OpenMoveToFolderCommand,
            MenuAction.DeleteLocalFiles => DeleteAlbumActionTargetLocalFilesCommand,
            MenuAction.RemoveFromLibrary => RemoveAlbumFromLibraryCommand,
            MenuAction.DeletePlaylist => DeletePlaylistActionTargetCommand,
            _ => null,
        };
        if (entry?.Action == MenuAction.GoToAlbum)
            GoToAlbumAsync(AlbumActionTarget?.AlbumGroupKey).Forget(_logger, "Going to a Continue Playing album");
        else if (entry?.Action == MenuAction.GoToArtist)
            GoToArtist(AlbumActionTargetArtist());
        else
            command?.Execute(null);
    });

    private ICommand? _runSongAction;
    private ICommand? _runAlbumAction;
}
