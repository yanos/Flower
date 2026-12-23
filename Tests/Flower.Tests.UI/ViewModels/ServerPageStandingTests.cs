using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using Flower.Logging;
using Flower.Models;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels;

// How a server's page says the server stands, from the one a browser tab came
// from.
[Collection("PlatformDataDirectory")]
public class ServerPageStandingTests : PinnedDataDirectory
{
    private sealed class Backend : ISettingsBackend
    {
        public SettingsSnapshot Snapshot { get; set; } = new() { Alias = "lambda" };
        public ServerUpdateDto Update { get; set; } = Report();

        public SettingsCapabilities Capabilities { get; } = new() { ServerNetwork = true, TrustedDevices = true, ServerUpdates = true, AiFeatures = true };
        public int StatusRequests { get; private set; }

        public Task<VibeStatusDto> LoadVibeStatusAsync(CancellationToken ct = default)
        {
            StatusRequests++;
            return Task.FromResult(new VibeStatusDto("UpToDate", null, 1, 1, 1, null, null, null, null, 0, 0, [], 0, []));
        }

        public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
        public Task<ServerUpdateDto> LoadServerUpdateAsync(CancellationToken ct = default) => Task.FromResult(Update);
        public Task<ServerUpdateDto> CheckServerUpdateAsync(bool force, CancellationToken ct = default) => Task.FromResult(Update);

        public Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default) => throw new NotSupportedException();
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

    private static ServerUpdateDto Report(string? available = null, string? error = null) =>
        new("0.12.1", "Stable", available, CanInstall: true, CannotInstallReason: null, ServerUpdateStates.Idle, Progress: null, error,
            CanRestart: true, InstanceId: "one", CheckedAt: new DateTimeOffset(2026, 12, 22, 18, 9, 0, TimeSpan.Zero));

    private async Task<ServerPageViewModel> ShowAsync(Backend backend)
    {
        var vm = Own(MainViewModelHarness.Build(new Library([]), new MainPlaylist([]))).Main;
        vm.OriginServerSettings = () => new SettingsViewModel(backend);
        vm.HostsOriginServer = true;
        vm.IsBrowserAdmin = true;
        vm.SelectedSidebarItem = vm.SidebarItems.Single(i => i.IsOrigin);
        await vm.ServerAdmin.Settings!.LoadAsync(TestContext.Current.CancellationToken);
        await vm.ServerAdmin.Settings.ServerUpdate.LoadAsync(TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.ServerPage.ShowsTabs);
        return vm.ServerPage;
    }

    [AvaloniaFact]
    public async Task A_current_server_is_said_to_be_up_to_date()
    {
        var page = await ShowAsync(new Backend());

        Assert.Equal("0.12.1", page.VersionText);
        Assert.Equal("Up to date", page.UpToDateText);
        Assert.Null(page.UpdateText);
    }

    [AvaloniaFact]
    public async Task An_available_update_is_offered_instead()
    {
        var page = await ShowAsync(new Backend { Update = Report(available: "0.12.2") });

        Assert.Null(page.UpToDateText);
        Assert.Equal("0.12.2 available", page.UpdateText);
    }

    [AvaloniaFact]
    public async Task A_check_that_failed_does_not_claim_to_be_up_to_date()
    {
        var page = await ShowAsync(new Backend { Update = Report(error: "GitHub did not answer.") });

        Assert.Null(page.UpToDateText);
        Assert.Null(page.UpdateText);
    }

    [AvaloniaTheory]
    [InlineData(false, null, null, "Not open to the internet", false)]
    [InlineData(true, null, null, "Internet access allowed", false)]
    [InlineData(true, "https://80.43.85.189:4534", "Reachable", "Reachable from the internet", false)]
    [InlineData(true, "https://80.43.85.189:4534", "NoAnswer", "Not reachable from the internet", true)]
    public async Task The_page_says_whether_the_internet_gets_in(
        bool allowed, string? origin, string? reachability, string said, bool failing)
    {
        var page = await ShowAsync(new Backend
        {
            Snapshot = new() { Alias = "lambda", AllowPublicAccess = allowed, PublicOrigin = origin, PublicReachability = reachability },
        });

        Assert.Equal(said, page.InternetText);
        Assert.Equal(failing, page.IsInternetFailing);
    }

    // The sidebar's row changes with every answer from every address of the
    // server, and each change once asked for the analysis again, until the
    // server refused this device.
    [AvaloniaFact]
    public async Task Changes_on_the_page_do_not_ask_the_server_for_more()
    {
        var backend = new Backend();
        var page = await ShowAsync(backend);
        var row = page.Main.SelectedSidebarItem!;
        var asked = backend.StatusRequests;

        for (var i = 0; i < 20; i++)
            row.Name = $"lambda {i}";

        Assert.Equal(asked, backend.StatusRequests);
    }
}
