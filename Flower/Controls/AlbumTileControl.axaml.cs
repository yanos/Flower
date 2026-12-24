using System;

using Avalonia.Automation.Peers;
using Avalonia.Controls;

using Flower.ViewModels;

namespace Flower.Controls;

// One album in the desktop's Albums grid - see the markup.
public partial class AlbumTileControl : UserControl
{
    private readonly ModelWatch _tile;

    public AlbumTileControl()
    {
        InitializeComponent();
        // The tile's download spinner turns every frame; nothing here draws it.
        _tile = new ModelWatch(this, Show, ignoring: nameof(DownloadIndicatorViewModel.SpinAngle));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _tile.Watch(DataContext as AlbumTileViewModel);
    }

    private void Show()
    {
        var tile = DataContext as AlbumTileViewModel;
        var isOpen = tile?.IsExpanded == true;
        SelectionBorder.IsVisible = tile?.IsSelected == true && !isOpen;
        HoverBorder.Opacity = isOpen ? 0 : 1;
        FocusRing.IsVisible = tile?.HasKeyboardFocus == true;
        TileContent.Tile = tile;

        if (isOpen != _wasOpen && ReferenceEquals(tile, _shown))
            (ControlAutomationPeer.FromElement(this) as AlbumTileAutomationPeer)?.ExpandedChanged(isOpen);
        _wasOpen = isOpen;
        _shown = tile;
    }

    private AlbumTileViewModel? _shown;
    private bool _wasOpen;

    protected override AutomationPeer OnCreateAutomationPeer() => new AlbumTileAutomationPeer(this);
}
