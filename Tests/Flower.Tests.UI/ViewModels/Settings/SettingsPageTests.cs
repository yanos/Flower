using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using Flower.Logging;
using Flower.Models;
using Flower.Tests.TestSupport;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

// The Settings page: whose sections it lists, what leaving it with something
// unsaved does, and Back and Forward through its sections. The server is the
// one a browser tab came from, whose settings a test can stand in for.
[Collection("PlatformDataDirectory")]
public class SettingsPageTests : PinnedDataDirectory
{
    private sealed class Backend : ISettingsBackend
    {
        public SettingsDraft? Saved { get; private set; }
        public bool Refuses { get; set; }

        public SettingsCapabilities Capabilities { get; } = new() { ServerNetwork = true, TrustedDevices = true, Log = true };

        public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult(new SettingsSnapshot { Alias = Saved?.Alias ?? "lambda" });

        public Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default)
        {
            if (Refuses)
                throw new InvalidOperationException("refused");
            Saved = draft;
            return Task.FromResult<string?>(null);
        }

        public int CountSongsUnder(string folder) => 0;
        public Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TrustedPeerRow>>([]);
        public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RescanAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default) => Task.FromResult(new LogSlice(InMemoryLogStore.BeforeFirstSequence, []));
        public Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemovedFileRow>>([]);
        public Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private readonly Backend _backend = new();

    private MainViewModel Build() =>
        Own(MainViewModelHarness.Build(new Library([]), new MainPlaylist([]))).Main;

    // On the server's General section, with its name changed and not saved.
    private async Task<MainViewModel> EditingTheServerAsync()
    {
        var vm = Build();
        vm.OriginServerSettings = () => new SettingsViewModel(_backend);
        vm.HostsOriginServer = true;
        vm.IsBrowserAdmin = true;
        await vm.ServerAdmin.Settings!.LoadAsync(TestContext.Current.CancellationToken);
        vm.ShowSettings(SettingsSection.ServerGeneral);
        Dispatcher.UIThread.RunJobs();
        vm.ServerAdmin.Settings.Alias = "attic";
        Assert.True(vm.SettingsPage.ShowsSave);
        return vm;
    }

    private static SidebarItem Row(MainViewModel vm, SidebarItemKind kind) =>
        vm.SidebarItems.Single(i => i.Kind == kind);

    [AvaloniaFact]
    public void Without_a_server_only_this_devices_sections_are_listed()
    {
        var page = Build().SettingsPage;

        Assert.All(page.ServerSections, s => Assert.False(s.IsVisible));
        Assert.Contains(page.VisibleSections, s => s.Section == SettingsSection.Privacy);
        Assert.False(page.Show(SettingsSection.ServerNetwork));
        Assert.Equal(SettingsSection.General, page.Section);
    }

    [AvaloniaFact]
    public async Task The_servers_sections_come_and_go_with_administering_it()
    {
        var vm = await EditingTheServerAsync();
        var page = vm.SettingsPage;
        Assert.All(page.ServerSections, s => Assert.True(s.IsVisible));

        vm.IsBrowserAdmin = false;

        Assert.All(page.ServerSections, s => Assert.False(s.IsVisible));
        Assert.False(page.ShowsSave);
    }

    [AvaloniaFact]
    public async Task Moving_between_the_servers_sections_keeps_the_draft_without_asking()
    {
        var page = (await EditingTheServerAsync()).SettingsPage;

        Assert.True(page.Show(SettingsSection.ServerNetwork));

        Assert.False(page.IsAskingToLeave);
        Assert.Equal("attic", page.Server!.Alias);
    }

    [AvaloniaFact]
    public async Task Leaving_with_unsaved_changes_stays_and_asks()
    {
        var vm = await EditingTheServerAsync();

        vm.SelectedSidebarItem = Row(vm, SidebarItemKind.Songs);

        Assert.True(vm.SettingsPage.IsAskingToLeave);
        Assert.Equal(SidebarItemKind.Settings, vm.SelectedSidebarItem?.Kind);

        vm.SettingsPage.KeepEditingCommand.Execute(null);

        Assert.False(vm.SettingsPage.IsAskingToLeave);
        Assert.Equal("attic", vm.SettingsPage.Server!.Alias);
    }

    [AvaloniaFact]
    public async Task Discarding_puts_back_what_was_saved_and_goes_where_it_was_headed()
    {
        var vm = await EditingTheServerAsync();
        vm.SelectedSidebarItem = Row(vm, SidebarItemKind.Songs);

        vm.SettingsPage.DiscardAndLeaveCommand.Execute(null);

        Assert.Equal(SidebarItemKind.Songs, vm.SelectedSidebarItem?.Kind);
        Assert.Equal("lambda", vm.SettingsPage.Server!.Alias);
        Assert.Null(_backend.Saved);
    }

    [AvaloniaFact]
    public async Task Saving_on_the_way_out_saves_and_goes()
    {
        var vm = await EditingTheServerAsync();
        vm.SelectedSidebarItem = Row(vm, SidebarItemKind.Songs);

        await vm.SettingsPage.SaveAndLeaveCommand.ExecuteAsync(null);

        Assert.Equal("attic", _backend.Saved?.Alias);
        Assert.Equal(SidebarItemKind.Songs, vm.SelectedSidebarItem?.Kind);
    }

    [AvaloniaFact]
    public async Task A_save_the_server_refuses_stays_with_the_draft_and_says_so()
    {
        var vm = await EditingTheServerAsync();
        _backend.Refuses = true;
        vm.SelectedSidebarItem = Row(vm, SidebarItemKind.Songs);

        await vm.SettingsPage.SaveAndLeaveCommand.ExecuteAsync(null);

        Assert.Equal(SidebarItemKind.Settings, vm.SelectedSidebarItem?.Kind);
        Assert.Equal("attic", vm.SettingsPage.Server!.Alias);
        Assert.NotNull(vm.SettingsPage.Server.ErrorMessage);
    }

    [AvaloniaFact]
    public async Task Closing_the_window_waits_for_the_answer()
    {
        var vm = await EditingTheServerAsync();
        var closed = false;

        Assert.False(vm.MayClose(() => closed = true));
        Assert.False(closed);

        vm.SettingsPage.DiscardAndLeaveCommand.Execute(null);

        Assert.True(closed);
        Assert.True(vm.MayClose(() => { }));
    }

    [AvaloniaFact]
    public async Task Putting_a_value_back_leaves_nothing_to_save()
    {
        var page = (await EditingTheServerAsync()).SettingsPage;

        page.Server!.Alias = "lambda";

        Assert.False(page.ShowsSave);
    }

    [AvaloniaFact]
    public async Task Back_and_forward_go_through_the_sections_visited()
    {
        var vm = Build();
        vm.ShowSettings(SettingsSection.General);
        Dispatcher.UIThread.RunJobs();
        vm.SettingsPage.Show(SettingsSection.Privacy);
        Dispatcher.UIThread.RunJobs();
        vm.SelectedSidebarItem = Row(vm, SidebarItemKind.Songs);
        Dispatcher.UIThread.RunJobs();

        await vm.GoBackAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(SidebarItemKind.Settings, vm.SelectedSidebarItem?.Kind);
        Assert.Equal(SettingsSection.Privacy, vm.SettingsPage.Section);

        await vm.GoBackAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(SettingsSection.General, vm.SettingsPage.Section);

        await vm.GoForwardAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(SettingsSection.Privacy, vm.SettingsPage.Section);
    }

    // The switch is the amount at none, so turning it on again has to know what
    // the amount was.
    [AvaloniaFact]
    public void A_home_shelf_turned_off_and_on_keeps_its_amount()
    {
        var vm = Build();
        vm.HomeRecentlyPlayedLimit = 5;
        var row = new HomeShelfSettingRow(HomeShelf.RecentlyPlayed, vm);

        row.IsShown = false;
        Assert.Equal(0, vm.HomeRecentlyPlayedLimit);

        row.IsShown = true;
        Assert.Equal(5, vm.HomeRecentlyPlayedLimit);
    }
}
