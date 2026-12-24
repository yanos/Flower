namespace Flower.ViewModels;

// One album on the desktop Artists page (ArtistPageViewModel.Albums): a card
// drawn by AlbumDetails.
public sealed class ArtistAlbumSectionViewModel(AlbumTileViewModel tile) : AlbumCardViewModel
{
    public AlbumTileViewModel Tile { get; } = tile;

    public override AlbumTileViewModel ShownAlbum => Tile;

    // It is their page already.
    public override bool LinksArtist => false;
}
