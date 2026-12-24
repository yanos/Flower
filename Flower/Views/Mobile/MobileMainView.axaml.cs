using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.Platform;
using Flower.Services;
using Flower.ViewModels.Mobile;

namespace Flower.Views.Mobile;

public partial class MobileMainView : UserControl
{
    public MobileMainView()
    {
        InitializeComponent();
        SizeText();
        LayOutTabs();
        ScreenStack.Settled += (_, _) => EmptyStateHost.IsVisible = true;
        ScreenStack.Moving += (_, _) => EmptyStateHost.IsVisible = false;
        ScreenStack.Moving += (_, _) => AnnounceScreen();

        // handledEventsToo: the screens' swipe gesture takes the press for
        // itself, and a tap on the empty part of a screen still has to reach
        // this.
        AddHandler(PointerPressedEvent, DismissKeyboardOnEmptyTap, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(ScrollGestureEvent, DismissKeyboardOnScroll, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerPressedEvent, CloseEmptyFilterOnPressElsewhere, RoutingStrategies.Tunnel, handledEventsToo: true);

        SizeChanged += (_, _) => ArrangePills();
        TabGrid.SizeChanged += (_, _) => FitTabNames();
        MiniPlayerPlayPause.Width = MiniPlayerPlayPause.Height = LeastTarget;
        MiniPlayerNext.MinWidth = MiniPlayerNext.MinHeight = LeastTarget;

        MiniPlayerHost.RenderTransform = _miniPlayerTransform;
        _ = new SwipeUpGesture(MiniPlayerOval, () => (DataContext as MobileMainViewModel)?.OpenNowPlayingCommand.Execute(null));
        NowPlayingSheet.PropertyChanged += (_, e) =>
        {
            if (e.Property == SlidingSheet.IsOpenProperty)
            {
                TuckMiniPlayer(NowPlayingSheet.IsOpen);
                UpdateTabBarOnArt();
            }
        };

        foreach (var sheet in Root.Children.OfType<SlidingSheet>())
            sheet.PropertyChanged += (_, e) =>
            {
                if (e.Property == SlidingSheet.IsCoveringProperty)
                    UpdateCovered();
                else if (e.Property == SlidingSheet.IsOpenProperty)
                {
                    Root.RefreshReachable();
                    MiniPlayerHost.RefreshReachable();
                    AnnounceScreen();
                }
            };

        Root.IsReachable = IsReachableUnderSheets;
        MiniPlayerHost.IsReachable = _ => !NowPlayingSheet.IsOpen;
        _announceScreen.Tick += (_, _) =>
        {
            _announceScreen.Stop();
            PlatformAccessibility.Current?.ScreenChanged();
        };
    }

    // ── The phone's text size ─────────────────────────────────────────────

    private void SizeText()
    {
        var scale = PlatformAccessibility.Current?.TextScale ?? 1;
        PhoneText.Apply(Resources, scale);
        FontSize = PhoneText.Scaled(14, scale);
        Classes.Set("largeText", PhoneText.IsLarge(scale));
        FitTabNames();
    }

    private void Accessibility_Changed(object? sender, EventArgs e) => SizeText();

    // ── What a full-bleed sheet hides ─────────────────────────────────────
    //
    // Everything declared before the topmost sheet that is open and at rest
    // over the whole window (SlidingSheet.IsCovering) is out of sight, and is
    // taken out of the picture: the compositor has no idea an opaque sheet
    // hides what is under it, so the screen behind Track Info - an album page,
    // its backdrop and its header's blur - and the mini player and tabs were
    // all drawn again on every frame Track Info scrolled. At no opacity they
    // are skipped, while staying laid out and where they were, so the moment
    // the sheet starts to leave (or a finger drags it aside) they are back
    // exactly as they were.
    //
    // Held at Animation priority, above every local value, and released
    // rather than overwritten: the mini player and the card sheets set their
    // own opacity as they animate, and theirs is what they go back to.
    private readonly List<IDisposable> _covered = [];

    private void UpdateCovered()
    {
        foreach (var cover in _covered)
            cover.Dispose();
        _covered.Clear();

        var children = Root.Children;
        var top = -1;
        for (var i = children.Count - 1; i >= 0; i--)
        {
            if (children[i] is SlidingSheet { IsCovering: true })
            {
                top = i;
                break;
            }
        }

        for (var i = 0; i < top; i++)
        {
            if (children[i].SetValue(OpacityProperty, 0d, BindingPriority.Animation) is { } cover)
                _covered.Add(cover);
        }
    }

    // ── What a screen reader finds ────────────────────────────────────────
    //
    // Nothing declared before the topmost open sheet, card or full-bleed, and
    // no sheet on its way out. Off IsOpen rather than IsCovering, so it holds
    // from the start of the slide.
    private bool IsReachableUnderSheets(Control child)
    {
        if (child is SlidingSheet { IsOpen: false })
            return false;

        var top = Root.Children.OfType<SlidingSheet>().LastOrDefault(sheet => sheet.IsOpen);
        return top == null || Root.Children.IndexOf(child) >= Root.Children.IndexOf(top);
    }

    // Once the slide (280ms) is over, so the phone reads where things came to
    // rest. Started again by each one, for a sheet that replaces another.
    private readonly DispatcherTimer _announceScreen = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private void AnnounceScreen()
    {
        if (PlatformAccessibility.Current == null)
            return;
        _announceScreen.Stop();
        _announceScreen.Start();
    }

    // A tap on empty space puts a screen's text box down - the search box,
    // or a playlist's name - and the keyboard with it: a phone keyboard has
    // no key of its own for that, and it covers the bottom of the results.
    // Only the screens' boxes, not a sheet's, and only a tap on nothing:
    // a press on a control goes to that control. A row, a tab or the box's
    // own clear button keeps the focus - the Search tab in particular hands
    // it straight back (SearchTab_Click), which would flicker the keyboard
    // down and up again. With no call to hide the keyboard in Avalonia,
    // clearing focus is what drops it on both phones.
    private void DismissKeyboardOnEmptyTap(object? sender, PointerPressedEventArgs e)
    {
        if (ScreenBoxFocus() is not { } focus)
            return;

        for (var v = e.Source as Visual; v != null; v = v.GetVisualParent())
        {
            if (v is Button or TextBox)
                return;
        }

        focus.Focus(null);
    }

    // A screen scrolled by a finger puts its box down too, as a phone's own
    // lists do. The press that began it kept the focus if it landed on a row
    // (above), which is most of a list, so the keyboard and the search
    // suggestions stayed up over a list being scrolled under them.
    private void DismissKeyboardOnScroll(object? sender, ScrollGestureEventArgs e) =>
        ScreenBoxFocus()?.Focus(null);

    // The focus manager, while a screen's text box holds the focus.
    private IFocusManager? ScreenBoxFocus() =>
        TopLevel.GetTopLevel(this)?.FocusManager is { } focus
        && focus.GetFocusedElement() is TextBox box
        && ScreenStack.IsVisualAncestorOf(box)
            ? focus
            : null;

    // A filter pulled open and left empty goes as soon as anything else is
    // pressed - a row, a tile, a tab, or nothing at all. The box keeps its
    // focus through a press on a row (above), so its losing focus is not
    // enough on its own to notice one. The press itself is left alone: the
    // row still opens, the tab still switches.
    private void CloseEmptyFilterOnPressElsewhere(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MobileMainViewModel { IsScreenFilterOpen: true, ActiveScreenFilter: null } vm)
            return;

        var source = e.Source as Visual;
        if (source?.FindAncestorOfType<ScreenSlot>(includeSelf: true) is { } slot && slot.IsInFilterOval(source))
            return;

        vm.CloseScreenFilterIfEmpty();
    }

