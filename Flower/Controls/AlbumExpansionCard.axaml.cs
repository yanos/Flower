using System;
using System.ComponentModel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Flower.ViewModels;

namespace Flower.Controls;

// The album card under a row of covers (AlbumGridRowViewModel), its songs drawn
// by AlbumTrackList, which handles its own clicks, keys and menus. Rows are
// recycled as the list scrolls, so DataContext changes repeatedly on the same
// card - the PropertyChanged subscription below is swapped, not just added,
// each time to avoid leaking one per recycle.
public partial class AlbumExpansionCard : UserControl
{
    // The open album's cover was right-clicked. Bubbles to MainView, which
    // builds the menu, as AlbumCard.MenuRequested does.
    public static readonly RoutedEvent<RoutedEventArgs> MenuRequestedEvent =
        RoutedEvent.Register<AlbumExpansionCard, RoutedEventArgs>("MenuRequested", RoutingStrategies.Bubble);

    private AlbumGridRowViewModel? _row;

    public AlbumExpansionCard()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    // Where the card will end once it has finished opening, measured from its
    // own top - a reveal scrolls to what the card will be, not what it is
    // mid-animation (ExpansionReveal).
    public double ExpandedBottom => Expansion.Bounds.Top + Expansion.FullHeight;

    // How tall the card is drawn right now, mid-animation included - what a
    // card closing above another takes away from everything under it.
    public double CurrentHeight => Expansion.Bounds.Height;

    public bool IsOpen => _row?.IsExpanded == true;

    // A row handed another album's row while scrolling - or a new row object
    // after a rebuild - is shown open or closed outright. Only the row the
    // user opens or closes animates: a recycled row growing in place as it
    // scrolls on screen pushes everything under it down mid-scroll.
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_row != null)
            _row.PropertyChanged -= Row_PropertyChanged;

        _row = DataContext as AlbumGridRowViewModel;

        if (_row != null)
            _row.PropertyChanged += Row_PropertyChanged;

        var transitions = Expansion.Transitions;
        Expansion.Transitions = null;
        ShowExpansion();
        Expansion.Transitions = transitions;
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AlbumGridRowViewModel.IsExpanded))
            return;

        if (_row?.IsExpanded == true)
            OpenAfterLayout();
        else
            ShowExpansion();
    }

    // Opening waits for the card to be laid out with its album first. The row
    // is told it is open before it is handed its songs (AlbumGridView.
    // ApplyExpansion), and building their rows makes the first frame a slow
    // one: a transition started before it had run most of its time by the
    // next frame, and the card all but leapt open while closing - which has
    // nothing to build - eased shut over the whole 220ms.
    private void OpenAfterLayout()
    {
        var row = _row;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_row, row) || row?.IsExpanded != true)
                return;
            Expansion.UpdateLayout();
            ShowExpansion();
        });
    }

    // Scrolling the album into view is not the card's business: it cannot
    // tell the user opening it from a rebuild or a recycle, and used to
    // scroll on all three - see ExpansionReveal.
    private void ShowExpansion() => Expansion.Reveal = _row?.IsExpanded == true ? 1 : 0;

    private void Art_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, this));
    }

    private void Play_Click(object? sender, RoutedEventArgs e) => Play(shuffle: false);

    private void Shuffle_Click(object? sender, RoutedEventArgs e) => Play(shuffle: true);

    private void Play(bool shuffle)
    {
        if (_row is { ExpandedTracks.Count: > 0 } row)
            this.FindDataContext<MainViewModel>()?.PlayTracks(row.ExpandedTracks, shuffle);
    }

    // The open album's artist line, to their page.
    private void Artist_Click(object? sender, RoutedEventArgs e)
    {
        if (_row?.ExpandedTile?.ArtistPage is { } artist && this.FindDataContext<MainViewModel>() is { } main)
            _ = main.ShowArtistAsync(artist);
    }

    // Every song of the album not yet here, behind the tile's own icon.
    private void Download_Requested(object? sender, DownloadIndicatorViewModel indicator)
    {
        if (_row is { ExpandedTracks.Count: > 0 } row && this.FindDataContext<MainViewModel>() is { } main)
            _ = main.Downloads.DownloadAlbumAsync(indicator, row.ExpandedTracks);
    }
}
