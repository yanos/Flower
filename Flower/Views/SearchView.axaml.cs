using System;
using System.Collections.Generic;
using System.ComponentModel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Microsoft.Extensions.Logging;

using Flower.Controls;
using Flower.Services;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

namespace Flower.Views;

// See the markup. A search is remembered as the phone remembers one: when the
// box is left with something in it, Return pressed in it, or a result opened -
// never on each keystroke, or every prefix of a word would be kept as a
// search of its own.
public partial class SearchView : UserControl
{
    public SearchView()
    {
        InitializeComponent();
        _handover = new SuggestionHandover(Fill);
    }

    private MainViewModel? Main => DataContext as MainViewModel;

    private SearchViewModel? _search;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_search is not null)
            _search.PropertyChanged -= Search_PropertyChanged;
        _search = Main?.Search;
        if (_search is not null)
            _search.PropertyChanged += Search_PropertyChanged;
    }

    // The box's suggestions, handed over only when it asked: see
    // SuggestionHandover.

    private readonly SuggestionHandover _handover;

    private void Box_Populating(object? sender, PopulatingEventArgs e)
    {
        e.Cancel = true;
        _handover.Asked(e.Parameter);
    }

    private void Box_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Box.SelectedItem is not null)
            _handover.Picked();
    }

    private void Search_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchViewModel.Suggestions) && _search is not null)
            _handover.Arrived(_search.Suggestions);
    }

    private void Fill(IReadOnlyList<SearchSuggestion> suggestions)
    {
        Box.ItemsSource = suggestions;
        Box.PopulateComplete();
    }

    // From the container's factory the view model carries, as every view
    // XAML instantiates reaches its logger.
    private ILogger Logger => Main!.LoggerFactory.CreateLogger<SearchView>();

    // Cmd/Ctrl+S and the View menu's Search: the page shown, the box ready to
    // type in. Posted, since the page was hidden a moment ago.
    public void FocusBox() => Dispatcher.UIThread.Post(() => Box.Focus());

    private void Box_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            Main?.Search.Remember();
    }

    private void Box_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (Main?.Search is { HasQuery: true } search)
            search.Remember();
    }

    private void Album_Click(object? sender, RoutedEventArgs e)
    {
        if (Main is not { } vm || (sender as Control)?.DataContext is not AlbumTileViewModel tile)
            return;
        vm.Search.Remember();
        vm.ShowAlbumAsync(tile).Forget(Logger, "Opening an album from Search");
    }

    private void Artist_Click(object? sender, RoutedEventArgs e)
    {
        if (Main is not { } vm || (sender as Control)?.DataContext is not ArtistPickerRow artist)
            return;
        vm.Search.Remember();
        vm.ShowArtistAsync(artist.Name).Forget(Logger, "Opening an artist from Search");
    }
}
