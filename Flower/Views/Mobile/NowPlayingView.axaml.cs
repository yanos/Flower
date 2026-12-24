using System;
using System.ComponentModel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Flower.Controls;
using Flower.Services;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

namespace Flower.Views.Mobile;

public partial class NowPlayingView : UserControl
{
    private CurrentlyPlayingControlViewModel? _playing;

    public NowPlayingView()
    {
        InitializeComponent();
        // The menu every screen has, holding the song playing's own entries.
        NowPlayingMenu.Sections = () => (DataContext as MobileMainViewModel)?.BuildNowPlayingMenu() ?? [];

        DataContextChanged += (_, _) => WatchCover((DataContext as MobileMainViewModel)?.CurrentlyPlaying);
        ActualThemeVariantChanged += (_, _) => ApplyCover();
        LayoutUpdated += (_, _) => SizeBackdrop();
        SizeChanged += (_, _) => SizeText();
        SizeText();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (PlatformAccessibility.Current is { } settings)
            settings.Changed += Accessibility_Changed;
        SizeText();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (PlatformAccessibility.Current is { } settings)
            settings.Changed -= Accessibility_Changed;
        base.OnDetachedFromVisualTree(e);
    }

    private void Accessibility_Changed(object? sender, EventArgs e) => SizeText();

    // Shorter than this, the phone is on its side, and the controls only just
    // fit beside the cover: a one-line title, no larger text and no volume.
    private const double LeastFullHeight = 500;

    // How far the phone's text size is followed. The title is large to begin
    // with, and past this a long word no longer fits a line.
    private const double MostTextScale = 2;
    private const double MostTitleScale = 1.5;

    private void SizeText()
    {
        var onItsSide = Bounds.Height is > 0 and < LeastFullHeight;
        var scale = Math.Min(PlatformAccessibility.Current?.TextScale ?? 1, onItsSide ? 1 : MostTextScale);

        var title = 28 * Math.Min(scale, MostTitleScale);
        Resources["NowPlayingTitleSize"] = title;
        Resources["NowPlayingTitleLine"] = onItsSide ? title : Math.Round(title * 1.2);
        Resources["NowPlayingTextSize"] = 16 * scale;
        Resources["NowPlayingTimeSize"] = 14 * scale;
        TitleText.MaxLines = onItsSide ? 1 : 2;
        // Room for the album's touch area above the seek bar's.
        Seek.Margin = new Thickness(0, onItsSide ? 8 : 32, 0, 0);
        VolumeRow.IsVisible = !onItsSide && !OperatingSystem.IsIOS();
    }

    private void Star_Click(object? sender, RoutedEventArgs e) => _playing?.ToggleStar();

    // The artist's touch area reaches up under the title.
    private void Title_Tapped(object? sender, TappedEventArgs e)
    {
        if (!ArtistLink.IsVisible || CopyText.OpenMenu(TitleText) is not null)
            return;
        if (new Rect(ArtistLink.Bounds.Size).Contains(e.GetPosition(ArtistLink)))
            ArtistLink.Command?.Execute(null);
    }

    private void WatchCover(CurrentlyPlayingControlViewModel? playing)
    {
        if (_playing != null)
            _playing.PropertyChanged -= Playing_PropertyChanged;
        _playing = playing;
        if (_playing != null)
            _playing.PropertyChanged += Playing_PropertyChanged;
        ApplyCover();
    }

    private void Playing_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CurrentlyPlayingControlViewModel.AlbumArt))
            ApplyCover();
    }

    // The sheet is washed in the cover's colour, and with no cover in the
    // colour ArtBackdrop falls back to - the theme's pressed accent, put
    // through the same darkening - so it is always a colour white reads on,
    // and everything on it is drawn the one way. Resolved for the theme in
    // use, and again when it changes, since the accent is the theme's.
    // The blurred cover over it is the album page's (ArtBackdrop.Soft).
    private void ApplyCover()
    {
        Background = ArtBackdrop.SheetBrush(ArtBackdrop.DominantColor(_playing?.AlbumArt));
        BackdropImage.Source = ArtBackdrop.Soft(_playing?.AlbumArt);
    }

    // The blurred cover reaches down to whichever ends lower, the cover or
    // the names - the names under it upright, the cover when the phone is
    // turned and they sit beside it - so it fades out under the words.
    private void SizeBackdrop()
    {
        var cover = CoverFrame.TranslatePoint(new Point(0, CoverFrame.Bounds.Height), this)?.Y ?? 0;
        var names = Names.TranslatePoint(new Point(0, Names.Bounds.Height), this)?.Y ?? 0;
        var height = Math.Max(cover, names);
        if (Backdrop.Height != height)
            Backdrop.Height = height;
    }
}
