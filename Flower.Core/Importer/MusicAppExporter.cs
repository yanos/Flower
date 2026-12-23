using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;

namespace Flower.Importer;

// Has Music.app write its library to an XML file. Asking launches it when it
// is closed, so it is closed again afterwards, unless it was already open.
// `run` executes an AppleScript and returns its output, or null if it failed.
internal sealed class MusicAppExporter(ILogger logger, Func<string, TimeSpan, string?> run)
{
    internal const string IsRunningScript = "application \"Music\" is running";

    // Someone who started using Music.app during the export keeps it. The
    // outer check matters: telling a closed app to quit would launch it.
    internal const string QuitScript = """
        if application "Music" is running then
            tell application "Music"
                if player state is stopped and not frontmost then quit
            end tell
        end if
        """;

    // Two exports at once would have the first to finish quit Music.app under
    // the other, which had found it open.
    private static readonly object Gate = new();

    public MusicAppExporter(ILogger logger) : this(logger, (script, timeout) => RunOsascript(script, timeout, logger))
    {
    }

    public bool TryExport(string path)
    {
        lock (Gate)
        {
            // Quit only on a definite "false": an unanswered question is no
            // licence to close the user's app.
            var wasClosed = run(IsRunningScript, TimeSpan.FromSeconds(10)) == "false";
            try
            {
                var script = $"tell application \"Music\" to export source 1 as XML to (POSIX file \"{path}\")";
                return run(script, TimeSpan.FromSeconds(60)) != null && File.Exists(path);
            }
            finally
            {
                if (wasClosed && run(QuitScript, TimeSpan.FromSeconds(10)) == null)
                    logger.LogDebug("Could not quit Music.app after its library export");
            }
        }
    }

    private static string? RunOsascript(string script, TimeSpan timeout, ILogger logger)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "osascript", ArgumentList = { "-e", script }, UseShellExecute = false,
                RedirectStandardOutput = true,
            });
            if (process == null)
                return null;
            if (!process.WaitForExit(timeout))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                return null;
            }
            return process.ExitCode == 0 ? process.StandardOutput.ReadToEnd().Trim() : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not run a Music.app script");
            return null;
        }
    }
}
