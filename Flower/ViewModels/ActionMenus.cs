using System.Collections.Generic;
using System.Linq;

using Material.Icons;

using Flower.Models;
using Flower.Services;

namespace Flower.ViewModels;

// Everything a song's or an album's menu can offer. What each one does is up
// to the head: a confirmation is a dialog on the desktop and a sheet on the
// phone, Add to Playlist a submenu on one and a picker on the other.
public enum MenuAction
{
    Play,
    Resume,
    Shuffle,
    PlayNext,
    AddToQueue,
    AddToPlaylist,
    RemoveFromQueue,
    RemoveFromPlaylist,
    GoToAlbum,
    GoToArtist,
    GetInfo,
    LocateFile,
    ReplaceFiles,
    Download,
    ForgetProgress,
    HideFromRecentlyPlayed,
    RenamePlaylist,
    EditRules,
    EditVibe,
    ConvertToOrdinary,
    NewPlaylistInFolder,
    NewFolderInFolder,
    MoveToFolder,
    DeleteLocalFiles,
    RemoveFromLibrary,
    DeletePlaylist,
}

// One line of a menu, as both heads draw it. IsDestructive draws its words in
// the danger colour; IsPrimary is the album menu's Play (Resume on Continue
// Playing), which the phone rings.
public sealed record ActionMenuEntry(
    MenuAction Action, string Title, MaterialIconKind Icon, bool IsDestructive = false, bool IsEnabled = true)
{
    public bool IsPrimary => Action is MenuAction.Play or MenuAction.Resume;

    // What fits under an icon, on the phone's three large buttons.
    public string ShortTitle => Action == MenuAction.AddToPlaylist ? "Playlist" : Title;
}

// What about a set of songs decides which entries appear, worked out once by
// whoever opens the menu (MainViewModel.MenuFactsFor) - the rules each one is
// (Availability.IsDownloadable, LocalFileDeletion.LocalFiles,
// LibraryRemovalService.Removable) are shared already. Songs is how many
// the menu is over: an empty playlist or folder still opens its menu, for
// its name and its place, and greys what it would do with songs it lacks.
public sealed record MenuFacts(int Songs, int Downloadable, bool IsBulkDownloading, int LocalFiles, int Removable, int Replaceable = 0);

// The song and album menus, once, for the desktop's context menus and the
// phone's action sheets alike. Each head used to list its own entries, in its
// own idiom, and they had drifted: the phone's album menu could shuffle and
// the desktop's could not, the desktop had three song menus of its own, and
// one of those offered smart playlists to add songs to. A new entry goes here
// and both heads have it.
//
// Groups, in order: where the songs go, then what they are, then taking them
// away - and over songs, where they are from ahead of all that (over an
// album, just after where they go: Play leads). The desktop
// draws a rule between groups; the phone's sheet runs them together.
public static class ActionMenus
{
    // canRemoveFromQueue: opened on the Queue, over something other than the
    // song playing. canLocateFiles: the head can show a file in the platform's
    // file manager, which a phone cannot - and then only when one of the songs
    // has a file here to show, which one streamed from the server does not.
    // canRemoveFromPlaylist: opened over songs listed as an ordinary
    // playlist's - not a smart one's, which its rules decide, nor a folder's.
    // There it is the way to take them away, so neither Add to Playlist nor
    // Remove from Library sits beside it: the second is too easily taken
    // for it, and takes the songs out of the library altogether.
    // isRecentlyPlayed: opened over a song on Home's Recently Played.
    // canGoToAlbum, canGoToArtist: every song is from the one album, or by the
    // one artist (MainViewModel.ShareAlbum/ShareArtist), and the menu is not
    // opened there already - the player bar's Go to Album and Go to Artist,
    // for a song in a list.
    public static IReadOnlyList<IReadOnlyList<ActionMenuEntry>> ForSongs(
        MenuFacts facts, bool canRemoveFromQueue, bool canLocateFiles, bool isRecentlyPlayed = false,
        bool canGoToAlbum = false, bool canGoToArtist = false, bool canRemoveFromPlaylist = false)
    {
        var from = new List<ActionMenuEntry>();
        if (canGoToAlbum)
            from.Add(new(MenuAction.GoToAlbum, "Go to Album", MaterialIconKind.Album));
        if (canGoToArtist)
            from.Add(new(MenuAction.GoToArtist, "Go to Artist", MaterialIconKind.AccountMusicOutline));

        var hasSongs = facts.Songs > 0;
        var where = new List<ActionMenuEntry>
        {
            new(MenuAction.PlayNext, "Play Next", MaterialIconKind.PlaylistPlay, IsEnabled: hasSongs),
            new(MenuAction.AddToQueue, "Add to Queue", MaterialIconKind.PlaylistMusicOutline, IsEnabled: hasSongs),
        };
        if (!canRemoveFromPlaylist)
            where.Add(new(MenuAction.AddToPlaylist, "Add to Playlist", MaterialIconKind.PlaylistPlus, IsEnabled: hasSongs));
        if (canRemoveFromQueue)
            where.Add(new(MenuAction.RemoveFromQueue, "Remove from Queue", MaterialIconKind.PlaylistRemove));
        if (canRemoveFromPlaylist)
            where.Add(new(MenuAction.RemoveFromPlaylist, "Remove from Playlist", MaterialIconKind.PlaylistMinus));

        var what = new List<ActionMenuEntry> { new(MenuAction.GetInfo, "Info", MaterialIconKind.InformationOutline, IsEnabled: hasSongs) };
        if (canLocateFiles && facts.LocalFiles > 0)
            what.Add(new(MenuAction.LocateFile, "Locate File", MaterialIconKind.FolderOpenOutline));
        if (facts.Replaceable > 0)
            what.Add(new(MenuAction.ReplaceFiles, facts.Replaceable == 1 ? "Replace File…" : "Replace Files…", MaterialIconKind.FileReplaceOutline));
        if (Download(facts, "Download") is { } download)
            what.Add(download);
        // Off the shelf until the song is next played.
        if (isRecentlyPlayed)
            what.Add(new(MenuAction.HideFromRecentlyPlayed, "Remove from Recently Played", MaterialIconKind.PlaylistRemove));

        return Groups(from, where, what, Removals(facts, offerRemoval: !canRemoveFromPlaylist));
    }

