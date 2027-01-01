using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Flower.Logging;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

// Inviting one person after another from a server's Devices page. The first
// code stayed on screen after it was used, and the only button left that made
// another made an administrator's.
public class SettingsInviteTests
{
    private sealed class InvitingBackend : ISettingsBackend
    {
        // What each code made so far grants.
        public List<bool> Issued { get; } = [];

        public SettingsCapabilities Capabilities { get; } = new() { PairingCodes = true };

        public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult(new SettingsSnapshot { Alias = "Laptop" });

        public Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public int CountSongsUnder(string folder) => 0;

        public Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RescanAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default)
        {
            Issued.Add(grantsAdmin);
            return Task.FromResult(($"CODE{Issued.Count}", $"flower://pair?code=CODE{Issued.Count}"));
        }

        public Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemovedFileRow>>([]);

        public Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) =>
            Task.FromResult("");

        public Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) =>
            Task.FromResult("");

        public Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task The_next_invite_is_a_listeners_whatever_the_last_one_was()
    {
        var backend = new InvitingBackend();
        var viewModel = new SettingsViewModel(backend);
        viewModel.ToggleInviteGrantsCommand.Execute(null);
        await viewModel.IssuePairingCodeCommand.ExecuteAsync(null);

        await viewModel.IssueAnotherPairingCodeCommand.ExecuteAsync(null);

        Assert.Equal([true, false], backend.Issued);
        Assert.Equal("CODE2", viewModel.PairingCode);
        Assert.False(viewModel.PairingCodeGrantsAdmin);
    }

    [Fact]
    public async Task Choosing_administrator_makes_no_code_by_itself()
    {
        var backend = new InvitingBackend();
        var viewModel = new SettingsViewModel(backend);
        await viewModel.IssuePairingCodeCommand.ExecuteAsync(null);

        viewModel.ToggleInviteGrantsCommand.Execute(null);

        Assert.Equal([false], backend.Issued);
        Assert.Empty(viewModel.PairingCode);
        Assert.Empty(viewModel.PairingInvite);
        Assert.True(viewModel.PairingCodeGrantsAdmin);
    }
}
