using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using Flower.Models;
using Flower.Services;
using Flower.ViewModels;
using Flower.Views;

namespace Flower.Controls;

// One album's songs as a short list of their own - see the markup. Moved out of
// AlbumGridRowControl, which drew the Albums grid's expanded album this way,
// once the Artists page's album cards needed the same list.
public partial class AlbumTrackList : UserControl
{
    public static readonly StyledProperty<bool> ShowsNumbersProperty =
        AvaloniaProperty.Register<AlbumTrackList, bool>(nameof(ShowsNumbers));

    // Each song's track number ahead of it - the Artists page's cards.
    public bool ShowsNumbers
    {
        get => GetValue(ShowsNumbersProperty);
        set => SetValue(ShowsNumbersProperty, value);
    }

    public static readonly StyledProperty<bool> ShowsArtistProperty =
        AvaloniaProperty.Register<AlbumTrackList, bool>(nameof(ShowsArtist));

    // Each song's artist and album under its title - the Search page's songs,
    // which come from everywhere.
    public bool ShowsArtist
    {
        get => GetValue(ShowsArtistProperty);
        set => SetValue(ShowsArtistProperty, value);
    }

    // The columns' names over the songs, in one column - in two, each song is
    // close enough to its length to need none.
    public static readonly StyledProperty<bool> ShowsHeadingProperty =
        AvaloniaProperty.Register<AlbumTrackList, bool>(nameof(ShowsHeading));

    public bool ShowsHeading
    {
        get => GetValue(ShowsHeadingProperty);
        set => SetValue(ShowsHeadingProperty, value);
    }

    // How many columns the songs run down, and how wide each one's artist is -
    // 0 for an album that names none. Both follow from the album and the width
    // (MeasureOverride).
    public static readonly StyledProperty<int> SongColumnsProperty =
        AvaloniaProperty.Register<AlbumTrackList, int>(nameof(SongColumns), 1);

    public int SongColumns
    {
        get => GetValue(SongColumnsProperty);
        private set => SetValue(SongColumnsProperty, value);
    }

    public static readonly StyledProperty<double> ArtistWidthProperty =
        AvaloniaProperty.Register<AlbumTrackList, double>(nameof(ArtistWidth));

    public double ArtistWidth
    {
        get => GetValue(ArtistWidthProperty);
        private set => SetValue(ArtistWidthProperty, value);
    }

    // The least width two columns of songs read well in.
    private const double TwoColumnWidth = 720;

    private readonly ModelWatch _album;

    public AlbumTrackList()
    {
        InitializeComponent();
        _album = new ModelWatch(this, InvalidateMeasure);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        ContextRequested += OnContextRequested;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _album.Watch(Album);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        SongColumns = Album?.CanSplit == true && width >= TwoColumnWidth ? 2 : 1;
        ArtistWidth = Album?.NamesArtists == true ? Math.Round(Math.Clamp(width * 0.36, 120, 320)) : 0;
        Heading.IsVisible = ShowsHeading && SongColumns == 1;
        if (Album is { } album)
            album.ColumnBreak = SongColumns == 1 ? 0 : TrackColumnsPanel.PerColumn(album.TrackRows.Count, SongColumns);
        return base.MeasureOverride(availableSize);
    }

    // Reached by Tab with no song picked, so there is one to see and to move
    // from.
    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (ReferenceEquals(e.Source, this) && e.NavigationMethod == NavigationMethod.Tab && Album is { CurrentTrack: null } album)
            album.MoveSelection(1, extend: false);
    }

    internal void Play(Track track)
    {
        if (Album is { } album)
            this.FindDataContext<MainViewModel>()?.PlayTrackInAlbum(album.ExpandedTracks, track);
    }

    private AlbumTracksViewModel? Album => DataContext as AlbumTracksViewModel;

    private void TrackRow_PointerEntered(object? sender, PointerEventArgs e)
    {
        if ((sender as Border)?.DataContext is ExpandedTrackRowViewModel row)
            row.IsHovered = true;
    }

    private void TrackRow_PointerExited(object? sender, PointerEventArgs e)
    {
        if ((sender as Border)?.DataContext is ExpandedTrackRowViewModel row)
            row.IsHovered = false;
    }

    // Click-to-select, with Ctrl/Cmd to toggle and Shift to extend - the same
    // gesture as the main track list's. Focus comes here so the arrows and
    // Enter below act on this list.
    private void TrackRow_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (sender is not Border border || border.DataContext is not ExpandedTrackRowViewModel row)
            return;

        var toggle = e.KeyModifiers.HasFlag(PlatformShortcuts.Primary);
        var rangeSelect = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        Album?.SelectTrack(row, toggle, rangeSelect);
        Focus();
        e.Handled = true;
    }

    private void TrackRow_DownloadRequested(object? sender, DownloadIndicatorViewModel indicator)
    {
        if (indicator is ExpandedTrackRowViewModel row && this.FindDataContext<MainViewModel>() is { } vm)
            _ = vm.Downloads.DownloadRowAsync(row);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Album is not { } album)
            return;

        switch (e.Key)
        {
            case Key.Down:
                album.MoveSelection(1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Up:
                album.MoveSelection(-1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
            case Key.Left or Key.Right when e.KeyModifiers == KeyModifiers.None:
                e.Handled = album.MoveAcross(right: e.Key == Key.Right);
                break;
            case Key.Enter:
                if (album.CurrentTrack is { } track)
                    Play(track);
                e.Handled = true;
                break;
        }
    }

    private void TrackRow_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Border)?.DataContext is ExpandedTrackRowViewModel row)
            Play(row.Track);
    }

    // Right-click: keeps the multi-selection if the clicked song is in it,
    // otherwise collapses to that one - the main track list's rule.
    private void TrackRow_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Border border)
            return;
        e.Handled = OpenMenu(border);
    }

    // The keyboard's menu key, which lands on the list rather than on a row.
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || Album?.CurrentTrack is not { } current || e.TryGetPosition(this, out _))
            return;
        e.Handled = this.GetVisualDescendants().OfType<SongRowBorder>()
            .FirstOrDefault(r => (r.DataContext as ExpandedTrackRowViewModel)?.Track.Id == current.Id) is { } row && OpenMenu(row);
    }

    // The row's "...": the same menu, the same way.
    private void TrackRow_MenuClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Visual)?.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("expandedTrack")) is { } row)
            OpenMenu(row);
    }

    private bool OpenMenu(Border border)
    {
        if (border.DataContext is not ExpandedTrackRowViewModel row)
            return false;
        if (Album is not { } album || this.FindDataContext<MainViewModel>() is not { } vm)
            return false;

        if (!row.IsSelected)
            album.SelectTrack(row, toggle: false, rangeSelect: false);

        PlatformContextMenu.Open(BuildTrackContextMenu(row.Track, album.SelectedTracks, vm), border);
        return true;
    }

    // Built fresh per right-click: it acts on this album's own selection,
    // which is unrelated to the main track list's (DesktopSongMenu). No Go to
    // Album in the Albums grid's open album, which is that album already, and
    // no Go to Artist on the Artists page, which is that artist's.
    private ContextMenu BuildTrackContextMenu(Track clickedTrack, IReadOnlyList<Track> selectedTracks, MainViewModel vm) =>
        DesktopSongMenu.Build(this, vm, clickedTrack, selectedTracks,
            browse: Album?.ExpandedTracks.ToList() ?? [],
            canGoToAlbum: !vm.IsShowingAlbumGrid,
            canGoToArtist: !vm.IsShowingArtistPage);
}