    // ── The mini player under the tab oval ────────────────────────────────
    //
    // Now Playing keeps the tab oval over it but not the mini player, which is
    // only a smaller copy of the sheet. So the mini player slides down behind
    // the tab oval as the sheet opens and back up out of it as the sheet
    // closes, both alongside the sheet's own slide rather than after it: the
    // oval is drawn over the sheet, so there is nothing to wait for.
    //
    // It comes to rest centred on the tab oval, which is at least its size, so
    // it is wholly behind it - sideways, when the two are in one row. Faded out over the end of the way down
    // and in over the start of the way up, or its shadow would still ring the
    // tab oval while it sits there. A RenderTransform rather than a margin, so
    // BottomChrome keeps its height and ScreenScrollInset does not move under
    // the sheet.
    //
    // A manual AnimationClock tween, like SlidingSheet's, and for its reason:
    // an Avalonia Animation of a TranslateTransform throws on real iOS.
    private const double MiniPlayerTuckMs = 280;

    // The share of the slide the fade takes, at the end going down and at the
    // start coming up - by then or from then on, most of it is behind the oval.
    private const double MiniPlayerFadeShare = 0.35;

    private readonly TranslateTransform _miniPlayerTransform = new();

    // From where the mini player sits to centred on the tab oval. Both are
    // children of Pills, so their bounds share one origin.
    private Vector MiniPlayerTuck => TabBar.Bounds.Center - MiniPlayerHost.Bounds.Center;

