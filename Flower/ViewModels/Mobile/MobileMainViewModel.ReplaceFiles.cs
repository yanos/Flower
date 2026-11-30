using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using Flower.Models;

namespace Flower.ViewModels.Mobile;

// Replace File… and Replace Album Files…: the desktop's dialog as a pushed
// screen, over the same view model.
public partial class MobileMainViewModel
{
    public bool IsShowingReplaceFiles => ActiveSheet == MobileSheet.ReplaceFiles;

    // Not cleared when the sheet closes: it is what the sheet still shows
    // while it slides away.
    private ReplaceFilesViewModel? _replaceFiles;
    public ReplaceFilesViewModel? ReplaceFiles
    {
        get => _replaceFiles;
        private set => SetProperty(ref _replaceFiles, value);
    }

    public ICommand ReplaceActionTargetFileCommand => _replaceActionTargetFile ??= new RelayCommand(() =>
    {
        if (ActionTarget is { } track)
            OpenReplaceFiles([track]);
    });

    public ICommand ReplaceAlbumActionTargetFilesCommand => _replaceAlbumActionTargetFiles ??= new RelayCommand(() =>
        OpenReplaceFiles(AlbumActionTargetTracks()));

    private ICommand? _replaceActionTargetFile;
    private ICommand? _replaceAlbumActionTargetFiles;

    public void OpenReplaceFiles(IReadOnlyList<Track> tracks)
    {
        if (Main.ReplaceFiles(tracks.ToList()) is not { } replacing)
            return;

        ActiveSheet = MobileSheet.None;
        ReplaceFiles = replacing;
        replacing.Finished += (_, _) =>
        {
            if (IsShowingReplaceFiles && ReferenceEquals(ReplaceFiles, replacing))
                ActiveSheet = MobileSheet.None;
        };
        ActiveSheet = MobileSheet.ReplaceFiles;
    }
}
