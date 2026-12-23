using System;
using System.ComponentModel;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

using Flower.ViewModels;

namespace Flower.Views.Server;

public partial class ServerPage : UserControl
{
    private const double NarrowWidth = 760;

    private ServerPageViewModel? _page;

    public ServerPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < NarrowWidth);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page != null)
            _page.PropertyChanged -= OnPagePropertyChanged;
        _page = DataContext as ServerPageViewModel;
        if (_page != null)
            _page.PropertyChanged += OnPagePropertyChanged;
        UpdateScrolling();
        UpdateTabs();
    }

    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ServerPageViewModel.IsLogs) or "" or null)
        {
            UpdateScrolling();
            UpdateTabs();
        }
    }

    private void UpdateTabs()
    {
        if (_page is { ShowsTabs: true } page)
            TabsHost.Content ??= new ServerTabs { DataContext = page };
        else if (_page is null or { Settings: null })
            TabsHost.Content = null;
    }

    private void UpdateScrolling() =>
        Scroller.VerticalScrollBarVisibility = _page?.IsLogs == true ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

    private void OpenInBrowser_Click(object? sender, RoutedEventArgs e) =>
        _ = _page?.Main.OpenSelectedServerSettingsAsync();

    private async void Unpair_Click(object? sender, RoutedEventArgs e)
    {
        if (_page != null)
            await UnpairAsync(this, _page);
    }

    internal static async Task UnpairAsync(Control view, ServerPageViewModel page)
    {
        if (TopLevel.GetTopLevel(view) is not Window owner)
            return;

        if (await ConfirmDialogWindow.ShowAsync(owner, $"Unpair From \"{page.Name}\"?", MainViewModel.UnpairConsequences(page.Name), "Unpair"))
            page.Main.UnpairServer();
    }

    // The library view changes under whoever pairs, so that is said first.
    private async void Pair_Click(object? sender, RoutedEventArgs e)
    {
        if (_page is not { CanPair: true, Main: { SelectedDevice: { } device } main } page || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var code = main.PairingCode.Trim();
        var confirmed = await ConfirmDialogWindow.ShowAsync(
            owner,
            $"Pair With \"{page.Name}\"?",
            $"This device's library view will be replaced by \"{page.Name}\"'s - your Songs/Albums list will show its library instead of managing its own. Your existing music files on this device will not be deleted.",
            "Pair");
        if (confirmed)
            main.PairWithServer(device, code);
    }

    private void PairingCode_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        Pair_Click(sender, e);
    }
}
