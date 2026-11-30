using System.Text.Json;

using Flower.Services;

namespace Flower.Server.Services;

// A server build installed from the app, kept in <data>/updates, and which
// build a start should run: that one, or the one that was started.
//
// The one started is the container's own image, and it stays what every start
// of the container begins as. So this is asked first thing (Program.cs), and
// hands over when the installed build is the newer of the two. Pulling an
// image that has caught up puts the installed one away.
//
// A build that cannot start must not take the server with it: each hand-over
// is counted, and the count cleared once the build has run for a while
// (Confirm). Too many in a row and it is dropped for the one that was started.
// Never confirmed even once, the database goes back to the copy made before
// it was installed, which it may have changed the schema of.
public sealed class InstalledUpdate
{
    public const string ServerDllName = "Flower.Server.dll";

    internal const int MaxAttempts = 3;

    // A build that has worked is not dropped for a few quick restarts.
    internal const int MaxAttemptsOnceConfirmed = 10;

    private sealed record State(string? Version = null, int Attempts = 0, bool Confirmed = false, string? FailedVersion = null);

    private readonly string _dataDirectory;
    // The build that is running.
    public string OwnVersion { get; }

    private readonly string _ownDirectory;

    public InstalledUpdate(string dataDirectory, string ownVersion, string ownDirectory)
    {
        _dataDirectory = dataDirectory;
        OwnVersion = ownVersion;
        _ownDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownDirectory));
    }

    public string Root => Path.Combine(_dataDirectory, "updates");

    private string StatePath => Path.Combine(Root, "installed.json");

    public string DatabaseBackup => Path.Combine(Root, "flower-before-update.db");

    // Versions are checked (ReleaseVersion) before one gets here, and hold
    // nothing a path could be made of.
    public string FolderFor(string version) => Path.Combine(Root, version);

    // The last build that was dropped, for the settings page to say so.
    public string? FailedVersion => Load().FailedVersion;

    // The build to hand over to, counting it as an attempt, or null to carry
    // on as this one.
    public string? DllToRun(Action<string> log)
    {
        var state = Load();
        if (state.Version is not { } version || IsRunning(version))
            return null;

        var dll = Path.Combine(FolderFor(version), ServerDllName);
        if (!ReleaseVersion.IsNewer(version, OwnVersion) || !File.Exists(dll))
        {
            Save(new State(FailedVersion: state.FailedVersion));
            Delete(FolderFor(version));
            return null;
        }

        if (state.Attempts >= (state.Confirmed ? MaxAttemptsOnceConfirmed : MaxAttempts))
        {
            log($"Flower.Server {version}, installed from the app, has not managed to start. Going back to {OwnVersion}.");
            if (!state.Confirmed)
                RestoreDatabase(log);
            Save(new State(FailedVersion: version));
            Delete(FolderFor(version));
            return null;
        }

        // A full disk must not be what stops the server starting, nor count
        // against the build.
        try
        {
            Save(state with { Attempts = state.Attempts + 1 });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Could not record this start: {ex.Message}");
        }

        log($"Starting Flower.Server {version}, installed from the app, in place of {OwnVersion}.");
        return dll;
    }

    // The build in FolderFor(version) is what the next start runs.
    public string Commit(string version)
    {
        Save(new State(version));
        return Path.Combine(FolderFor(version), ServerDllName);
    }

    // This build has run for a while, so it works. Clears away any other.
    public void Confirm()
    {
        var state = Load();
        if (state.Version is not { } version || !IsRunning(version))
            return;

        Save(new State(version, Attempts: 0, Confirmed: true));
        foreach (var folder in Directory.GetDirectories(Root))
        {
            if (Path.GetFileName(folder) != version)
                Delete(folder);
        }
    }

    private bool IsRunning(string version) =>
        string.Equals(_ownDirectory, Path.GetFullPath(FolderFor(version)), StringComparison.Ordinal);

    // Nothing has the database open: this runs before anything else starts.
    private void RestoreDatabase(Action<string> log)
    {
        if (!File.Exists(DatabaseBackup))
            return;

        var database = Path.Combine(_dataDirectory, "flower.db");
        foreach (var suffix in (string[])["", "-wal", "-shm"])
        {
            if (File.Exists(database + suffix))
                File.Move(database + suffix, Path.Combine(_dataDirectory, "flower-failed-update.db" + suffix), overwrite: true);
        }
        File.Copy(DatabaseBackup, database);
        log("The database is back to how it was before that update; the newer one is kept as flower-failed-update.db.");
    }

    private State Load()
    {
        try
        {
            return File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new State() : new State();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Unreadable is the same as none: run what was started.
            return new State();
        }
    }

    private void Save(State state)
    {
        Directory.CreateDirectory(Root);
        var temp = StatePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        File.Move(temp, StatePath, overwrite: true);
    }

    private static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next time; nothing runs it.
        }
    }
}
