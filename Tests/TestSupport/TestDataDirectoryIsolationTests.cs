using System;
using System.IO;
using System.Threading.Tasks;

using Flower.Controls;
using Flower.Persistence;
using Flower.Tests.TestSupport;

using Xunit;

namespace Flower.Tests.Persistence;

// Guards the floor under every other test in this assembly: nothing here may
// write to the developer's own ~/Library/Application Support/Flower.
//
// This is not a hypothetical. A ColumnManager registered in TestIoc over a
// throwaway AppSettings wrote a *default* AppSettings over the real
// settings.json - wiping the library folder list, re-enabling the iTunes
// integration and forgetting the paired server - because its debounced save
// fires 500ms after a column changes, by which time the test class that had
// pinned a directory has disposed and restored the global to null, and null
// means the real one. AtomicJsonFile keeps a single generation of backup, so a
// second such write also took settings.json.bak and left nothing to recover
// from.
//
// Not deriving from PinnedDataDirectory, which is the whole point: it has to
// observe what an unpinned test sees. In the collection because a few tests
// there still set the process-wide directory itself.
[Collection("PlatformDataDirectory")]
public class TestDataDirectoryIsolationTests
{
    [Fact]
    public void An_unpinned_test_never_resolves_the_real_application_support_directory()
    {
        Assert.Equal(AssemblySetup.DefaultDataDirectory, PlatformDataDirectory.Current);
        Assert.Equal(AssemblySetup.DefaultDataDirectory, AppDataDirectory.Path);
    }

    // Two tests at once, each with its own directory: neither sees the other's.
    [Fact]
    public async Task Tests_running_side_by_side_each_keep_their_own_directory()
    {
        var gate = new TaskCompletionSource();
        async Task<string> InADirectoryOf(string name)
        {
            PlatformDataDirectory.ForThisFlow = Path.Combine(Path.GetTempPath(), name);
            await gate.Task;
            return await Task.Run(() => AppDataDirectory.Path);
        }

        var first = InADirectoryOf("first");
        var second = InADirectoryOf("second");
        gate.SetResult();

        Assert.Equal(Path.Combine(Path.GetTempPath(), "first"), await first);
        Assert.Equal(Path.Combine(Path.GetTempPath(), "second"), await second);
        Assert.Equal(AssemblySetup.DefaultDataDirectory, AppDataDirectory.Path);
    }

    // The exact shape of the accident, reproduced: a ColumnManager built the way
    // TestIoc builds one, a column change, and the debounced save that follows.
    [Fact]
    public async Task A_debounced_column_save_lands_in_the_test_directory_not_the_real_one()
    {
        var written = Path.Combine(AssemblySetup.DefaultDataDirectory, "settings.json");
        if (File.Exists(written))
            File.Delete(written);

        var manager = new ColumnManager(new AppSettings(), new AppSettingsStore());
        foreach (var column in manager.Columns)
        {
            column.Width += 7;
            break;
        }

        // Until ColumnManager's 500ms debounce has run the save, not a fixed
        // wait past it.
        var deadline = Environment.TickCount64 + 10_000;
        while (!File.Exists(written) && Environment.TickCount64 < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(written),
            $"the debounced column save did not land in {written} - check where it went instead");
    }
}
