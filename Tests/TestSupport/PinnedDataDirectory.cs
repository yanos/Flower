using System;
using System.Collections.Generic;
using System.IO;

using Flower.Persistence;

namespace Flower.Tests.TestSupport;

// Base class for tests whose subject writes under AppDataDirectory. Without
// this they would read and write the developer's real library.json/
// settings.json. The directory is the test's own (PlatformDataDirectory
// .ForThisFlow): what the test runs and starts writes there, and a test
// running beside it in another collection writes to its own, so these need
// no collection of their own. IsolatedHome's HOME is process-wide and does.
//
// Under that, AssemblySetup pins a temp directory for the whole assembly, so
// an unpinned test, or a save started outside any test, writes somewhere
// disposable rather than into the developer's real Application Support
// directory.
public abstract class PinnedDataDirectory : IDisposable
{
    protected string DataDirectory { get; }

    private readonly string? _previous;

    // Things built by a test that must not outlive it - above all a
    // MainViewModel, whose PeerSyncCoordinator starts a periodic DispatcherTimer
    // that keeps ticking on the shared headless dispatcher until it is disposed
    // (see MainViewModelHarness.Parts and TestSupport/AssemblySetup.cs). Owning
    // them here rather than at the end of each test body also means a failing
    // assertion cannot skip the teardown.
    private readonly List<IDisposable> _owned = new();

    protected PinnedDataDirectory()
    {
        DataDirectory = Directory.CreateTempSubdirectory("flower-test-appdata").FullName;
        _previous = PlatformDataDirectory.ForThisFlow;
        PlatformDataDirectory.ForThisFlow = DataDirectory;
    }

    protected T Own<T>(T disposable) where T : IDisposable
    {
        _owned.Add(disposable);
        return disposable;
    }

    public virtual void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
            _owned[i].Dispose();
        _owned.Clear();

        PlatformDataDirectory.ForThisFlow = _previous;
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }
}
