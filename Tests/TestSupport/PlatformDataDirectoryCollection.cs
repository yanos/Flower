namespace Flower.Tests.TestSupport;

// The tests that take turns, because something they change or lean on is
// process-wide and has no per-test value: crash reporting's switch,
// PlatformContextMenu.Current (the context-menu tests point it at a recording
// stub), and the headless UI tests, which share one dispatcher and much of
// TestIoc's container. Tests in one named collection never run in parallel
// with each other.
//
// Not the app-data directory any more, nor HOME: PinnedDataDirectory and
// IsolatedHome give each test its own (PlatformDataDirectory.ForThisFlow,
// UserHome.ForThisFlow), so a test that only writes app data needs no
// collection. The name stayed.
[CollectionDefinition("PlatformDataDirectory")]
public sealed class PlatformDataDirectoryCollection
{
}
