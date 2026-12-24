using System;
using System.ComponentModel;

using Avalonia.Controls;

using Flower.ViewModels;

namespace Flower.Controls;

// The album card under a row of covers (AlbumGridRowViewModel); what is in it is
// AlbumDetails'. Rows are
// recycled as the list scrolls, so DataContext changes repeatedly on the same
// card - the PropertyChanged subscription below is swapped, not just added,
// each time to avoid leaking one per recycle.
public partial class AlbumExpansionCard : UserControl
{
    private AlbumGridRowViewModel? _row;

    public AlbumExpansionCard()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Expansion.PropertyChanged += (_, e) =>
        {
            if (e.Property == RevealDecorator.RevealProperty)
                ShowDetails();
        };
    }

    // How much of the card shows, from 0 to 1 - or past it, for a moment, when
    // an album gives way to a shorter one (ExpansionReveal).
    public double Reveal
    {
        get => Expansion.Reveal;
        set => Expansion.Reveal = value;
    }

    // How tall the card is once open, however much of it shows now.
    public double FullHeight => Expansion.FullHeight;

    // How tall the card is drawn right now, mid-animation included.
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

        Reveal = IsOpen ? 1 : 0;
        ShowDetails();
    }

    // Opening and closing are the page's to animate, along with the scroll
    // that goes with them (ExpansionReveal). The album only has to be there
    // for the page to find out how tall it is.
    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AlbumGridRowViewModel.IsExpanded))
            ShowDetails();
    }

    // The album comes up out of the card's colour as the card unfolds, and
    // sinks back into it ahead of the card closing. Folded away, it is out of
    // the way of Tab and of screen readers too, not just out of sight.
    private void ShowDetails()
    {
        Details.IsVisible = IsOpen || Reveal > 0;
        Details.Opacity = Math.Clamp((Reveal - 0.1) / 0.5, 0, 1);
    }
}
