using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Flower.Logging;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.ViewModels.Settings;

// The Library tab's "Removed Songs": what a backend reports is listed, and
// Restore hands the paths back to it and shows the list as it now is.
public class SettingsRemovedSongsTests
{
    private sealed class Backend : ISettingsBackend
    {
        public List<RemovedFileRow> Removed { get; } = [];
        public List<string> Restored { get; } = [];

        public SettingsCapabilities Capabilities { get; } = new();

        public Task<SettingsSnapshot> LoadAsync(CancellationToken ct = default) => Task.FromResult(new SettingsSnapshot());
        public Task<string?> SaveAsync(SettingsDraft draft, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public int CountSongsUnder(string folder) => 0;
        public Task<IReadOnlyList<TrustedPeerRow>> LoadDevicesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task ForgetDeviceAsync(TrustedPeerRow device, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(string Code, string Invite)> IssuePairingCodeAsync(bool grantsAdmin, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RescanAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<LogSlice> LoadLogAsync(int limit, long afterSequence, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<InMemoryLogEntry>?> LoadDeviceLogAsync(string fingerprint, int limit, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RemovedFileRow>> LoadRemovedFilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemovedFileRow>>(Removed.ToList());

        public Task<string> RestoreRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            Restored.AddRange(paths);
            Removed.RemoveAll(r => paths.Contains(r.Path));
            return Task.FromResult($"Restored {paths.Count}");
        }

        public List<string> Deleted { get; } = [];

        public Task<string> DeleteRemovedFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
        {
            Deleted.AddRange(paths);
            Removed.RemoveAll(r => paths.Contains(r.Path));
            return Task.FromResult($"Deleted {paths.Count}");
        }
    }

    private static RemovedFileRow Row(string path) => new(path, DateTimeOffset.UtcNow, StillOnDisk: true);

    [Fact]
    public async Task Nothing_removed_means_no_section()
    {
        var viewModel = new SettingsViewModel(new Backend());

        await viewModel.LoadAsync(TestContext.Current.CancellationToken);

        Assert.False(viewModel.HasRemovedFiles);
    }

    [Fact]
    public async Task Restoring_one_file_restores_that_file_and_refreshes_the_list()
    {
        var backend = new Backend();
        backend.Removed.AddRange([Row("/music/A/One.mp3"), Row("/music/A/Two.mp3")]);
        var viewModel = new SettingsViewModel(backend);
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(viewModel.HasRemovedFiles);

        await viewModel.RestoreRemovedFileCommand.ExecuteAsync(viewModel.RemovedFiles[0]);

        Assert.Equal(["/music/A/One.mp3"], backend.Restored);
        Assert.Equal(["/music/A/Two.mp3"], viewModel.RemovedFiles.Select(r => r.Path));
    }

    [Fact]
    public async Task Restore_all_empties_the_list_and_hides_the_section()
    {
        var backend = new Backend();
        backend.Removed.AddRange([Row("/music/A/One.mp3"), Row(@"C:\Music\B\Two.flac")]);
        var viewModel = new SettingsViewModel(backend);
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);

        await viewModel.RestoreAllRemovedFilesCommand.ExecuteAsync(null);

        Assert.Equal(2, backend.Restored.Count);
        Assert.False(viewModel.HasRemovedFiles);
    }

    // The one thing on the screen that cannot be taken back, beside a button
    // that looks just like it: the first press only says what the second does.
    [Fact]
    public async Task Deleting_the_files_takes_two_presses_and_the_first_deletes_nothing()
    {
        var backend = new Backend();
        backend.Removed.AddRange([Row("/music/A/One.mp3"), Row("/music/A/Two.mp3")]);
        var viewModel = new SettingsViewModel(backend);
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);

        await viewModel.DeleteAllRemovedFilesCommand.ExecuteAsync(null);

        Assert.Empty(backend.Deleted);
        Assert.True(viewModel.HasRemovedFiles);

        await viewModel.DeleteAllRemovedFilesCommand.ExecuteAsync(null);

        Assert.Equal(["/music/A/One.mp3", "/music/A/Two.mp3"], backend.Deleted);
        Assert.False(viewModel.HasRemovedFiles);
    }

    // Doing something else in between is a change of mind.
    [Fact]
    public async Task Restoring_a_file_after_the_first_press_disarms_the_delete()
    {
        var backend = new Backend();
        backend.Removed.AddRange([Row("/music/A/One.mp3"), Row("/music/A/Two.mp3")]);
        var viewModel = new SettingsViewModel(backend);
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);
        await viewModel.DeleteAllRemovedFilesCommand.ExecuteAsync(null);

        await viewModel.RestoreRemovedFileCommand.ExecuteAsync(viewModel.RemovedFiles[0]);

        await viewModel.DeleteAllRemovedFilesCommand.ExecuteAsync(null);
        Assert.Empty(backend.Deleted);
    }

    // Putting a replaced file back takes its song's new file out again, which
    // is not what restoring removed songs asks for.
    [Fact]
    public async Task Restore_all_leaves_replaced_files_where_they_are()
    {
        var backend = new Backend();
        backend.Removed.AddRange([Row("/music/A/One.mp3"), Row("/music/.flower-replaced/Two.mp3") with { ReplacedTitle = "Two" }]);
        var viewModel = new SettingsViewModel(backend);
        await viewModel.LoadAsync(TestContext.Current.CancellationToken);

        await viewModel.RestoreAllRemovedFilesCommand.ExecuteAsync(null);

        Assert.Equal(["/music/A/One.mp3"], backend.Restored);
        Assert.False(viewModel.CanRestoreAllRemovedFiles);
        Assert.True(viewModel.HasRemovedFiles);
    }
}
