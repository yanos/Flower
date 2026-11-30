using System.Collections.Generic;
using System.Threading.Tasks;

using Avalonia.Controls;

using Microsoft.Extensions.Logging;

using Flower.Models;
using Flower.Services;
using Flower.ViewModels;

namespace Flower.Views;

// Replace File… and Replace Album Files… as a desktop dialog, for every menu
// that offers them.
public sealed class ReplaceFilesWindow : Window
{
    private ReplaceFilesWindow(ReplaceFilesViewModel viewModel)
    {
        Title = viewModel.IsSingle ? "Replace File" : "Replace Files";
        Width = 620;
        MinWidth = 440;
        Height = viewModel.IsSingle ? 420 : 640;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var view = new ReplaceFilesView { DataContext = viewModel };
        view.Cancelled += (_, _) => Close();
        viewModel.Finished += (_, _) => Close();
        Closed += (_, _) => viewModel.Close();
        Content = view;
        NativeMenuHelper.InheritFromMainWindow(this);
    }

    public static Task ShowAsync(TopLevel? topLevel, MainViewModel vm, IReadOnlyList<Track> tracks)
    {
        if (topLevel is not Window owner || vm.ReplaceFiles(tracks) is not { } viewModel)
            return Task.CompletedTask;

        return new ReplaceFilesWindow(viewModel).ShowDialog(owner);
    }
}
