using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using Flower.Logging;
using Flower.Services;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

// A server's updates and restart on its settings page, where the server goes
// away in the middle of what is being followed.
public class ServerUpdateTests
{
    // Runs every wait at once, moving on by as much as was waited for.
    private sealed class InstantClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _now += dueTime;
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class Backend : SettingsBackendStub
    {
        public ServerUpdateDto Status { get; set; } = Report();

        // What each poll finds, in order, and Status once they are used up.
        public Queue<Func<ServerUpdateDto>> Polls { get; } = new();
        public Exception? ChannelFailure { get; set; }
        public Exception? RestartFailure { get; set; }
        public int Installs { get; private set; }
        public int Restarts { get; private set; }

        public override Task<ServerUpdateDto> LoadServerUpdateAsync(CancellationToken ct = default) =>
            Polls.TryDequeue(out var poll) ? Task.Run(poll, CancellationToken.None) : Task.FromResult(Status);

        public override Task<ServerUpdateDto> CheckServerUpdateAsync(bool force, CancellationToken ct = default) => Task.FromResult(Status);

        public override Task<ServerUpdateDto> SetServerUpdateChannelAsync(UpdateChannel channel, CancellationToken ct = default)
        {
            if (ChannelFailure is { } failure)
                return Task.FromException<ServerUpdateDto>(failure);
            Status = Status with { Channel = channel.ToString() };
            return Task.FromResult(Status);
        }

        public override Task<ServerUpdateDto> InstallServerUpdateAsync(CancellationToken ct = default)
        {
            Installs++;
            return Task.FromResult(Report(state: ServerUpdateStates.Downloading));
        }

        public override Task<ServerUpdateDto> RestartServerAsync(CancellationToken ct = default)
        {
            Restarts++;
            if (RestartFailure is { } failure)
                return Task.FromException<ServerUpdateDto>(failure);
            return Task.FromResult(Status with { InstanceId = "before" });
        }
    }

    // The rest of a settings backend, which nothing here asks for.
    private abstract class SettingsBackendStub : ISettingsBackend
    {
        public SettingsCapabilities Capabilities { get; } = new() { ServerUpdates = true };
        public abstract Task<ServerUpdateDto> LoadServerUpdateAsync(CancellationToken ct = default);
        public abstract Task<ServerUpdateDto> CheckServerUpdateAsync(bool force, CancellationToken ct = default);
        public abstract Task<ServerUpdateDto> SetServerUpdateChannelAsync(UpdateChannel channel, CancellationToken ct = default);
        public abstract Task<ServerUpdateDto> InstallServerUpdateAsync(CancellationToken ct = default);
        public abstract Task<ServerUpdateDto> RestartServerAsync(CancellationToken ct = default);

        public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default) => throw new NotSupportedException();
        public int CountSongsUnder(string folder) => throw new NotSupportedException();
        public Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RescanAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static ServerUpdateDto Report(
        string version = "1.0.0", string? available = "1.1.0", string state = ServerUpdateStates.Idle,
        string instance = "before", string? error = null, bool canInstall = true) =>
        new(version, "Stable", available, canInstall, canInstall ? null : "It was built from source.", state, null, error, true, instance);

    private static ServerUpdateDto Away() => throw new HttpRequestException("refused");

    private static async Task<ServerUpdateViewModel> OpenAsync(Backend backend)
    {
        var page = new ServerUpdateViewModel(backend, new InstantClock());
        await page.LoadAsync(TestContext.Current.CancellationToken);
        return page;
    }

    private static Task InstallAsync(ServerUpdateViewModel page) => ((IAsyncRelayCommand)page.InstallCommand).ExecuteAsync(null);
    private static Task RestartAsync(ServerUpdateViewModel page) => ((IAsyncRelayCommand)page.RestartCommand).ExecuteAsync(null);

    [Fact]
    public async Task Installing_is_followed_until_the_new_version_answers()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        backend.Polls.Enqueue(() => Report(state: ServerUpdateStates.Installing));
        backend.Polls.Enqueue(Away);
        backend.Polls.Enqueue(Away);
        backend.Status = Report(version: "1.1.0", available: null, instance: "after");

        await InstallAsync(page);