    // How much of that way it has gone.
    private double _miniPlayerTucked;

    private void PlaceMiniPlayer()
    {
        var tuck = MiniPlayerTuck;
        _miniPlayerTransform.X = tuck.X * _miniPlayerTucked;
        _miniPlayerTransform.Y = tuck.Y * _miniPlayerTucked;
        MiniPlayerHost.Opacity = Math.Clamp((1 - _miniPlayerTucked) / MiniPlayerFadeShare, 0, 1);
    }

    private IDisposable? _miniPlayerEasing;

    private void TuckMiniPlayer(bool tucked)
    {
        _miniPlayerEasing?.Dispose();
        MiniPlayerHost.IsHitTestVisible = !tucked;
        MiniPlayerTitle.IsPaused = tucked;

        var from = _miniPlayerTucked;
        var to = tucked ? 1 : 0;

        if (ReducedMotion.IsOn)
        {
            _miniPlayerEasing = null;
            _miniPlayerTucked = to;
            PlaceMiniPlayer();
            return;
        }

        _miniPlayerEasing = AnimationClock.Current.Subscribe(elapsed =>
        {
            var t = Math.Min(1.0, elapsed.TotalMilliseconds / MiniPlayerTuckMs);
            var p = ScreenEasing.EaseOut(t);
            // The way there is read every frame rather than once: a mini player
            // that has only just appeared (a track started a moment ago) has not
            // been laid out yet when the sheet opens, and its bounds say it is
            // nowhere. The fade goes by how far it is, not by time, so a
            // reversal halfway picks it up where the slide is.
            _miniPlayerTucked = from + (to - from) * p;
            PlaceMiniPlayer();

            if (t >= 1.0)
            {
                _miniPlayerEasing?.Dispose();
                _miniPlayerEasing = null;
            }
        });
    }

    private const double TabBarInsetOverlap = 14;
    private const double TabBarMinimumBottomMargin = 12;

    // Past the top of the mini player, so a list's last row comes to rest a
    // little above it rather than touching it.
    private const double BottomChromeClearance = 8;

