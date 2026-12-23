using System;
using System.ComponentModel;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Flower.ViewModels;

namespace Flower.Views.Settings;

public partial class LibrarySection : UserControl
{
    private SettingsViewModel? _settings;

    public LibrarySection() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_settings != null)
            _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _settings = DataContext as SettingsViewModel;
        if (_settings != null)
            _settings.PropertyChanged += OnSettingsPropertyChanged;
        UpdateServerPicker();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsUnpaired))
            UpdateServerPicker();
    }

    // Built only for a device with no server: it follows the network for as
    // long as it exists.
    private void UpdateServerPicker()
    {
        if (_settings is { IsUnpaired: true, Device: { } device })
            ServerPickerHost.Content ??= new ServerPickerView(device);
        else
            ServerPickerHost.Content = null;
    }

    private async void AddFolder_Click(object? sender, RoutedEventArgs e) => await LibraryFolders.AddAsync(this);

    private void RemoveFolder_Click(object? sender, RoutedEventArgs e) => LibraryFolders.Remove(this, sender);

    private void RevealFolder_Click(object? sender, RoutedEventArgs e) => LibraryFolders.Reveal(sender);

    private void OpenServerSettings_Click(object? sender, RoutedEventArgs e) =>
        _settings?.Device?.ShowSettings(SettingsSection.ServerLibrary);
}
