using Avalonia.Controls;

using Flower.Controls;
using Flower.ViewModels;

namespace Flower.Views.Settings;

public partial class HomeSection : UserControl
{
    private readonly HandleDragReorder _reorder;

    public HomeSection()
    {
        InitializeComponent();
        _reorder = new HandleDragReorder(
            ShelfList,
            item => item is HomeShelfSettingRow row && Device is { } device ? device.HomeShelfSettings.IndexOf(row) : -1,
            (item, to) => Device?.MoveHomeShelf(((HomeShelfSettingRow)item).Shelf, to));
    }

    private MainViewModel? Device => (DataContext as SettingsViewModel)?.Device;
}
