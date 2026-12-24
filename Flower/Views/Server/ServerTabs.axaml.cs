using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

using Flower.ViewModels;

namespace Flower.Views.Server;

public partial class ServerTabs : UserControl
{
    public ServerTabs()
    {
        InitializeComponent();
        SizeChanged += (_, e) => FitTo(e.NewSize.Width);
        LogsTab.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && LogsTab.IsVisible)
                Log.ScrollToEnd();
        };
    }

    // In a narrow window the list of logs goes above the log.
    private void FitTo(double width)
    {
        var narrow = width < 700;
        LogLayout.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 220);
        LogSourceList.MaxHeight = narrow ? 120 : double.PositiveInfinity;
        LogSourceList.BorderThickness = narrow ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Grid.SetColumnSpan(LogSourceList, narrow ? 2 : 1);
        Grid.SetRowSpan(LogSourceList, narrow ? 1 : 2);
        Grid.SetColumn(Log, narrow ? 0 : 1);
        Grid.SetColumnSpan(Log, narrow ? 2 : 1);
        Grid.SetRow(Log, narrow ? 1 : 0);
        Grid.SetRowSpan(Log, narrow ? 1 : 2);
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string text } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            (DataContext as ServerPageViewModel)?.Settings?.ReportCopyFailed(ex);
        }
    }

    private void Forget_Click(object? sender, RoutedEventArgs e) => SetConfirming(sender, true);

    private void CancelForget_Click(object? sender, RoutedEventArgs e) => SetConfirming(sender, false);

    private static void SetConfirming(object? sender, bool confirming)
    {
        if (sender is Button { Tag: TrustedPeerRow row })
            row.IsConfirmingForget = confirming;
    }

    private void ConfirmForget_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrustedPeerRow row })
            (DataContext as ServerPageViewModel)?.Settings?.ForgetDeviceCommand.Execute(row);
    }

    private async void Unpair_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ServerPageViewModel page)
            await ServerPage.UnpairAsync(this, page);
    }
}
