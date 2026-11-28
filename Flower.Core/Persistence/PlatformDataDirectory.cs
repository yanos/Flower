using Flower.Services;

namespace Flower.Persistence
{
    // Overrides the base app-data directory on platforms the shared project can't
    // resolve on its own (Android's FilesDir requires Android.App, unavailable here).
    // Set by the platform entry point before Avalonia starts; left null everywhere
    // else, where AppDataDirectory resolves the path itself.
    public static class PlatformDataDirectory
    {
        private static readonly FlowOverride<string> _directory = new();

        // ForThisFlow's directory where one is set, the process's otherwise.
        public static string? Current
        {
            get => _directory.Value;
            set => _directory.Process = value;
        }

        // A directory for the code running now and whatever it starts, so tests
        // running side by side each write to their own (see FlowOverride).
        public static string? ForThisFlow
        {
            get => _directory.ForThisFlow;
            set => _directory.ForThisFlow = value;
        }
    }
}
