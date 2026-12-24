using Avalonia.Controls;

namespace Flower.Controls;

// One row of tiles in AlbumGridView's grid, with the album opened in it below
// them (AlbumExpansionCard) - see AlbumGridRowViewModel. Instances are
// recycled by UniformRowPanel as the user scrolls.
public partial class AlbumGridRowControl : UserControl
{
    public AlbumGridRowControl()
    {
        InitializeComponent();
    }
}
