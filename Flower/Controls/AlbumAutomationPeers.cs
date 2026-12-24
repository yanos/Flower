using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.VisualTree;

using Flower.ViewModels;

namespace Flower.Controls;

// What a screen reader is told of a tile in the Albums grid, and what it can
// do to one: a click's job, open or close the album.
internal sealed class AlbumTileAutomationPeer(AlbumTileControl owner) : ControlAutomationPeer(owner), IExpandCollapseProvider
{
    private AlbumTileViewModel? Tile => Owner.DataContext as AlbumTileViewModel;

    public ExpandCollapseState ExpandCollapseState =>
        Tile?.IsExpanded == true ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    public bool ShowsMenu => false;

    public void Expand() => SetExpanded(true);
    public void Collapse() => SetExpanded(false);

    internal void ExpandedChanged(bool isExpanded)
    {
        var now = isExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        var before = isExpanded ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded;
        RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, before, now);
    }

    private void SetExpanded(bool expanded)
    {
        if (Tile is { } tile && tile.IsExpanded != expanded)
            Owner.FindAncestorOfType<AlbumGridView>()?.Activate(tile);
    }

    protected override string? GetNameCore() => Tile?.SpokenName;
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
    protected override bool IsContentElementCore() => true;
    protected override bool IsControlElementCore() => true;
}

// A song's row in AlbumTrackList - a Border a screen reader can name and play.
public sealed class SongRowBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(SongRowBorder owner) : ControlAutomationPeer(owner), IInvokeProvider
    {
        private ExpandedTrackRowViewModel? Row => Owner.DataContext as ExpandedTrackRowViewModel;

        public void Invoke()
        {
            if (Row is { } row)
                Owner.FindAncestorOfType<AlbumTrackList>()?.Play(row.Track);
        }

        protected override string? GetNameCore() => Row?.SpokenName;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
    }
}
