using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Flower.ViewModels;

namespace Flower.Controls;

// An album with its songs, wherever the desktop draws one - see the markup.
public partial class AlbumDetails : UserControl
{
    // Narrower than this, the cover gives up some of its size to the songs.
    private const double NarrowWidth = 760;
    private const double NarrowCover = 0.7;

    // The album's menu was asked for: its cover right-clicked, or the "...".
    // Bubbles to MainView, which builds it, as AlbumCard.MenuRequested does.
    // The source is what the menu opens on.
    public static readonly RoutedEvent<RoutedEventArgs> MenuRequestedEvent =
        RoutedEvent.Register<AlbumDetails, RoutedEventArgs>("MenuRequested", RoutingStrategies.Bubble);

    public static readonly StyledProperty<double> CoverSizeProperty =
        AvaloniaProperty.Register<AlbumDetails, double>(nameof(CoverSize), 160);

    public static readonly StyledProperty<bool> ShowsMenuProperty =
        AvaloniaProperty.Register<AlbumDetails, bool>(nameof(ShowsMenu));

    static AlbumDetails() => AffectsMeasure<AlbumDetails>(CoverSizeProperty);

    public double CoverSize
    {
        get => GetValue(CoverSizeProperty);
        set => SetValue(CoverSizeProperty, value);
    }

    // A "..." beside Shuffle, where no tile above has one.
    public bool ShowsMenu
    {
        get => GetValue(ShowsMenuProperty);
        set => SetValue(ShowsMenuProperty, value);
    }

    public AlbumDetails()
    {
        InitializeComponent();
    }

    private AlbumCardViewModel? Album => DataContext as AlbumCardViewModel;

    protected override Size MeasureOverride(Size availableSize)
    {
        Cover.Width = Cover.Height = Math.Round(availableSize.Width < NarrowWidth ? CoverSize * NarrowCover : CoverSize);
        return base.MeasureOverride(availableSize);
    }

    private void Cover_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        RequestMenu(Cover);
    }

    private void Menu_Click(object? sender, RoutedEventArgs e) => RequestMenu((Control)sender!);

    private static void RequestMenu(Control on) => on.RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, on));

    private void Play_Click(object? sender, RoutedEventArgs e) => Play(shuffle: false);

    private void Shuffle_Click(object? sender, RoutedEventArgs e) => Play(shuffle: true);

    private void Play(bool shuffle)
    {
        if (Album is { ExpandedTracks.Count: > 0 } album)
            this.FindDataContext<MainViewModel>()?.PlayTracks(album.ExpandedTracks, shuffle);
    }

    private void Artist_Click(object? sender, RoutedEventArgs e)
    {
        if (Album?.ShownAlbum?.ArtistPage is { } artist && this.FindDataContext<MainViewModel>() is { } main)
            _ = main.ShowArtistAsync(artist);
    }

    // Every song of the album not yet here, behind the tile's own icon.
    private void Download_Requested(object? sender, DownloadIndicatorViewModel indicator)
    {
        if (Album is { ExpandedTracks.Count: > 0 } album && this.FindDataContext<MainViewModel>() is { } main)
            _ = main.Downloads.DownloadAlbumAsync(indicator, album.ExpandedTracks);
    }
}
