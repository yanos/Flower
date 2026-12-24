using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;

using Flower.Services;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

namespace Flower.Views.Mobile.Screens;

public partial class TrackListScreenView : UserControl, ITrackRowHost
{
    // The rows/header this instance actually renders - deliberately NOT a
    // direct binding to Main.Rows/AlbumDetailRows/CurrentAlbumHeader on the
    // shared MobileMainViewModel (see the XAML's own comment). While this is
    // the CURRENT screen (ObserveLive), these track the live VM exactly as
    // the old direct bindings did. Once demoted to "one back" by
    // ScreenStackPanel (Freeze), they stop tracking anything and hold
    // whatever MobileNavigationFrame.FrozenRows/FrozenHeader captured at the
    // moment this screen was left - the mechanism that lets a kept-alive
    // instance sit there unchanged, ready to be revealed by a swipe, rather
    // than following whatever the live VM now shows (which, since Main.Rows
    // is a single shared collection, could by then be a completely different
    // album/playlist's tracks - see MobileNavigationFrame's own doc comment).
    public static readonly StyledProperty<IReadOnlyList<TrackRowViewModel>> DisplayRowsProperty =
        AvaloniaProperty.Register<TrackListScreenView, IReadOnlyList<TrackRowViewModel>>(
            nameof(DisplayRows), defaultValue: Array.Empty<TrackRowViewModel>());

    public static readonly StyledProperty<AlbumTileViewModel?> DisplayHeaderProperty =
        AvaloniaProperty.Register<TrackListScreenView, AlbumTileViewModel?>(nameof(DisplayHeader));

    // The header the virtualized list shows above its first row - a
    // playlist's, and nothing at all for the flat Songs list, which is the
    // whole library rather than one thing with a name and a cover. Separate
    // from DisplayHeader because the two go to different places: DisplayHeader
    // is the album screen's own, in its own scroller, and this one is handed
    // to the ListBox's template (ScreenScroll.Header).
    public static readonly StyledProperty<AlbumTileViewModel?> ListHeaderProperty =
        AvaloniaProperty.Register<TrackListScreenView, AlbumTileViewModel?>(nameof(ListHeader));

    public AlbumTileViewModel? ListHeader
    {
        get => GetValue(ListHeaderProperty);
        private set => SetValue(ListHeaderProperty, value);
    }

    public static readonly StyledProperty<bool> IsAlbumModeProperty =
        AvaloniaProperty.Register<TrackListScreenView, bool>(nameof(IsAlbumMode));

    // Same reasoning as IsAlbumMode/DisplayRows above, for TrackRowTemplate's
    // own drag-handle visibility (see that file) - it used to read
    // IsShowingPlaylistTracks straight off the shared DataContext, which is
    // exactly as wrong for a kept-alive one-back/one-forward instance as
    // reading IsShowingAlbumTrackList straight off it was for the row art:
    // briefly showing/hiding based on whatever screen is CURRENTLY live,
    // until the promotion/freeze catches up and it flips back - confirmed on
    // a real device as album art flashing in on every row of a revealed
    // album screen mid swipe-forward, then disappearing once the transition
    // committed and ObserveLive resynced it against the (by-then-correct)
    // live VM.
    public static readonly StyledProperty<bool> IsPlaylistModeProperty =
        AvaloniaProperty.Register<TrackListScreenView, bool>(nameof(IsPlaylistMode));

    // Wide enough to put an album's art beside its track list instead of
    // stacked above it - a phone in landscape, or a tablet either way up. 600
    // clears the widest phone in portrait (~430) with room to spare and sits
    // under the narrowest phone in landscape (~667), so the split is exactly
    // "turned sideways or bigger". Driven off this control's own measured
    // width below rather than a screen/orientation API: the layout only cares
    // how much room it actually got, which is also what makes it testable and
    // what makes a resized desktop window behave sensibly for free.
    private const double WideAlbumLayoutMinWidth = 600;

    public static readonly StyledProperty<bool> IsWideAlbumLayoutProperty =
        AvaloniaProperty.Register<TrackListScreenView, bool>(nameof(IsWideAlbumLayout));

