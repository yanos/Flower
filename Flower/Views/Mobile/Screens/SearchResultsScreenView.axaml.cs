using System.Windows.Input;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Flower.ViewModels.Mobile;

namespace Flower.Views.Mobile.Screens;

public partial class SearchResultsScreenView : UserControl, ITrackRowHost, IArtistRowHost
{
    // TrackRowTemplate (shared with TrackListScreenView) reads these off
    // whichever UserControl hosts it - see that template's own comment -
    // rather than the shared MobileMainViewModel, so a kept-alive one-back/
    // one-forward instance can show frozen state instead of the live VM's.
    // Search results are never an album header view or a reorderable
    // playlist, so these are always false here - no live/frozen distinction
    // needed, just a stable answer for the template to bind to regardless
    // of which host it's in.
    public bool IsAlbumMode => false;
    public bool IsPlaylistMode => false;

    // Search results are a cross-section of the library rather than one
    // album's worth of tracks, so the artist is what tells two same-titled
    // hits apart - always worth a line here.
    public bool ShowsRowArtist => true;

    public SearchResultsScreenView()
    {
        InitializeComponent();
    }

    // As picking a suggestion does (ScreenSlot): search first, then let the box
    // go, so the chosen search is the one remembered.
    private void RecentSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: string query } || DataContext is not MobileMainViewModel vm)
            return;
        vm.Search.ApplySuggestionCommand.Execute(query);
        TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
    }

    public ICommand? OpenArtistCommand => (DataContext as MobileMainViewModel)?.SelectSearchArtistCommand;
}
