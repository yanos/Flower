using Flower.Services;

namespace Flower.Tests.TestSupport;

// PinnedDataDirectory, with the user's home in the same temp directory as
// well - for what resolves off the home rather than AppDataDirectory, such as
// ITunesPlayCountImporter.ResolveLibraryXmlPath's Music-folder lookup. Through
// UserHome.ForThisFlow, the test's own, rather than HOME: HOME is the whole
// process's, so redirecting it reached every test running alongside, and one
// test putting it back could send another's lookups into the real home.
public abstract class IsolatedHome : PinnedDataDirectory
{
    private readonly string? _previousHome;

    protected string Home => DataDirectory;

    protected IsolatedHome()
    {
        _previousHome = UserHome.ForThisFlow;
        UserHome.ForThisFlow = DataDirectory;
    }

    public override void Dispose()
    {
        UserHome.ForThisFlow = _previousHome;
        base.Dispose();
    }
}