        Assert.Equal(1, backend.Installs);
        Assert.False(page.IsBusy);
        Assert.Contains("now runs Flower 1.1.0", page.StatusText);
        Assert.False(page.ShowsInstall);
    }

    [Fact]
    public async Task An_install_that_fails_says_why_and_can_be_tried_again()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        backend.Status = Report(state: ServerUpdateStates.Failed, error: "the disk is full");

        await InstallAsync(page);

        Assert.Contains("the disk is full", page.StatusText);
        Assert.True(page.CanInstall);
    }

    [Fact]
    public async Task A_build_that_could_not_start_says_so_once_the_old_one_is_back()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        backend.Polls.Enqueue(Away);
        backend.Status = Report(instance: "after", error: "Flower 1.1.0 could not start");

        await InstallAsync(page);

        Assert.Contains("could not start", page.StatusText);
    }

    [Fact]
    public async Task A_server_that_never_comes_back_is_given_up_on()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        for (var i = 0; i < 1000; i++)
            backend.Polls.Enqueue(Away);

        await InstallAsync(page);

        Assert.Contains("has not come back", page.StatusText);
        Assert.False(page.IsBusy);
    }

    [Fact]
    public async Task Nor_one_that_goes_on_answering_without_restarting()
    {
        var page = await OpenAsync(new Backend());

        await InstallAsync(page);

        Assert.Contains("has not restarted", page.StatusText);
        Assert.False(page.IsBusy);
    }

    [Fact]
    public async Task Restarting_takes_a_second_press()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        backend.Status = Report(instance: "after");

        await RestartAsync(page);
        Assert.Equal(0, backend.Restarts);

        await RestartAsync(page);
        Assert.Equal(1, backend.Restarts);
        Assert.Contains("restarted", page.StatusText);
    }

    // HttpClient's own timeout is a TaskCanceledException, which once passed
    // for the page being left: nothing was said and "Restarting…" stayed up.
    [Fact]
    public async Task A_restart_the_server_never_answers_says_so()
    {
        var backend = new Backend { RestartFailure = TimedOut() };
        var page = await OpenAsync(backend);

        await RestartAsync(page);
        await RestartAsync(page);

        Assert.Contains("Couldn't restart the server", page.StatusText);
        Assert.False(page.IsBusy);
    }

    [Fact]
    public async Task A_quiet_check_that_times_out_is_only_a_failed_check()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        backend.Polls.Enqueue(() => throw TimedOut());

        Assert.False(await page.CheckQuietlyAsync(TestContext.Current.CancellationToken));
    }

    private static TaskCanceledException TimedOut() => new("HttpClient.Timeout elapsing", new TimeoutException());

    [Fact]
    public async Task Restarting_needs_no_update()
    {
        var backend = new Backend { Status = Report(available: null) };
        var page = await OpenAsync(backend);

        Assert.True(page.CanRestart);
        Assert.False(page.ShowsInstall);
    }

    [Fact]
    public async Task A_server_that_cannot_install_names_the_update_and_why_not()
    {
        var page = await OpenAsync(new Backend { Status = Report(canInstall: false) });

        Assert.False(page.ShowsInstall);
        Assert.Contains("1.1.0", page.StatusText);
        Assert.Contains("built from source", page.StatusText);
    }

    [Fact]
    public async Task Picking_a_channel_asks_the_server_for_it()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);

        page.Channel = UpdateChannel.Dev;

        Assert.Equal("Dev", backend.Status.Channel);
        Assert.Equal(UpdateChannel.Dev, page.Channel);
    }

    [Fact]
    public async Task A_channel_the_server_refuses_goes_back()
    {
        var page = await OpenAsync(new Backend { ChannelFailure = new ServerAdminException(HttpStatusCode.Conflict, "set elsewhere") });

        page.Channel = UpdateChannel.Dev;

        Assert.Equal(UpdateChannel.Stable, page.Channel);
        Assert.Contains("set elsewhere", page.StatusText);
    }

    [Fact]
    public async Task An_install_already_under_way_is_followed_when_the_page_opens()
    {
        var backend = new Backend();
        backend.Polls.Enqueue(() => Report(state: ServerUpdateStates.Downloading));
        backend.Status = Report(version: "1.1.0", available: null, instance: "after");

        var page = await OpenAsync(backend);

        Assert.Contains("now runs Flower 1.1.0", page.StatusText);
        Assert.Equal(0, backend.Installs);
    }

    [Fact]
    public async Task A_server_from_before_this_is_offered_none_of_it()
    {
        var backend = new Backend();
        backend.Polls.Enqueue(() => throw new ServerAdminException(HttpStatusCode.NotFound, "no such route"));

        Assert.False((await OpenAsync(backend)).IsOffered);
    }

    // The notice an administrator's app shows outside the settings page.

    [Fact]
    public async Task An_update_the_server_can_install_is_noticed()
    {
        var page = await OpenAsync(new Backend());

        Assert.True(page.ShowsNotice);
        Assert.Contains("1.1.0", page.NoticeText);
    }

    [Fact]
    public async Task No_notice_without_an_installable_update()
    {
        Assert.False((await OpenAsync(new Backend { Status = Report(available: null) })).ShowsNotice);
        Assert.False((await OpenAsync(new Backend { Status = Report(canInstall: false) })).ShowsNotice);
    }

    [Fact]
    public async Task A_dismissed_notice_comes_back_for_a_later_version()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);

        page.DismissNoticeCommand.Execute(null);
        await page.CheckQuietlyAsync(TestContext.Current.CancellationToken);
        Assert.False(page.ShowsNotice);

        backend.Status = Report(available: "1.2.0");
        await page.CheckQuietlyAsync(TestContext.Current.CancellationToken);
        Assert.True(page.ShowsNotice);
    }

    [Fact]
    public async Task Installing_from_the_notice_stays_to_say_how_it_ended()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        backend.Polls.Enqueue(Away);
        backend.Status = Report(version: "1.1.0", available: null, instance: "after");

        await InstallAsync(page);

        Assert.True(page.ShowsNotice);
        Assert.Contains("now runs Flower 1.1.0", page.NoticeText);

        page.DismissNoticeCommand.Execute(null);
        Assert.False(page.ShowsNotice);
    }

    [Fact]
    public async Task A_quiet_check_on_an_absent_server_leaves_the_page_as_it_was()
    {
        var backend = new Backend();
        var page = await OpenAsync(backend);
        var before = page.StatusText;
        backend.Polls.Enqueue(Away);

        Assert.False(await page.CheckQuietlyAsync(TestContext.Current.CancellationToken));
        Assert.Equal(before, page.StatusText);
        Assert.True(page.ShowsNotice);
    }
}