    // isContinuing: the menu was raised on Home's Continue Playing shelf -
    // not merely over an album that is also on it. Resume picks it up where
    // it was left in place of Play, Go to Album opens it, and nothing puts it
    // anywhere else: the shelf is for carrying on with an album.
    // isPlaylist: the phone's playlist row opens this same menu, since play,
    // shuffle and putting the songs somewhere are the same questions of a
    // different pile of songs; the playlist adds its own two.
    // isArtist: the same menu over everything by one artist - an artist's
    // name long-pressed on the phone, right-clicked in the desktop's column.
    // isFolder: a playlist folder, whose songs are its playlists' - the same
    // menu as a playlist's, with somewhere to make a playlist or a folder
    // inside it. canMoveToFolder: there is a folder this playlist could go
    // into, or it is in one and could come out.
    // isSmart: a smart playlist, on a head that can recompute one
    // (MainViewModel.SmartPlaylists) - its rules to edit, after its name.
    // canGoToArtist: the album's songs are all one artist's, and the menu is
    // not opened on that artist's page - ForSongs' Go to Artist, for an album.
    // isVibe: a Vibe Playlist, on a head that can ask for one's songs - its
    // sentence to edit, and no Shuffle, since its endless queue is one.
    public static IReadOnlyList<IReadOnlyList<ActionMenuEntry>> ForAlbum(
        MenuFacts facts, bool isContinuing = false, bool isPlaylist = false,
        bool isArtist = false, bool isFolder = false, bool canMoveToFolder = false, bool isSmart = false,
        bool canGoToArtist = false, bool isVibe = false)
    {
        var from = new List<ActionMenuEntry>();
        if (isContinuing)
            from.Add(new(MenuAction.GoToAlbum, "Go to Album", MaterialIconKind.Album));
        if (canGoToArtist)
            from.Add(new(MenuAction.GoToArtist, "Go to Artist", MaterialIconKind.AccountMusicOutline));

        // An empty playlist or folder has nothing to play or put anywhere.
        var hasSongs = facts.Songs > 0;
        var where = new List<ActionMenuEntry>
        {
            isContinuing
                ? new(MenuAction.Resume, "Resume", MaterialIconKind.Play, IsEnabled: hasSongs)
                : new(MenuAction.Play, "Play", MaterialIconKind.Play, IsEnabled: hasSongs),
        };
        if (!isVibe)
            where.Add(new(MenuAction.Shuffle, "Shuffle", MaterialIconKind.Shuffle, IsEnabled: hasSongs));
        if (!isContinuing)
        {
            where.Add(new(MenuAction.PlayNext, "Play Next", MaterialIconKind.PlaylistPlay, IsEnabled: hasSongs));
            where.Add(new(MenuAction.AddToQueue, "Add to Queue", MaterialIconKind.PlaylistMusicOutline, IsEnabled: hasSongs));
            where.Add(new(MenuAction.AddToPlaylist, "Add to Playlist", MaterialIconKind.PlaylistPlus, IsEnabled: hasSongs));
        }

        var what = new List<ActionMenuEntry>();
        // Every song of the album at once. Not over a playlist, whose songs
        // share nothing a tag says.
        if (!isPlaylist)
            what.Add(new(MenuAction.GetInfo, "Info", MaterialIconKind.InformationOutline, IsEnabled: hasSongs));
        // A better rip of an album is one thing to do; everything by an artist
        // is not.
        if (!isPlaylist && !isArtist && facts.Replaceable > 0)
            what.Add(new(MenuAction.ReplaceFiles, "Replace Album Files…", MaterialIconKind.FileReplaceOutline));
        // "Album" only where it is one - an artist's songs or a playlist's
        // are not.
        if (Download(facts, isPlaylist || isArtist ? "Download" : "Download Album") is { } download)
            what.Add(download);
        // The one way off the shelf without playing the album to its end.
        if (isContinuing)
            what.Add(new(MenuAction.ForgetProgress, "Remove from Continue Playing", MaterialIconKind.PlaylistRemove));
        if (isFolder)
        {
            what.Add(new(MenuAction.NewPlaylistInFolder, "New Playlist", MaterialIconKind.PlaylistPlus));
            what.Add(new(MenuAction.NewFolderInFolder, "New Folder", MaterialIconKind.FolderPlusOutline));
        }
        if (isPlaylist)
            what.Add(new(MenuAction.RenamePlaylist, "Rename", MaterialIconKind.PencilOutline));
        if (isPlaylist && isSmart)
        {
            what.Add(new(MenuAction.EditRules, "Edit Rules…", MaterialIconKind.Tune));
            what.Add(new(MenuAction.ConvertToOrdinary, "Convert to Ordinary Playlist", MaterialIconKind.PlaylistEdit));
        }
        if (isPlaylist && isVibe)
            what.Add(new(MenuAction.EditVibe, "Edit Vibe Playlist…", MaterialIconKind.CreationOutline));
        if (isPlaylist && canMoveToFolder)
            what.Add(new(MenuAction.MoveToFolder, "Move to Folder", MaterialIconKind.FolderMoveOutline));

        // Not Remove from Library over a playlist: beside Delete Playlist,
        // which leaves the songs alone, the two are far too easy to mistake
        // when one of them takes every song in the list out of the library.
        // Delete Playlist last, under everything: the one entry here that
        // cannot be undone.
        var away = Removals(facts, offerRemoval: !isPlaylist);
        // A folder's playlists are not deleted with it, they move out of it -
        // see PlaylistManagementViewModel.DeleteAsync.
        if (isFolder)
            away.Add(new(MenuAction.DeletePlaylist, "Delete Folder", MaterialIconKind.FolderRemoveOutline, IsDestructive: true));
        else if (isPlaylist)
            away.Add(new(MenuAction.DeletePlaylist, "Delete Playlist", MaterialIconKind.PlaylistRemove, IsDestructive: true));

        // Play first, ahead of Go to Artist: playing is what an album's menu
        // is mostly opened for, and the phone rings it as the sheet's primary
        // entry - under Go to Artist, it read as second best.
        return Groups(where, from, what, away);
    }

