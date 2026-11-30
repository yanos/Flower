using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Flower.Services
{
    // Replaces the running .app with the one in a downloaded dmg.
    //
    // The new bundle is copied out beside the old one while Flower runs, and
    // checked; a small shell script then waits for Flower to exit, swaps the
    // two with renames, and opens the result. Renames because they cannot
    // half happen, and after the exit because a running app loads files from
    // its bundle for as long as it runs.
    //
    // No signature to check it against: the app is not signed with an
    // identity yet, so what vouches for the dmg is the SHA-256 GitHub lists
    // for it (UpdateDownload). Nothing fetched this way is quarantined, so
    // Gatekeeper does not ask about it again.
    // The process to wait for and the reopening are parameters for the tests.
    public sealed class MacBundleInstaller(string bundle, string logFile, int? processId = null, bool reopen = true)
    {
        private readonly string _parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(bundle)) ?? "/";

        public void ThrowIfNotReplaceable()
        {
            // macOS runs a quarantined app that was never moved from a hidden
            // read-only copy, so there is nothing at this path to replace.
            if (bundle.Contains("/AppTranslocation/", StringComparison.Ordinal))
                throw new UpdateFailedException("Move Flower to the Applications folder, open it from there, and try again.");

            if (!CanWriteTo(_parent))
                throw new UpdateFailedException($"Flower can't replace itself in {_parent}: this account may not change that folder.");
        }

        // Stages the dmg's app and starts the script that swaps it in once
        // this process ends. `work` is deleted by the script.
        public async Task InstallOnExitAsync(string dmg, string work, CancellationToken ct = default)
        {
            ThrowIfNotReplaceable();

            // Beside the old one, so the swap stays on one volume.
            var staged = Path.Combine(_parent, $".Flower-update-{Guid.NewGuid():N}.app");
            try
            {
                await CopyFromImageAsync(dmg, Path.Combine(work, "mount"), staged, ct);
                await CheckAsync(staged, ct);
                StartSwap(staged, work);
            }
            catch
            {
                TryDelete(staged);
                throw;
            }
        }

        private static async Task CopyFromImageAsync(string dmg, string mount, string staged, CancellationToken ct)
        {
            Directory.CreateDirectory(mount);
            await RunAsync("/usr/bin/hdiutil", ct, "attach", "-nobrowse", "-noautoopen", "-readonly", "-mountpoint", mount, dmg);
            try
            {
                var app = Path.Combine(mount, "Flower.app");
                if (!Directory.Exists(app))
                    throw new UpdateFailedException("The download has no Flower in it.");
                await RunAsync("/usr/bin/ditto", ct, app, staged);
            }
            finally
            {
                await RunAsync("/usr/bin/hdiutil", CancellationToken.None, "detach", "-force", mount);
            }
        }

        // Whole, by its own seal, and the same app as this one.
        private async Task CheckAsync(string staged, CancellationToken ct)
        {
            await RunAsync("/usr/bin/codesign", ct, "--verify", "--deep", "--strict", staged);

            var mine = await BundleIdAsync(bundle, ct);
            var theirs = await BundleIdAsync(staged, ct);
            if (mine != theirs)
                throw new UpdateFailedException($"The download is {theirs}, not {mine}.");
        }

        private static async Task<string> BundleIdAsync(string app, CancellationToken ct) =>
            (await RunAsync("/usr/bin/plutil", ct,
                "-extract", "CFBundleIdentifier", "raw", "-o", "-", Path.Combine(app, "Contents", "Info.plist"))).Trim();

        // $1 pid, $2 bundle, $3 staged, $4 work, $5 reopen. Waits a minute for the
        // process; one still running is left alone with its own bundle. A
        // failed swap puts the old bundle back, and either way something
        // opens, so pressing Install never ends with no Flower at all.
        private const string SwapScript = """
            tries=0
            while kill -0 "$1" 2>/dev/null; do
              tries=$((tries + 1))
              if [ "$tries" -gt 300 ]; then
                echo "Flower did not exit; update abandoned"
                rm -rf "$3" "$4"
                exit 1
              fi
              sleep 0.2
            done
            old="$3.old"
            if mv "$2" "$old"; then
              if mv "$3" "$2"; then
                rm -rf "$old"
                echo "Updated $2"
              else
                mv "$old" "$2"
                echo "Could not move the new version into place"
              fi
            else
              echo "Could not move the old version aside"
            fi
            rm -rf "$3" "$4"
            [ "$5" = true ] && /usr/bin/open "$2"
            """;

        private void StartSwap(string staged, string work)
        {
            // Through a file rather than -c, so stdout can go to the log: the
            // pipes of a process that is about to exit would take it down.
            var script = Path.Combine(work, "swap.sh");
            File.WriteAllText(script, $"exec >>'{logFile.Replace("'", "'\\''")}' 2>&1 </dev/null\ndate\n{SwapScript}");
            var start = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                WorkingDirectory = "/",
                ArgumentList = { script, (processId ?? Environment.ProcessId).ToString(), bundle, staged, work, reopen ? "true" : "false" },
            };
            using var process = Process.Start(start) ?? throw new UpdateFailedException("The update could not be started.");
        }

        // A rename in and out of the folder, which is what the swap will do.
        private static bool CanWriteTo(string folder)
        {
            var probe = Path.Combine(folder, $".flower-update-probe-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(probe);
                Directory.Delete(probe);
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }

        public static void TryDelete(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }
        }

        private static async Task<string> RunAsync(string tool, CancellationToken ct, params string[] arguments)
        {
            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start) ?? throw new UpdateFailedException($"{Path.GetFileName(tool)} could not be started.");
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                throw new UpdateFailedException($"{Path.GetFileName(tool)} failed: {(await errors).Trim()}");
            return await output;
        }
    }
}
