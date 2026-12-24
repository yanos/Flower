using System;
using System.Linq;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;

using Flower.Controls;
using Flower.ViewModels;

namespace Flower.Views.Mobile.Screens;

// One album cover on the phone - see the markup. Its item is an
// AlbumTileViewModel, or a ContinuePlayingItemViewModel around one; the cover
// itself follows the album (AlbumCard), and this follows a Continue Playing
// item, whose place in the album moves as it plays.
public partial class AlbumTileView : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    private readonly ModelWatch _item;
    private IAlbumTileHost? _host;

    public AlbumTileView()
    {
        InitializeComponent();
        _item = new ModelWatch(this, Show);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _item.Watch(DataContext as ContinuePlayingItemViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _host = null;
    }

    private void Show()
    {
        switch (DataContext)
        {
            case ContinuePlayingItemViewModel item:
                Command = item.Home.ResumeCommand;
                CommandParameter = item;
                Show(item.Tile, item.Progress, item.Detail);
                break;
            case AlbumTileViewModel tile:
                Command = Host?.OpenAlbumCommand;
                CommandParameter = tile;
                Show(tile, null, null);
                break;
        }
    }

    private void Show(AlbumTileViewModel tile, double? progress, string? detail)
    {
        // The x that takes the album off its shelf - Continue Playing's. Its
        // menu is raised with the item rather than the album, since only
        // there does the menu offer the same (MobileMainViewModel.
        // OpenAlbumActionsCommand).
        if (DataContext is ContinuePlayingItemViewModel item)
        {
            Card.DismissCommand = item.Home.ForgetCommand;
            Card.DismissParameter = item;
            Card.DismissTip = "Remove from Continue Playing";
            Card.MenuParameter = item;
            LongPress.SetCommandParameter(this, item);
        }
        else
        {
            Card.DismissCommand = null;
            Card.DismissParameter = null;
            Card.DismissTip = null;
            Card.MenuParameter = null;
            LongPress.SetCommandParameter(this, tile);
        }

        Card.Tile = tile;
        Card.ShowsProgress = progress != null;
        Card.Progress = progress ?? 0;
        Card.Detail = detail;
        AutomationProperties.SetName(this, string.IsNullOrEmpty(detail) ? tile.SpokenName : $"{tile.SpokenName}, {detail}");
    }

    // Found once it is on screen, and kept: a cover stays in the row it was
    // built for.
    private IAlbumTileHost? Host =>
        _host ??= this.IsAttachedToVisualTree() ? this.GetVisualAncestors().OfType<IAlbumTileHost>().FirstOrDefault() : null;
}
