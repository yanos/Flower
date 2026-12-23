using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

using Microsoft.Extensions.Options;

using Flower.Persistence.Sql;
using Flower.Server.Configuration;
using Flower.Services;

namespace Flower.Server.Services;

// Whether this build can be updated from the app, and why not when it cannot.
//
// The published package (scripts/package-server.sh) is Linux's, which is what
// the image is. A server built from source is updated where it was built.
public sealed record ServerUpdateSupport(bool IsSupported, string? Reason)
{
    public static ServerUpdateSupport ForThisBuild()
    {
        var isRelease = typeof(ServerUpdateSupport).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(m => m.Key == "FlowerReleaseBuild" && m.Value == "true");
        return isRelease && OperatingSystem.IsLinux()
            ? new(true, null)
            : new(false, "This server was built from source, so it is updated where it was built.");
    }
}

// Where the packages come from: GitHub, or a test's handler.
public sealed record ServerUpdateSource(HttpClient Http);

// Updating this server from an administrator's app: finds the newest build its
// channel offers, downloads it into the data directory (InstalledUpdate), and
// restarts into it. It asks GitHub only when an administrator opens the
// server's settings, checks, or installs.
//
// Not through Docker: a container that can replace itself needs the Docker
// socket, which is root on the machine, in the hands of the one process here
// that answers the internet.
public sealed class ServerUpdates(
    ServerUpdateSource source,
    ServerUpdateSupport support,
    InstalledUpdate installed,
    ServerRestart restart,
    IOptionsMonitor<FlowerServerOptions> options,
    FlowerDb database,
    ILogger<ServerUpdates> logger,
    TimeProvider clock)
{
    public const string AssetSuffix = "-server.tar.gz";

    // Opening the settings page a few times asks GitHub once.
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(15);

    // Within what the app waits for an answer.
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();

    private (UpdateChannel Channel, DateTimeOffset At, ReleaseAsset? Found)? _checked;
    private string? _error;
    private string _state = ServerUpdateStates.Idle;
    private string? _installing;
    private double? _progress;

    // The install in flight, for tests to wait on.
    internal Task Installing { get; private set; } = Task.CompletedTask;

    public bool IsInstalling
    {
        get
        {
            lock (_lock)
                return _state is ServerUpdateStates.Downloading or ServerUpdateStates.Installing;
        }
    }

    private string? Unsupported =>
        !options.CurrentValue.InAppUpdates ? "Updating from the app is turned off on this server (InAppUpdates)."
        : support.Reason ?? (restart.CanRestart ? null : "This server cannot restart itself.");

    public ServerUpdateDto Describe(string? channelOverriddenBy)
    {
        lock (_lock)
        {
            var channel = options.CurrentValue.UpdateChannel;
            var found = _checked is { } check && check.Channel == channel ? check.Found : null;
            return new ServerUpdateDto(
                installed.OwnVersion,
                channel.ToString(),
                _installing ?? found?.Version,
                Unsupported is null,
                Unsupported,
                _state,
                _progress,
                _error ?? (installed.FailedVersion is { } failed ? $"Flower {failed} was installed but could not start, so it was removed." : null),
                restart.CanRestart,
                restart.InstanceId,
                _checked is { } last && last.Channel == channel ? last.At : null,
                channelOverriddenBy,
                restart.StartedAt);
        }
    }

    public async Task CheckAsync(bool force, CancellationToken ct)
    {
        var channel = options.CurrentValue.UpdateChannel;
        await _gate.WaitAsync(ct);
        try
        {
            if (!force && _checked is { } last && last.Channel == channel && clock.GetUtcNow() - last.At < CacheFor)
                return;

            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(CheckTimeout);
                var found = await new ReleaseFeed(source.Http).NewestAsync(channel, AssetSuffix, limit.Token);
                lock (_lock)
                {
                    _checked = (channel, clock.GetUtcNow(),
                        found != null && ReleaseVersion.IsNewer(found.Version, installed.OwnVersion) ? found : null);
                    if (_state is ServerUpdateStates.Idle or ServerUpdateStates.Failed)
                        (_state, _error) = (ServerUpdateStates.Idle, null);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Checking for a newer server failed");
                lock (_lock)
                    _error = $"Couldn't check for updates: {ex.Message}";
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // False, and nothing done, when this server cannot or already is.
    public bool TryStartInstall()
    {
        lock (_lock)
        {
            if (Unsupported != null || restart.IsRequested
                || _state is ServerUpdateStates.Downloading or ServerUpdateStates.Installing or ServerUpdateStates.Restarting)
                return false;

            (_state, _error, _progress) = (ServerUpdateStates.Downloading, null, null);
            Installing = Task.Run(InstallAsync);
            return true;
        }
    }

    private async Task InstallAsync()
    {
        string? package = null, staged = null;
        try
        {
            // Asked again, so the newest is what goes in: a dev build found
            // when the page was opened may have been followed since.
            var asset = await new ReleaseFeed(source.Http).NewestAsync(options.CurrentValue.UpdateChannel, AssetSuffix);
            if (asset is null || !ReleaseVersion.IsNewer(asset.Version, installed.OwnVersion))
                throw new UpdateFailedException("There is no newer version to install.");

            lock (_lock)
                _installing = asset.Version;
            logger.LogInformation("Installing Flower.Server {Version}", asset.Version);

            Directory.CreateDirectory(installed.Root);
            package = Path.Combine(installed.Root, "package.tar.gz");
            staged = Path.Combine(installed.Root, "staged");
            await UpdateDownload.FetchAsync(source.Http, asset, package, new Reporter(value =>
            {
                lock (_lock)
                    _progress = value;
            }));

            lock (_lock)
                (_state, _progress) = (ServerUpdateStates.Installing, null);

            Recreate(staged);
            await using (var file = File.OpenRead(package))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(gzip, staged, overwriteFiles: false);
            Check(staged, asset.Version);

            BackUpDatabase();

            var folder = installed.FolderFor(asset.Version);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.Move(staged, folder);
            var dll = installed.Commit(asset.Version);

            lock (_lock)
                _state = ServerUpdateStates.Restarting;
            logger.LogInformation("Flower.Server {Version} is in place; restarting into it", asset.Version);
            restart.Request(dll);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Installing a server update failed");
            lock (_lock)
            {
                (_state, _progress, _installing) = (ServerUpdateStates.Failed, null, null);
                _error = $"Couldn't install the update: {ex.Message}";
            }
        }
        finally
        {
            if (package != null)
                File.Delete(package);
            if (staged != null && Directory.Exists(staged))
                Directory.Delete(staged, recursive: true);
        }
    }

    // That it is the version it was published as, and that the .NET runtime
    // here can run it - the image's, which an update does not change.
    private static void Check(string folder, string version)
    {
        var dll = Path.Combine(folder, InstalledUpdate.ServerDllName);
        if (!File.Exists(dll))
            throw new UpdateFailedException("The download has no server in it.");

        var built = AppVersion.StripBuildMetadata(FileVersionInfo.GetVersionInfo(dll).ProductVersion ?? "");
        if (ReleaseVersion.Compare(built, version) != 0)
            throw new UpdateFailedException($"The download is {built}, not {version}.");

        if (RequiredRuntimeMajor(Path.ChangeExtension(dll, ".runtimeconfig.json")) is { } required && required > Environment.Version.Major)
            throw new UpdateFailedException($"Flower {version} needs .NET {required}, which this server's image does not have. Pull a newer image instead.");
    }

    internal static int? RequiredRuntimeMajor(string runtimeConfig)
    {
        if (!File.Exists(runtimeConfig))
            return null;

        using var document = JsonDocument.Parse(File.ReadAllText(runtimeConfig));
        if (!document.RootElement.TryGetProperty("runtimeOptions", out var runtime))
            return null;

        var frameworks = runtime.TryGetProperty("frameworks", out var several) ? several.EnumerateArray().ToList()
            : runtime.TryGetProperty("framework", out var one) ? [one]
            : [];
        return frameworks
            .Select(f => f.TryGetProperty("version", out var v) && Version.TryParse(v.GetString()?.Split('-')[0], out var parsed) ? parsed.Major : 0)
            .DefaultIfEmpty(0)
            .Max();
    }

    private void BackUpDatabase()
    {
        File.Delete(installed.DatabaseBackup);
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "VACUUM INTO $path";
        command.Parameters.AddWithValue("$path", installed.DatabaseBackup);
        command.ExecuteNonQuery();
    }

    private static void Recreate(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
    }

    // Progress<T> would post each report to the thread pool, out of order.
    private sealed class Reporter(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

// Tells InstalledUpdate this build works, once it has run for a while.
public sealed class UpdateConfirmation(
    InstalledUpdate installed, IHostApplicationLifetime lifetime, ILogger<UpdateConfirmation> logger) : BackgroundService
{
    private static readonly TimeSpan After = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var started = new TaskCompletionSource();
            using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            await started.Task.WaitAsync(stoppingToken);
            await Task.Delay(After, stoppingToken);
            installed.Confirm();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record that this build started");
        }
    }
}