    public bool IsWideAlbumLayout
    {
        get => GetValue(IsWideAlbumLayoutProperty);
        private set => SetValue(IsWideAlbumLayoutProperty, value);
    }

    // What the mini player and the tab oval take off the bottom of the screen,
    // and a gap above them. A constant rather than ScreenScrollInset's bottom,
    // which grows when the first song starts and would resize the cover with it.
    private const double BottomChrome = 152;
    private const double BottomChromeInARow = 84;

    // The stacked header under its art - name, artist, buttons - and two songs.
    private const double RoomUnderStackedArt = 233;

    private const double MostStackedArt = 300;
    private const double LeastStackedArt = 160;

    // The words' own top margin (ContentControl.albumText), so the pinned art
    // starts level with them.
    private const double PinnedArtTopGap = 4;

    // How much of the width the pinned art is allowed to take. A landscape
    // phone is height-bound, so the cap never binds there. It exists for the
    // shape where height is the *larger* dimension - a tablet held upright,
    // or a tall desktop window - where filling the height would leave the
    // songs a column an inch wide.
    private const double PinnedArtMaxWidthFraction = 0.4;

    public static readonly StyledProperty<double> PinnedArtSizeProperty =
        AvaloniaProperty.Register<TrackListScreenView, double>(nameof(PinnedArtSize));

    /// <summary>
    /// The side of the album art pinned beside the track list in the wide
    /// layout. Computed here rather than left to the layout system because
    /// nothing in a Grid will size a square off the height it was given: the
    /// art sits in an Auto column, which measures with unconstrained width.
    /// </summary>
    public double PinnedArtSize
    {
        get => GetValue(PinnedArtSizeProperty);
        private set => SetValue(PinnedArtSizeProperty, value);
    }

    public static readonly StyledProperty<Thickness> PinnedArtMarginProperty =
        AvaloniaProperty.Register<TrackListScreenView, Thickness>(nameof(PinnedArtMargin));

    /// <summary>Keeps the pinned art clear of the header, which it does not scroll under.</summary>
    public Thickness PinnedArtMargin
    {
        get => GetValue(PinnedArtMarginProperty);
        private set => SetValue(PinnedArtMarginProperty, value);
    }

    public static readonly StyledProperty<double> StackedArtSizeProperty =
        AvaloniaProperty.Register<TrackListScreenView, double>(nameof(StackedArtSize), MostStackedArt);

    /// <summary>The side of the cover above an album's or a playlist's songs.</summary>
    public double StackedArtSize
    {
        get => GetValue(StackedArtSizeProperty);
        private set => SetValue(StackedArtSizeProperty, value);
    }

    // MobileMainView's ScreenScrollInset: its top is where content starts,
    // below the status bar and the header.
    private static readonly StyledProperty<Thickness> ScrollInsetProperty =
        AvaloniaProperty.Register<TrackListScreenView, Thickness>("ScrollInset");

    private void SizeArt()
    {
        var top = GetValue(ScrollInsetProperty).Top;
        var room = Bounds.Height - top - (MobileMainView.PillsShareARow(Bounds.Size) ? BottomChromeInARow : BottomChrome);
        IsWideAlbumLayout = Bounds.Width >= WideAlbumLayoutMinWidth;
        PinnedArtMargin = new Thickness(16, top + PinnedArtTopGap, 16, 0);
        PinnedArtSize = Math.Max(0, Math.Min(room - PinnedArtTopGap, Bounds.Width * PinnedArtMaxWidthFraction));
        StackedArtSize = Math.Clamp(room - RoomUnderStackedArt, LeastStackedArt, MostStackedArt);
    }

    public IReadOnlyList<TrackRowViewModel> DisplayRows
    {
        get => GetValue(DisplayRowsProperty);
        private set => SetValue(DisplayRowsProperty, value);
    }

    public AlbumTileViewModel? DisplayHeader
    {
        get => GetValue(DisplayHeaderProperty);
        private set => SetValue(DisplayHeaderProperty, value);
    }