    // The screens' scrollers leave this much room past their last item (the
    // screenScroll style), which has to follow the floating stack's height as
    // the mini player appears and the safe area changes. The top is the
    // see-through header band plus the gap after it, neither of which moves.
    //
    // A mini player tucked under the tab oval follows it too, or one that
    // appeared while the sheet was up would be left where the stack used to be.
    //
    // The top is also the status bar's height: the screens run up under it
    // (SheetBleed), so a list starts that much further down to begin
    // below the header rather than under the clock.
    private void BottomChrome_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _bottomChromeHeight = e.NewSize.Height;
        UpdateScreenScrollInset();
        PlaceMiniPlayer();
    }

    // ── The two pills, stacked or in a row ────────────────────────────────
    //
    // Stacked, they took a third of a phone on its side, so there they share
    // one row, the tabs a little the wider for their names.
    private const double LeastRowWidth = 600;
    private const double MostRowHeight = 500;
    private const double MostRowLength = 760;
    private const double RowPillHeight = 56;
    private const double TabPillHeight = 68;
    private const double TabShareOfRow = 0.57;

    public static bool PillsShareARow(Size screen) =>
        screen.Width >= LeastRowWidth && screen.Height is > 0 and < MostRowHeight;

    private void ArrangePills()
    {
        // Not the whole bottom inset: the home indicator is a thin line at the
        // very bottom of that inset, so the oval can come most of the way down
        // into it before it crowds it. On a phone with no inset at all it
        // still floats clear of the edge.
        var bottom = Math.Max(TabBarMinimumBottomMargin, _safeArea.Bottom - TabBarInsetOverlap);
        var inRow = PillsShareARow(Bounds.Size);
        TabBar.Classes.Set("inRow", inRow);
        TabOval.Height = inRow ? RowPillHeight : TabPillHeight;
        TabOval.CornerRadius = new CornerRadius(TabOval.Height / 2);

        if (inRow)
        {
            var length = Math.Min(Bounds.Width - _safeArea.Left - _safeArea.Right - 24, MostRowLength) - Pills.Spacing;
            Pills.Orientation = Orientation.Horizontal;
            Pills.HorizontalAlignment = HorizontalAlignment.Center;
            TabBar.Width = Math.Floor(length * TabShareOfRow);
            MiniPlayerHost.Width = length - TabBar.Width;
            TabBar.Margin = MiniPlayerHost.Margin = new Thickness(0, 0, 0, bottom);
        }
        else
        {
            // 12 to each side of both: the two ovals are the same length, which
            // takes the same margin as well as the same star columns - see
            // MobileMainView.axaml's comment on either of them.
            Pills.Orientation = Orientation.Vertical;
            Pills.HorizontalAlignment = HorizontalAlignment.Stretch;
            TabBar.Width = MiniPlayerHost.Width = double.NaN;
            TabBar.Margin = new Thickness(12, 0, 12, bottom);
            MiniPlayerHost.Margin = new Thickness(12, 0);
        }
        UpdateNowPlayingInset();
    }

    private double _bottomChromeHeight;
    private double _statusBarHeight;

    private void UpdateScreenScrollInset()
    {
        var top = _statusBarHeight + ScreenSlot.HeaderHeight + ScreenSlot.ContentGap;
        Resources["ScreenScrollInset"] = new Thickness(0, top, 0, _bottomChromeHeight + BottomChromeClearance);
    }

    // The Now Playing sheet runs under the tab oval, so its content stops this
    // far above it, the sheet's own bottom margin included.
    private const double NowPlayingTabBarClearance = 20;

    private void TabBar_SizeChanged(object? sender, SizeChangedEventArgs e) => UpdateNowPlayingInset();

    // The sides as well: the sheet runs out over the landscape insets
    // (SheetBleed), so its content comes back in by them.
    private void UpdateNowPlayingInset() =>
        Resources["NowPlayingBottomInset"] = new Thickness(_safeArea.Left, 0, _safeArea.Right, TabBar.Bounds.Height + TabBar.Margin.Bottom + NowPlayingTabBarClearance);

    private Thickness _safeArea;

    private IInsetsManager? _insets;

    // The phone would lay this view out inside the safe area, leaving a strip
    // between the tab bar and the bottom of the screen. So the view takes the
    // whole screen and applies the insets itself: top, left and right as its
    // own Padding, the bottom one inside the tab bar, whose background then
    // runs down behind the home indicator.
    //
    // The sheets span every row and run down behind the home indicator too;
    // each keeps its content clear of the inset itself (SheetBottomInset).
    //
    // The top level is painted with the screens' own brush as well, for any
    // platform that shows it despite the preference (a status bar strip).
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (PlatformAccessibility.Current is { } settings)
            settings.Changed += Accessibility_Changed;
        SizeText();
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        topLevel[!TopLevel.BackgroundProperty] = new DynamicResourceExtension("AppBackgroundBrush");

        _insets = topLevel.InsetsManager;
        if (_insets is null)
            return;

        TopLevel.SetAutoSafeAreaPadding(this, false);
        _insets.DisplayEdgeToEdgePreference = true;
        _insets.SafeAreaChanged += OnSafeAreaChanged;
        ApplySafeArea(_insets.SafeAreaPadding);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (PlatformAccessibility.Current is { } settings)
            settings.Changed -= Accessibility_Changed;

        if (_insets is not null)
        {
            _insets.SafeAreaChanged -= OnSafeAreaChanged;
            _insets = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e) => ApplySafeArea(e.SafeAreaPadding);

    private void ApplySafeArea(Thickness safeArea)
    {
        _safeArea = safeArea;
        Padding = new Thickness(safeArea.Left, safeArea.Top, safeArea.Right, 0);

        // The sheets undo all of that padding but the bottom, which they
        // never had - see SheetBleed in the XAML. In landscape the side insets
        // are the notch's and the home indicator's width, and padding a sheet
        // by them left a bar of plain background either side of its colour.
        Resources["SheetBleed"] = new Thickness(-safeArea.Left, -safeArea.Top, -safeArea.Right, 0);
        Resources["SheetSideBleed"] = new Thickness(-safeArea.Left, 0, -safeArea.Right, 0);
        // The screen stack bleeds the same way, and each screen comes back in.
        Resources["ScreenSideInset"] = new Thickness(safeArea.Left, 0, safeArea.Right, 0);

        // The screens alone run back up under the status bar, so what they
        // show scrolls on beneath the clock rather than stopping at a strip
        // of background; the sheets keep the padding above. Each screen then
        // puts its header, and the start of its list, back below it.
        _statusBarHeight = safeArea.Top;
        Resources["ScreenStackBleed"] = new Thickness(0, -safeArea.Top, 0, 0);
        Resources["StatusBarInset"] = new Thickness(0, safeArea.Top, 0, 0);
        Resources["HeaderBlurHeight"] = safeArea.Top + ScreenSlot.HeaderHeight;
        UpdateScreenScrollInset();
        ArrangePills();

        // Every sheet's background runs down to the very bottom edge, under
        // the home indicator, and only what is on it keeps clear of the inset -
        // SheetBottomInset, which a card puts on its content and a whole-screen
        // sheet (Settings, Track Info) takes as its own Padding. Now Playing
        // takes NowPlayingBottomInset instead, the tab oval over it.
        // It carries the side insets too, which every sheet taking it bleeds
        // over: a card's background runs edge to edge, its rows stay clear of
        // the notch.
        Resources["SheetBottomInset"] = new Thickness(safeArea.Left, 0, safeArea.Right, safeArea.Bottom);
        // Settings, which scrolls as a screen does - up under its back button
        // and the clock - starts its content where a screen's starts, and ends
        // it clear of the home indicator.
        Resources["SheetScrollInset"] = new Thickness(0, safeArea.Top + ScreenSlot.HeaderHeight + ScreenSlot.ContentGap, 0, safeArea.Bottom + 16);
    }

    // ── Tab bar ───────────────────────────────────────────────────────
    //
    // Every tab is declared in the XAML; the ones the user chose go into
    // TabGrid's columns in their order, and the rest are left out of the tree
    // rather than hidden, so nothing that walks the bar finds a tab that is
    // not in it. See MobileMainViewModel.VisibleTabs.
    private MobileMainViewModel? _tabsSource;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_tabsSource != null)
            _tabsSource.PropertyChanged -= TabsSource_PropertyChanged;
        _tabsSource = DataContext as MobileMainViewModel;
        if (_tabsSource != null)
            _tabsSource.PropertyChanged += TabsSource_PropertyChanged;
        LayOutTabs();
        UpdateTabBarOnArt();
    }

    private void TabsSource_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileMainViewModel.VisibleTabs) or nameof(MobileMainViewModel.ShowTabLabels))
            LayOutTabs();
        else if (e.PropertyName == nameof(MobileMainViewModel.IsShowingAlbumTrackList))
            UpdateTabBarOnArt();
    }

    // Over Now Playing, and over an album's or a playlist's page, all washed in a
    // cover's colour, the tab oval lets that colour through and draws
    // everything on it white (the .onArt styles in the XAML) - and so does
    // the mini player over an album, Now Playing being where it tucks away.
    private void UpdateTabBarOnArt()
    {
        var onAlbum = _tabsSource is { IsShowingAlbumTrackList: true } or { IsShowingPlaylistTracks: true };
        TabBar.Classes.Set("onArt", NowPlayingSheet.IsOpen || onAlbum);
        // No tab is the one showing while the sheet is over them all.
        TabBar.Classes.Set("underSheet", NowPlayingSheet.IsOpen);
        MiniPlayerHost.Classes.Set("onArt", onAlbum);
        foreach (var tab in Enum.GetValues<MobileTab>())
            TabButton(tab).IsUnderSheet = NowPlayingSheet.IsOpen;
    }

    private void LayOutTabs()
    {
        var tabs = _tabsSource?.VisibleTabs ?? MobileTabs.Default;
        var labels = _tabsSource?.ShowTabLabels ?? true;
        TabGrid.Children.Clear();
        TabGrid.ColumnDefinitions.Clear();
        for (var i = 0; i < tabs.Count; i++)
        {
            var button = TabButton(tabs[i]);
            button.Classes.Set("compact", tabs.Count > MobileTabs.RoomyShown);
            button.Classes.Set("iconsOnly", !labels);
            TabGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetColumn(button, i);
            TabGrid.Children.Add(button);
        }
        FitTabNames();
    }

    // The names follow the phone's text size as far as the longest fits its
    // column, and no further than leaves the icon its room. One size for all
    // of them. At the usual size the styles in the XAML say it all.
    private const double MostTabName = 15;
    private const double MostTabNameInRow = 13;
    private const double TabNameSides = 3;

    // The least a finger is asked to hit: each platform's own guideline.
    private static readonly double LeastTarget = OperatingSystem.IsAndroid() ? 48 : 44;

    private void FitTabNames()
    {
        var tabs = TabGrid.Children.OfType<TabButton>().ToList();
        if (tabs.Count == 0 || TabGrid.Bounds.Width <= 0)
            return;

        var usual = tabs.Count > MobileTabs.RoomyShown ? 11d : 12d;
        var names = tabs.Select(t => t.GetLogicalDescendants().OfType<TextBlock>().First()).ToList();
        var column = TabGrid.Bounds.Width / tabs.Count;
        var longest = names.Max(n => new FormattedText(n.Text ?? "", CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, new Typeface(n.FontFamily, n.FontStyle, n.FontWeight), 1, null).Width);
        var wanted = Math.Min(usual * (PlatformAccessibility.Current?.TextScale ?? 1),
            TabBar.Classes.Contains("inRow") ? MostTabNameInRow : MostTabName);
        var size = Math.Min(wanted, (column - 1) / longest);

        var iconsOnly = _tabsSource?.ShowTabLabels == false;
        var larger = size > usual && !iconsOnly;
        var usualWidth = tabs.Count > MobileTabs.RoomyShown ? 45d : 52d;
        var width = Math.Min(column, Math.Max(LeastTarget,
            larger ? Math.Max(52, longest * size + 2 * TabNameSides) : usualWidth));
        for (var i = 0; i < tabs.Count; i++)
        {
            if (larger)
                names[i].FontSize = size;
            else
                names[i].ClearValue(TextBlock.FontSizeProperty);

            var widened = larger || LeastTarget > usualWidth;
            if (widened)
                tabs[i].Width = width;
            else
                tabs[i].ClearValue(WidthProperty);

            // Without its name a tab is a circle.
            if (widened && iconsOnly)
                tabs[i].Height = width;
            else
                tabs[i].ClearValue(HeightProperty);
        }
    }

    private TabButton TabButton(MobileTab tab) => tab switch
    {
        MobileTab.Home => HomeTab,
        MobileTab.Songs => SongsTab,
        MobileTab.Albums => AlbumsTab,
        MobileTab.Artists => ArtistsTab,
        MobileTab.Playlists => PlaylistsTab,
        MobileTab.Queue => QueueTab,
        MobileTab.Search => SearchTab,
        MobileTab.History => HistoryTab,
        _ => throw new ArgumentOutOfRangeException(nameof(tab)),
    };

    // Tapping the Search tab icon while already on the Search tab is a no-op
    // as far as SelectTabCommand/SelectedTab's setter are concerned (it
    // guards against reassigning the same tab - see MobileMainViewModel), so
    // it never re-fires NavigationChanged (the sync point ScreenStackPanel's
    // own auto-focus runs off - see SyncToCurrentFrame). Handled here
    // instead, directly off the button's own Click - covers tapping the icon
    // again after scrolling the results (which blurs the box) or after
    // dismissing the keyboard, to bring focus (and the keyboard) straight
    // back rather than requiring a tap on the box itself.
    private void SearchTab_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MobileMainViewModel { SelectedTab: MobileTab.Search })
            ScreenStack.FocusSearchBoxIfShowing();
    }
}
