using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using Flower.Services;

namespace Flower.ViewModels;

public enum SettingsSection
{
    General,
    Appearance,
    Home,
    Library,
    SemanticAudio,
    Privacy,
    ServerGeneral,
    ServerNetwork,
    ServerLibrary,
    ServerSemanticAudio,
}

// One entry in the page's own list of sections.
public sealed class SettingsSectionRow(SettingsSection section, string name) : ViewModelBase
{
    public SettingsSection Section { get; } = section;
    public string Name { get; } = name;

    // With whose it is, for the one list a narrow window has room for.
    private string _fullName = name;
    public string FullName
    {
        get => _fullName;
        set => SetProperty(ref _fullName, value);
    }

    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

// The Settings page: this device's sections and, for an administrator, its
// server's, one shown at a time.
//
// This device's options apply as they are changed. The server's are a draft
// (SettingsViewModel.HasChanges) that Save sends, so leaving them with
// something changed asks first (MayLeave).
public sealed partial class SettingsPageViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private SettingsViewModel? _server;

    // device is this device's settings, or null where there are none to show:
    // a browser tab's are nearly all inapplicable and gone with the next reload.
    public SettingsPageViewModel(MainViewModel main, SettingsViewModel? device)
    {
        _main = main;
        Device = device;
        DeviceSections =
        [
            new(SettingsSection.General, "General"),
            new(SettingsSection.Appearance, "Appearance"),
            new(SettingsSection.Home, "Home"),
            new(SettingsSection.Library, "Library"),
            new(SettingsSection.SemanticAudio, "Semantic audio"),
            new(SettingsSection.Privacy, "Privacy"),
        ];
        ServerSections =
        [
            new(SettingsSection.ServerGeneral, "General"),
            new(SettingsSection.ServerNetwork, "Network"),
            new(SettingsSection.ServerLibrary, "Library"),
            new(SettingsSection.ServerSemanticAudio, "Semantic audio"),
        ];
        _section = device == null ? SettingsSection.ServerGeneral : SettingsSection.General;

        if (Device != null)
            Device.PropertyChanged += OnDevicePropertyChanged;
        main.PropertyChanged += OnMainPropertyChanged;
        main.ServerAdmin.PropertyChanged += OnServerAdminPropertyChanged;
        FollowServer();
        RefreshSections();
    }

    public MainViewModel Main => _main;
    public SettingsViewModel? Device { get; }
    public SettingsViewModel? Server => _server;

    public bool HasDevice => Device != null;
    public bool HasServer => Server != null;

    public static string DeviceTitle => ThisDevice.Title;
    public bool IsServerReachable => _main.PairedServerRow?.ShowUnreachableIcon != true;

    // Nothing can be saved to a server that is not there.
    public bool ShowsUnreachable => IsServerSection && !IsServerReachable;

    public IReadOnlyList<SettingsSectionRow> DeviceSections { get; }
    public IReadOnlyList<SettingsSectionRow> ServerSections { get; }

    // Every section there is, in one list.
    public IReadOnlyList<SettingsSectionRow> VisibleSections { get; private set; } = [];