    public static readonly StyledProperty<IReadOnlyList<object>> AlbumItemsProperty =
        AvaloniaProperty.Register<TrackListScreenView, IReadOnlyList<object>>(
            nameof(AlbumItems), defaultValue: Array.Empty<object>());

    /// <summary>
    /// An album's songs as the album page lists them: DisplayRows, with a
    /// DiscHeaderRow ahead of each disc where there are several. Empty
    /// outside IsAlbumMode, for the reason DisplayRows' comment gives - the
    /// album list stays in the tree while Songs shows the whole library.
    /// </summary>
    public IReadOnlyList<object> AlbumItems
    {
        get => GetValue(AlbumItemsProperty);
        private set => SetValue(AlbumItemsProperty, value);
    }

    public bool IsAlbumMode
    {
        get => GetValue(IsAlbumModeProperty);
        private set => SetValue(IsAlbumModeProperty, value);
    }

    public bool IsPlaylistMode
    {
        get => GetValue(IsPlaylistModeProperty);
        private set => SetValue(IsPlaylistModeProperty, value);
    }

    public static readonly StyledProperty<bool> IsSongsModeProperty =
        AvaloniaProperty.Register<TrackListScreenView, bool>(nameof(IsSongsMode));

    /// <summary>
    /// Whether this is the flat Songs list - the one shape of this screen in
    /// title order, and so the one with an A-Z bar. From the frame when
    /// frozen, like IsAlbumMode, for the same reason.
    /// </summary>
    public bool IsSongsMode
    {
        get => GetValue(IsSongsModeProperty);
        private set => SetValue(IsSongsModeProperty, value);
    }

    public static readonly StyledProperty<bool> ShowsRowArtistProperty =
        AvaloniaProperty.Register<TrackListScreenView, bool>(nameof(ShowsRowArtist), defaultValue: true);

    /// <summary>
    /// Whether a track row should print its artist under the title - false
    /// when the whole list shares one artist (see ITrackRowHost). Derived
    /// from DisplayRows below rather than from the live ViewModel, so a
    /// frozen one-back screen answers for the rows it is actually showing.
    /// </summary>
    public bool ShowsRowArtist
    {
        get => GetValue(ShowsRowArtistProperty);
        private set => SetValue(ShowsRowArtistProperty, value);
    }

    public static readonly StyledProperty<bool> ShowsRowFileNameProperty =
        AvaloniaProperty.Register<TrackListScreenView, bool>(nameof(ShowsRowFileName));

    /// <summary>
    /// Whether this is the Duplicates page, whose rows name the file in place
    /// of the artist (see ITrackRowHost). From the frame when frozen, like
    /// IsAlbumMode.
    /// </summary>
    public bool ShowsRowFileName
    {
        get => GetValue(ShowsRowFileNameProperty);
        private set => SetValue(ShowsRowFileNameProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BoundsProperty || change.Property == ScrollInsetProperty)
        {
            SizeArt();
        }
        else if (change.Property == DisplayRowsProperty)
        {
            ShowsRowArtist = !ShowsRowFileName && TrackRowViewModel.ArtistIsWorthShowing(DisplayRows);
            AlbumItems = BuildAlbumItems();
        }
        else if (change.Property == ShowsRowFileNameProperty)
        {
            ShowsRowArtist = !ShowsRowFileName && TrackRowViewModel.ArtistIsWorthShowing(DisplayRows);
        }
        else if (change.Property == IsAlbumModeProperty)
        {
            AlbumItems = BuildAlbumItems();
        }
        else if (change.Property == DisplayHeaderProperty || change.Property == ListHeaderProperty)
        {
            WatchCover(DisplayHeader ?? ListHeader);
        }

        if (change.Property == IsAlbumModeProperty || change.Property == IsPlaylistModeProperty
            || change.Property == IsWideAlbumLayoutProperty)
            ShowBackdrop();
    }

    private IReadOnlyList<object> BuildAlbumItems()
    {
        if (!IsAlbumMode)
            return Array.Empty<object>();

        var rows = DisplayRows;
        var discs = DiscHeaders.Starts(rows.Select(r => r.Track).ToList());
        var items = new List<object>(rows.Count + 4);
        for (var i = 0; i < rows.Count; i++)
        {
            if (discs[i] > 0)
                items.Add(new DiscHeaderRow(DiscHeaders.Title(discs[i])));
            items.Add(rows[i]);
        }
        return items;
    }

