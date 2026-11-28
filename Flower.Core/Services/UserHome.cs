using System;

namespace Flower.Services;

// The user's home folder, where Music.app keeps its preferences and its
// library file. A test gives itself its own (ForThisFlow) rather than
// changing HOME, which is the whole process's and so every other test's too.
public static class UserHome
{
    private static readonly FlowOverride<string> _override = new();

    public static string Path =>
        _override.Value ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string? ForThisFlow
    {
        get => _override.ForThisFlow;
        set => _override.ForThisFlow = value;
    }
}