    public SettingsSectionRow? SelectedRow
    {
        get => VisibleSections.FirstOrDefault(r => r.Section == Section);
        set
        {
            if (value != null && value.Section != Section && !Show(value.Section))
                Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged());
        }
    }

    // ── The section shown ─────────────────────────────────────────────────

    private SettingsSection _section;
    public SettingsSection Section
    {
        get => _section;
        private set
        {
            if (_section == value)
                return;
            _section = value;
            RefreshSections();
            NotifySection();
            FollowActivity();
        }
    }

    public static bool IsServers(SettingsSection section) => section >= SettingsSection.ServerGeneral;

    public bool IsServerSection => IsServers(Section);

    // Whose settings the section shown is of.
    public SettingsViewModel? Current => IsServerSection ? Server : Device;

    public string Title => (IsServerSection ? ServerSections : DeviceSections).First(r => r.Section == Section).Name;

    public string? Subtitle => Section switch
    {
        SettingsSection.Home => "The shelves on the Home page, top to bottom. Drag to reorder.",
        SettingsSection.SemanticAudio => "These features pick songs by how they sound.",
        SettingsSection.Privacy => $"What {ThisDevice.Name} sends, and to whom.",
        SettingsSection.ServerNetwork => "How devices reach the server.",
        SettingsSection.ServerLibrary => "The server's music folders, and where songs added from a device are filed.",
        SettingsSection.ServerSemanticAudio => "The server analyses each song once to know how it sounds.",
        _ => null,
    };

    public bool ShowsSave => IsServerSection && Server is { HasChanges: true };

    // Shows a section, or asks first when that leaves unsaved changes behind.
    // False when it does not end up shown.
    public bool Show(SettingsSection section)
    {
        if (!IsThere(section))
            return false;

        if (!IsServers(section) && !MayLeave(() => Show(section)))
            return false;

        Section = section;
        return true;
    }

    public bool IsThere(SettingsSection section) =>
        DeviceSections.Concat(ServerSections).First(r => r.Section == section).IsVisible;

    [RelayCommand]
    private void Select(SettingsSectionRow row) => Show(row.Section);

    // ── Unsaved changes ───────────────────────────────────────────────────

    private Action? _leave;

    public bool IsAskingToLeave => _leave != null;

    public string LeaveDetail => Server is { } server ? $"{server.ChangesText}. Leaving without saving drops them." : "";

    // Whether the page may be left now. When something is not saved the answer
    // is no, the page asks, and leave runs once it has been answered.
    public bool MayLeave(Action leave)
    {
        if (!ShowsSave)
            return true;

        _leave = leave;
        NotifyLeaving();
        return false;
    }

    [RelayCommand]
    private void KeepEditing()
    {
        _leave = null;
        NotifyLeaving();
    }

    [RelayCommand]
    private void DiscardAndLeave()
    {
        Server?.RevertCommand.Execute(null);
        Leave();
    }

    // A save that fails keeps the page, which says why.
    [RelayCommand]
    private async Task SaveAndLeaveAsync()
    {
        if (Server is not { } server || !await server.SaveAsync() || server.HasChanges)
        {
            KeepEditing();
            return;
        }

        Leave();
    }

    private void Leave()
    {
        var leave = _leave;
        _leave = null;
        NotifyLeaving();
        leave?.Invoke();
    }

    private void NotifyLeaving()
    {
        OnPropertyChanged(nameof(LeaveDetail));
        OnPropertyChanged(nameof(IsAskingToLeave));
    }

    // ── Coming and going ──────────────────────────────────────────────────

    private bool _isActive;

    // Told as the page is shown and left. Reads both sets of settings again on
    // the way in, and applies what was typed a moment ago on the way out.
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
                return;
            _isActive = value;
            if (value)
            {
                _ = Device?.LoadAsync();
                _ = Server?.LoadAsync();
            }
            else
            {
                _ = Device?.ApplyPendingAsync();
            }
            FollowActivity();
        }
    }

    private void FollowActivity()
    {
        Server?.AiFeatures.SetActive(_isActive && Section == SettingsSection.ServerSemanticAudio);
        if (Device == null)
            return;

        if (_isActive && Section == SettingsSection.General)
            _main.Resources.Start();
        else
            _main.Resources.Stop();
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.PairedServerFingerprint):
            case nameof(MainViewModel.PairedServerAlias):
            case nameof(MainViewModel.AdministersPairedServer):
                if (_isActive)
                    _ = ReloadDeviceAsync();
                NotifySection();
                break;
            case nameof(MainViewModel.PairedServerRow):
            case nameof(MainViewModel.SelectedDevice):
                NotifySection();
                break;
        }
    }

    // What was typed first: loading again would put back what was there.
    private async Task ReloadDeviceAsync()
    {
        if (Device == null)
            return;
        await Device.ApplyPendingAsync();
        await Device.LoadAsync();
    }

    private void OnServerAdminPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServerAdministrationViewModel.Settings))
            FollowServer();
    }

    private void FollowServer()
    {
        var server = _main.ServerAdmin.Settings;
        if (ReferenceEquals(server, _server))
            return;

        if (_server != null)
        {
            _server.PropertyChanged -= OnServerPropertyChanged;
            _server.AiFeatures.SetActive(false);
        }
        _server = server;
        if (server != null)
        {
            server.PropertyChanged += OnServerPropertyChanged;
            if (_isActive)
                _ = server.LoadAsync();
        }

        KeepEditing();
        OnPropertyChanged(nameof(Server));
        OnPropertyChanged(nameof(HasServer));
        RefreshSections();
        NotifySection();
        FollowActivity();
    }

    private void OnServerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.HasChanges):
                OnPropertyChanged(nameof(ShowsSave));
                break;
        }
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.ShowsAiFeatures))
            RefreshSections();
    }

    private void RefreshSections()
    {
        foreach (var row in DeviceSections)
        {
            row.IsVisible = Device != null && row.Section switch
            {
                SettingsSection.Appearance => Device.ShowsPresentation,
                SettingsSection.Home => Device.Capabilities.HomeShelves,
                SettingsSection.SemanticAudio => Device.ShowsAiFeatures,
                _ => true,
            };
        }
        foreach (var row in ServerSections)
            row.IsVisible = Server != null;

        // The section shown is gone: the server was unpaired, say.
        if (!IsThere(Section) && DeviceSections.Concat(ServerSections).FirstOrDefault(r => r.IsVisible) is { } first)
            Section = first.Section;

        foreach (var row in DeviceSections.Concat(ServerSections))
            row.IsSelected = row.Section == Section;

        foreach (var row in DeviceSections)
            row.FullName = $"{DeviceTitle}: {row.Name}";
        foreach (var row in ServerSections)
            row.FullName = $"Server: {row.Name}";
        var visible = DeviceSections.Concat(ServerSections).Where(r => r.IsVisible).ToList();
        if (!visible.SequenceEqual(VisibleSections))
        {
            VisibleSections = visible;
            OnPropertyChanged(nameof(VisibleSections));
        }
        OnPropertyChanged(nameof(SelectedRow));
    }

    private void NotifySection()
    {
        OnPropertyChanged(nameof(Section));
        OnPropertyChanged(nameof(IsServerSection));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsServerReachable));
        OnPropertyChanged(nameof(ShowsUnreachable));
        OnPropertyChanged(nameof(ShowsSave));
    }
}