    // An album's page is washed in its cover's colour by the same rule as Now
    // Playing's sheet (ArtBackdrop.SheetBrush), so the two read as one thing:
    // with no cover, a warm stone put through the same darkening. Follows this screen's own header rather than the live one,
    // like everything else here, and the header's art, which loads after the
    // header itself does. Again when the theme changes, the fallback being the
    // theme's.
    //
    // A playlist's page is washed the same way, by the covers its own cover is
    // made of (AlbumCollage), taken as one picture.
    private AlbumTileViewModel? _cover;
    private AlbumCollage? _collage;

    private void WatchCover(AlbumTileViewModel? header)
    {
        if (_cover != null)
            _cover.PropertyChanged -= Cover_PropertyChanged;
        if (_collage != null)
            _collage.PropertyChanged -= Collage_PropertyChanged;
        _cover = header;
        _collage = header?.Collage;
        if (_cover != null)
            _cover.PropertyChanged += Cover_PropertyChanged;
        if (_collage != null)
            _collage.PropertyChanged += Collage_PropertyChanged;
        ApplyCover();
    }

    private void Collage_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AlbumCollage.CoverArt))
            ApplyCover();
    }

    // The covers the last mosaic was made of: a playlist's header is rebuilt
    // for changes that leave them as they were.
    private IReadOnlyList<Bitmap> _mosaicOf = [];
    private Bitmap? _mosaic;

    private Bitmap? CoverPicture()
    {
        if (_collage == null)
            return _cover?.AlbumArt;

        var covers = _collage.CoverArt ?? [];
        if (!covers.SequenceEqual(_mosaicOf))
        {
            _mosaicOf = covers;
            _mosaic = ArtBackdrop.Mosaic(covers);
        }
        return covers.Count == 0 ? null : _mosaic;
    }

    // An album's page or a playlist's; the flat Songs list is a plain one.
    private void ShowBackdrop()
    {
        AlbumWash.IsVisible = IsAlbumMode || IsPlaylistMode;
        Backdrop.IsVisible = IsPlaylistMode || IsAlbumMode && !IsWideAlbumLayout;
        // The rule between songs, as AlbumPage's own.
        if (IsPlaylistMode && AlbumPage.TryFindResource("AppDividerBrush", out var divider))
            ListPage.Resources["AppDividerBrush"] = divider;
        else
            ListPage.Resources.Remove("AppDividerBrush");
    }

    private void Cover_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AlbumTileViewModel.AlbumArt))
            ApplyCover();
    }

    private void ApplyCover()
    {
        var picture = CoverPicture();
        AlbumWash.Background = ArtBackdrop.SheetBrush(
            _collage?.CoverArt is { Count: > 0 } covers ? ArtBackdrop.DominantColor(covers) : ArtBackdrop.DominantColor(picture));
        BackdropImage.Source = ArtBackdrop.Soft(picture);
    }

    private MobileMainViewModel? _observedVm;

    public TrackListScreenView()
    {
        InitializeComponent();

        Bind(ScrollInsetProperty, this.GetResourceObservable("ScreenScrollInset"));
        ShowBackdrop();
        TrackListBox.TemplateApplied += (_, e) => _listHeader = e.NameScope.Find<Control>("PART_Header");
        LayoutUpdated += (_, _) => SizeBackdrop();
        ActualThemeVariantChanged += (_, _) => ApplyCover();

        // Drag-to-reorder, for a playlist's tracks - the handle it starts
        // from is only on screen in IsPlaylistMode.
        _ = new TrackRowDragReorder(TrackListBox, this, DropIndicator, (dragged, insertBefore) =>
        {
            if (DataContext is MobileMainViewModel vm)
                vm.ReorderCurrentPlaylistRow(dragged, insertBefore);
        });

        // Songs are sorted on the sort-as value of their title, artist or album
        // with punctuation stripped (TrackListBuilder), so the letter is worked
        // out the same way. Only ever asked while live: a frozen screen is the
        // one behind, and cannot be touched.
        IndexBar.IndexOfLetter = letter => _observedVm is { } vm
            ? AlphabetIndex.FirstIndexFor(DisplayRows,
                r => AlphabetIndex.LetterOf(vm.SongLetterText(r.Track), skipPunctuation: true), letter,
                descending: vm.SongsRunZToA)
            : -1;
    }

    // Called by ScreenStackPanel whenever this instance is the CURRENT
    // screen - subscribes to the shared VM so DisplayRows/DisplayHeader/
    // IsAlbumMode keep following it live, exactly like the old direct
    // bindings did (a rescan/download completing while sitting on this
    // screen still needs to show up immediately, not just at the next
    // navigation change).
    public void ObserveLive(MobileMainViewModel vm)
    {
        if (ReferenceEquals(_observedVm, vm))
        {
            RefreshFromLive();
            return;
        }

        Detach();
        _observedVm = vm;
        vm.PropertyChanged += OnObservedVmChanged;
        vm.Main.PropertyChanged += OnObservedVmChanged;
        RefreshFromLive();
    }

    // Called by ScreenStackPanel when this instance is demoted to "one
    // back" - stops following the live VM and freezes at exactly what the
    // frame captured on the way out. See this class's own DisplayRows doc
    // comment for why.
    public void Freeze(MobileNavigationFrame frame)
    {
        Detach();
        DisplayRows = frame.FrozenRows ?? Array.Empty<TrackRowViewModel>();
        DisplayHeader = frame.FrozenHeader;
        IsAlbumMode = frame.IsAlbumTrackList;
        IsPlaylistMode = frame.IsPlaylistTrackList;
        IsSongsMode = frame.Tab == MobileTab.Songs && !IsAlbumMode;
        ShowsRowFileName = frame.IsDuplicatesList;
        ListHeader = IsPlaylistMode ? frame.FrozenHeader : null;
    }

    // ScreenControlFactory calls this when evicting a cached instance from
    // its LRU, so a control nobody references anymore doesn't leak a live
    // subscription to the VM.
    public void Detach()
    {
        if (_observedVm == null)
            return;
        _observedVm.PropertyChanged -= OnObservedVmChanged;
        _observedVm.Main.PropertyChanged -= OnObservedVmChanged;
        _observedVm = null;
    }

    private void OnObservedVmChanged(object? sender, PropertyChangedEventArgs e) => RefreshFromLive();

    private void RefreshFromLive()
    {
        if (_observedVm == null)
            return;
        IsAlbumMode = _observedVm.IsShowingAlbumTrackList;
        IsPlaylistMode = _observedVm.IsShowingPlaylistTracks;
        IsSongsMode = _observedVm.SelectedTab == MobileTab.Songs && !IsAlbumMode;
        ShowsRowFileName = _observedVm.Main.IsShowingDuplicateSongs;
        // Letters while sorted on a name, dots on Year or Date Added. Left as
        // they were on Freeze: the sort cannot change behind a pushed screen.
        IndexBar.ShowsLetters = _observedVm.SongsAreAlphabetical;
        IndexBar.LettersDescending = _observedVm.SongsRunZToA;
        DisplayRows = IsAlbumMode ? _observedVm.AlbumDetailRows : _observedVm.Main.Rows;
        DisplayHeader = _observedVm.CurrentAlbumHeader;
        ListHeader = _observedVm.CurrentPlaylistHeader;
    }

    // The blurred cover (Backdrop in the XAML) is the page's and stays put,
    // but fades out under the header's words, wherever they wrap to - so it
    // is as tall as the stacked header stands with nothing scrolled: the
    // scroller's inset above it, then the header itself. From layout bounds,
    // which a scroll or a pull does not move.
    private Control? _listHeader;

    private void SizeBackdrop()
    {
        var height = IsPlaylistMode
            ? TrackListBox.Padding.Top + (_listHeader?.Bounds.Bottom ?? 0)
            : AlbumContent.Margin.Top + StackedHeader.Bounds.Bottom;
        if (Backdrop.Height != height)
            Backdrop.Height = height;
    }
}