    // Shown only when there is something to fetch right now, with the count
    // in it because these menus act on a whole selection. A batch already in
    // flight owns the per-row spinners the next one would fight over, so it
    // greys rather than going.
    private static ActionMenuEntry? Download(MenuFacts facts, string single) =>
        facts.Downloadable == 0
            ? null
            : new(MenuAction.Download,
                facts.Downloadable > 1 ? $"Download {facts.Downloadable} Songs" : single,
                MaterialIconKind.CloudDownloadOutline,
                IsEnabled: !facts.IsBulkDownloading);

    private static List<ActionMenuEntry> Removals(MenuFacts facts, bool offerRemoval = true)
    {
        var away = new List<ActionMenuEntry>();
        if (facts.LocalFiles > 0)
        {
            away.Add(new(MenuAction.DeleteLocalFiles,
                facts.LocalFiles == 1 ? "Delete Local File" : $"Delete {facts.LocalFiles} Local Files",
                MaterialIconKind.TrashCanOutline, IsDestructive: true));
        }
        if (offerRemoval && facts.Removable > 0)
        {
            away.Add(new(MenuAction.RemoveFromLibrary,
                facts.Removable > 1 ? $"Remove {facts.Removable} Songs from Library" : "Remove from Library",
                MaterialIconKind.MusicNoteOff, IsDestructive: true));
        }
        return away;
    }

    private static IReadOnlyList<IReadOnlyList<ActionMenuEntry>> Groups(params List<ActionMenuEntry>[] groups) =>
        [.. groups.Where(g => g.Count > 0)];

    // The groups run together, for a head that draws no rules.
    public static IReadOnlyList<ActionMenuEntry> Flat(IReadOnlyList<IReadOnlyList<ActionMenuEntry>> groups) =>
        [.. groups.SelectMany(g => g)];
}
