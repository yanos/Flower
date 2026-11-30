using Avalonia.Controls;

using Flower.ViewModels.Mobile;

namespace Flower.Views.Mobile;

public partial class ReplaceFilesSheetView : UserControl
{
    public ReplaceFilesSheetView()
    {
        InitializeComponent();
        Editor.Cancelled += (_, _) => (DataContext as MobileMainViewModel)?.CloseSheetCommand.Execute(null);
    }
}
