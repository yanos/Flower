using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;

using Microsoft.Extensions.Logging;

using Flower.Services;

namespace Flower.Logging
{
    // A native crash (e.g. inside ffaudio or miniaudio) bypasses
    // AppDomain.UnhandledException entirely - it never becomes a managed
    // exception, so App.axaml.cs's existing hook never fires for it. Rather
    // than installing our own signal/SEH handlers (risking interference with
    // the CLR's own use of them), this
    // reads back whatever the OS/runtime already recorded about the previous
    // run's crash and folds it into this run's log, so it doesn't just vanish.
    // The newest crash it finds also comes back as a PendingCrash, which the
    // caller records so this launch can offer to report it.
    //
    // On a desktop the parent process normally gets there first, moments after
    // the crash (CrashWatcher, through TakeCrashOfProcess). This launch's scan
    // is for a crash whose parent went down with it.
    //
    // Windows: the CLR already writes native-fault ("Application Error", ID
    // 1000) and managed-unhandled (".NET Runtime", ID 1026) entries to the
    // Application event log automatically - nothing to enable.
    // Linux: relies on .NET's own DOTNET_EnableCrashReport feature, enabled
    // via a one-time self-relaunch (CrashReportRelaunch - the env vars have to
    // be set before the CLR starts, which is too late to do from here).
    // macOS: the report macOS itself writes for every crash
    // (~/Library/Logs/DiagnosticReports/<process>-<time>.ips), which names the
    // fault (EXC_BAD_ACCESS, SIGSEGV, the address) and the faulting thread's
    // frames by library and symbol. .NET's is not turned on there
    // (CrashReportRelaunch says why), but is read if someone's environment did.
    public static class CrashReportScanner
    {
        // Where CrashReportRelaunch points DOTNET_DbgMiniDumpName
        // on Linux/macOS.
        public static string CrashReportsDirectory => Path.Combine(AppLogging.LogsDirectory, "crash-reports");

        private static string WindowsMarkerPath => Path.Combine(AppLogging.LogsDirectory, "windows-crash-scan.marker");

        // Only Application Error (native faults) and .NET Runtime (managed
        // unhandled exceptions that reached the OS crash-reporting layer,
        // e.g. before any of our own handlers could run) are relevant here -
        // everything else in the Application log belongs to other software
        // on the machine.
        private const string WindowsEventSources = "Application Error";
        private const string DotNetRuntimeEventSource = ".NET Runtime";

        // A report an operating system is still writing when the watcher stops
        // waiting for it. The scan markers are set this far ahead, so the next
        // launch does not take it for a second crash.
        private static readonly TimeSpan LateReport = TimeSpan.FromSeconds(30);

        // The crash of one process that has just died, for the parent that
        // was waiting on it: the report is taken, so the next launch does not
        // report it again. macOS's says more than .NET's, naming the C function
        // that faulted, and lands a moment after it.
        public static PendingCrash? TakeCrashOfProcess(ILogger logger, int processId, DateTimeOffset startedAt, TimeSpan wait, string? processPath = null)
        {
            var fromDotNet = TakeDotNetReport(logger, processId);

            if (OperatingSystem.IsMacOS())
            {
                var fromMacOS = Await(() => FindMacReport(processId, startedAt, processPath), wait);
                WriteMarker(MacMarkerPath, DateTime.UtcNow + LateReport);
                return fromMacOS ?? fromDotNet;
            }

            if (OperatingSystem.IsWindows())
                return TakeWindowsEvent(logger, processId, startedAt, wait);

            return fromDotNet;
        }

        private static PendingCrash? Await(Func<PendingCrash?> find, TimeSpan wait)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var crash = find();
                if (crash != null || waited.Elapsed >= wait)
                    return crash;
                Thread.Sleep(100);
            }
        }

        private static PendingCrash? TakeDotNetReport(ILogger logger, int processId)
        {
            var path = Path.Combine(CrashReportsDirectory, $"flower-{processId}.dmp.crashreport.json");
            if (!File.Exists(path))
                return null;

            try
            {
                return DescribeCrashReport(File.ReadAllText(path), new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to read crash report {File}", path);
                return null;
            }
            finally
            {
                TryDelete(path);
            }
        }

        private static PendingCrash? FindMacReport(int processId, DateTimeOffset startedAt, string? processPath)
        {
            var processName = Path.GetFileName(processPath ?? Environment.ProcessPath);
            if (string.IsNullOrEmpty(processName) || !Directory.Exists(MacDiagnosticReportsDirectory))
                return null;

            foreach (var file in Directory.GetFiles(MacDiagnosticReportsDirectory, processName + "-*.ips"))
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written < startedAt.UtcDateTime)
                    continue;

                try
                {
                    var content = File.ReadAllText(file);
                    if (MacReportProcessId(content) == processId)
                        return DescribeMacReport(content, new DateTimeOffset(written, TimeSpan.Zero));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Still being written, most likely: the next look has it.
                }
            }

            return null;
        }

        private static int? MacReportProcessId(string content)
        {
            var newline = content.IndexOf('\n');
            using var document = JsonDocument.Parse(newline >= 0 ? content[(newline + 1)..] : content);
            return document.RootElement.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var id) ? id : null;
        }

        // A crash found here belongs to a run that has already ended. Its
        // Version is set only where the report itself names the build
        // (macOS); otherwise it stays unknown, and is sent as that
        // (CrashReporting.UnknownRelease). LogFile is left for the caller,
        // which knows where the last log is.
        public static PendingCrash? ScanAndLog(ILogger logger)
        {
            if (OperatingSystem.IsWindows())
                return ScanWindowsEventLog(logger);
            if (OperatingSystem.IsMacOS())
            {
                var fromMacOS = ScanMacDiagnosticReports(logger);
                var fromDotNet = ScanCrashReportFiles(logger);
                return fromMacOS ?? fromDotNet;
            }
            if (OperatingSystem.IsLinux())
                return ScanCrashReportFiles(logger);
            return null;
        }

        // Where macOS keeps the crash reports it writes for this user's
        // processes. Settable for tests.
        public static string MacDiagnosticReportsDirectory { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "DiagnosticReports");

        private static string MacMarkerPath => Path.Combine(AppLogging.LogsDirectory, "macos-crash-scan.marker");

        // Flower's own reports among everyone's: macOS names each after the
        // process, and this is the process. Newer than the last scan only -
        // macOS keeps them for weeks, and they are not Flower's to delete. A
        // first scan looks back a day, as the Windows one does.
        public static PendingCrash? ScanMacDiagnosticReports(ILogger logger, string? processPath = null)
        {
            // The executable's whole name: GetFileNameWithoutExtension would
            // take "Flower.Desktop" for "Flower" plus an extension, and find
            // nothing (it did, until a deliberate crash showed it).
            var processName = Path.GetFileName(processPath ?? Environment.ProcessPath);
            if (string.IsNullOrEmpty(processName) || !Directory.Exists(MacDiagnosticReportsDirectory))
                return null;

            var since = ReadMarker(MacMarkerPath) ?? DateTime.UtcNow.AddHours(-24);
            var now = DateTime.UtcNow;
            PendingCrash? newest = null;
            try
            {
                foreach (var file in Directory.GetFiles(MacDiagnosticReportsDirectory, processName + "-*.ips"))
                {
                    var written = File.GetLastWriteTimeUtc(file);
                    if (written <= since)
                        continue;

                    try
                    {
                        var crash = DescribeMacReport(File.ReadAllText(file), new DateTimeOffset(written, TimeSpan.Zero));
                        logger.LogCritical("Crash found in macOS's crash reports ({File}): {Summary}\n{Frames}",
                            Path.GetFileName(file), crash.Summary, crash.Details);
                        if (newest == null || crash.When > newest.When)
                            newest = crash;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to read macOS crash report {File}", file);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to scan macOS's crash reports");
            }

            WriteMarker(MacMarkerPath, now);
            return newest;
        }

        // An .ips file: a line of JSON about the report, then the report as
        // JSON. Only the fault and the faulting thread's frames are kept -
        // the rest carries a reporter key, a sleep/wake ID, the Mac's model
        // and the path the app ran from, none of which is the crash.
        public static PendingCrash DescribeMacReport(string content, DateTimeOffset when)
        {
            var newline = content.IndexOf('\n');
            using var document = JsonDocument.Parse(newline >= 0 ? content[(newline + 1)..] : content);
            var root = document.RootElement;

            var fault = "Native crash";
            var detail = new StringBuilder();
            if (root.TryGetProperty("exception", out var exception) && exception.ValueKind == JsonValueKind.Object)
            {
                var signal = Text(exception, "signal");
                var type = Text(exception, "type");
                fault = (signal, type) switch
                {
                    ({ Length: > 0 }, { Length: > 0 }) => $"{signal} ({type})",
                    ({ Length: > 0 }, _) => signal,
                    (_, { Length: > 0 }) => type,
                    _ => fault,
                };
                if (Text(exception, "subtype") is { Length: > 0 } subtype)
                    detail.AppendLine(subtype);
            }

            string? topFrame = null;
            if (root.TryGetProperty("faultingThread", out var faulting) && faulting.TryGetInt32(out var index)
                && root.TryGetProperty("threads", out var threads) && threads.ValueKind == JsonValueKind.Array
                && index >= 0 && index < threads.GetArrayLength()
                && threads[index].TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.Array)
            {
                root.TryGetProperty("usedImages", out var images);
                foreach (var frame in frames.EnumerateArray().Take(ReportedFrames))
                {
                    string? image = null;
                    if (frame.TryGetProperty("imageIndex", out var imageIndex) && imageIndex.TryGetInt32(out var i)
                        && images.ValueKind == JsonValueKind.Array && i >= 0 && i < images.GetArrayLength())
                    {
                        image = Text(images[i], "name");
                    }

                    var symbol = Text(frame, "symbol");
                    var name = (image, symbol) switch
                    {
                        ({ Length: > 0 }, { Length: > 0 }) => $"{image}!{symbol}",
                        ({ Length: > 0 }, _) => $"{image}+{Text(frame, "imageOffset")}",
                        _ => "?",
                    };
                    if (image != null)
                        topFrame ??= name;
                    detail.Append("  at ").AppendLine(name);
                }
            }

            var summary = topFrame != null ? $"{fault} in {topFrame}" : fault;
            var version = newline >= 0 ? MacReportVersion(content[..newline]) : null;
            return new PendingCrash(summary, detail.ToString().TrimEnd(), version, null, when, Native: true);
        }

        // The build named by an .ips file's header line. The bundle's version
        // is numbers only, so a pre-release cannot say so there: a package of
        // one has a build number of 0 instead (scripts/package-desktop.sh),
        // and a build that was never packaged says "2" for both. Only a
        // package of a release has X.Y.Z twice; anything else comes back
        // labelled a pre-release, which is never reported.
        private static string? MacReportVersion(string header)
        {
            try
            {
                using var document = JsonDocument.Parse(header);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || Text(document.RootElement, "app_version") is not { Length: > 0 } version)
                {
                    return null;
                }

                var isRelease = Version.TryParse(version, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0
                    && Text(document.RootElement, "build_version") == version;
                return isRelease ? version : $"{version}-prerelease";
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static PendingCrash? ScanCrashReportFiles(ILogger logger)
        {
            if (!Directory.Exists(CrashReportsDirectory))
                return null;

            PendingCrash? newest = null;
            foreach (var file in Directory.GetFiles(CrashReportsDirectory, "*.crashreport.json"))
            {
                try
                {
                    var content = File.ReadAllText(file);
                    logger.LogCritical("Native crash report found from previous run ({File}):\n{Content}", Path.GetFileName(file), content);
                    var when = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                    if (newest == null || when > newest.When)
                        newest = DescribeCrashReport(content, when);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to read crash report {File}", file);
                }
                finally
                {
                    TryDelete(file);
                }
            }

            return newest;
        }

        // A crash MetricKit reported on iOS (the phone head's AppDelegate), as
        // Apple describes it: a signal and a Mach exception by number, and
        // the call stacks as JSON - each stack a chain of frames, every frame
        // holding the one it was called from in subFrames, named by binary
        // and offset rather than symbol. The attributed thread is the one
        // that crashed. Nothing in it names the device or the person.
        //
        // The version is MetricKit's own record of the build that crashed,
        // which may not be the one running now: an iOS bundle carries the full
        // pre-release label (Directory.Build.targets), except a store build,
        // whose version is numbers only. A pre-release one has 0 as the second
        // part of its build number instead (scripts/package-ios.sh).
        public static PendingCrash DescribeMetricKitCrash(int? signal, int? exceptionType, string? terminationReason, string? callStackTree, DateTimeOffset when, string? version = null, string? buildVersion = null)
        {
            if (version != null && buildVersion?.Split('.') is [_, "0", ..] && !AppVersion.IsPrerelease(version))
                version = $"{version}-prerelease";

            var signalName = signal is { } s && Signals.TryGetValue(s, out var named) ? named : signal?.ToString(CultureInfo.InvariantCulture);
            var exceptionName = exceptionType is { } e && MachExceptions.TryGetValue(e, out var machName) ? machName : exceptionType?.ToString(CultureInfo.InvariantCulture);
            var fault = (signalName, exceptionName) switch
            {
                ({ } sn, { } en) => $"{sn} ({en})",
                ({ } sn, null) => sn,
                (null, { } en) => en,
                _ => "Native crash",
            };

            var detail = new StringBuilder();
            if (!string.IsNullOrEmpty(terminationReason))
                detail.AppendLine(terminationReason);

            string? topFrame = null;
            try
            {
                if (!string.IsNullOrEmpty(callStackTree))
                {
                    using var document = JsonDocument.Parse(callStackTree);
                    if (document.RootElement.TryGetProperty("callStacks", out var stacks) && stacks.ValueKind == JsonValueKind.Array)
                    {
                        var crashed = stacks.EnumerateArray()
                            .FirstOrDefault(stack => stack.TryGetProperty("threadAttributed", out var attributed) && attributed.ValueKind == JsonValueKind.True);
                        if (crashed.ValueKind == JsonValueKind.Object
                            && crashed.TryGetProperty("callStackRootFrames", out var roots) && roots.ValueKind == JsonValueKind.Array
                            && roots.GetArrayLength() > 0)
                        {
                            var frame = roots[0];
                            for (var depth = 0; depth < ReportedFrames && frame.ValueKind == JsonValueKind.Object; depth++)
                            {
                                var binary = Text(frame, "binaryName");
                                var offset = frame.TryGetProperty("offsetIntoBinaryTextSegment", out var o) && o.TryGetInt64(out var value)
                                    ? $"+0x{value:x}"
                                    : "";
                                var name = string.IsNullOrEmpty(binary) ? "?" : binary + offset;
                                if (!string.IsNullOrEmpty(binary))
                                    topFrame ??= binary;
                                detail.Append("  at ").AppendLine(name);

                                frame = frame.TryGetProperty("subFrames", out var sub) && sub.ValueKind == JsonValueKind.Array && sub.GetArrayLength() > 0
                                    ? sub[0]
                                    : default;
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A tree this does not understand: the fault alone still says something.
            }

            var summary = topFrame != null ? $"{fault} in {topFrame}" : fault;
            return new PendingCrash(summary, detail.ToString().TrimEnd(), version, null, when, Native: true);
        }

        private static readonly Dictionary<int, string> Signals = new()
        {
            [4] = "SIGILL", [5] = "SIGTRAP", [6] = "SIGABRT", [8] = "SIGFPE", [9] = "SIGKILL", [10] = "SIGBUS", [11] = "SIGSEGV",
        };

        private static readonly Dictionary<int, string> MachExceptions = new()
        {
            [1] = "EXC_BAD_ACCESS", [2] = "EXC_BAD_INSTRUCTION", [3] = "EXC_ARITHMETIC", [6] = "EXC_BREAKPOINT", [10] = "EXC_CRASH", [11] = "EXC_RESOURCE", [12] = "EXC_GUARD",
        };

        // Where the kernel enters a signal handler: _sigtramp on macOS,
        // __restore_rt on glibc.
        private static readonly HashSet<string> SignalTrampolines = new(StringComparer.Ordinal)
        {
            "_sigtramp", "__restore_rt", "__kernel_rt_sigreturn",
        };

        // How many of the crashed thread's frames make it into the details -
        // the top of the stack is what says where; the rest is in the log.
        private const int ReportedFrames = 30;

        // A .NET crash report (createdump's JSON) as a summary and the
        // crashed thread's frames, one per line. Anything that is not the
        // shape expected is reported as it is, so a report from a runtime
        // that writes it differently is still a report.
        public static PendingCrash DescribeCrashReport(string content, DateTimeOffset when)
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("payload", out var payload) &&
                    payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("threads", out var threads) &&
                    threads.ValueKind == JsonValueKind.Array)
                {
                    foreach (var thread in threads.EnumerateArray())
                    {
                        if (thread.ValueKind != JsonValueKind.Object || Text(thread, "crashed") != "true")
                            continue;

                        var frames = new StringBuilder();
                        string? topFrame = null;
                        if (thread.TryGetProperty("stack_frames", out var stack) && stack.ValueKind == JsonValueKind.Array)
                        {
                            // A native fault's thread starts with .NET's own
                            // signal handler writing this report, down to the
                            // signal trampoline; the crash is what comes after.
                            var all = stack.EnumerateArray().ToList();
                            var trampoline = all.FindIndex(frame => Text(frame, "unmanaged_name") is { } name && SignalTrampolines.Contains(name));
                            foreach (var frame in all.Skip(trampoline + 1).Take(ReportedFrames))
                            {
                                var name = FrameName(frame);
                                topFrame ??= name;
                                frames.Append("  at ").AppendLine(name);
                            }
                        }

                        var exceptionType = Text(thread, "managed_exception_type");
                        var summary = !string.IsNullOrEmpty(exceptionType)
                            ? exceptionType
                            : topFrame != null ? $"Native crash in {topFrame}" : "Native crash";
                        return new PendingCrash(summary, frames.ToString().TrimEnd(), null, null, when, Native: true);
                    }
                }
            }
            catch (JsonException)
            {
                // Not JSON at all - reported raw below.
            }

            return new PendingCrash("Native crash", content, null, null, when, Native: true);
        }

        private static string FrameName(JsonElement frame)
        {
            if (frame.ValueKind != JsonValueKind.Object)
                return "?";

            var module = Text(frame, "filename");
            var method = Text(frame, "method_name") is { Length: > 0 } managed ? managed : Text(frame, "unmanaged_name");
            if (!string.IsNullOrEmpty(module))
                module = Path.GetFileName(module);

            return (string.IsNullOrEmpty(module), string.IsNullOrEmpty(method)) switch
            {
                (false, false) => $"{module}!{method}",
                (true, false) => method!,
                (false, true) => module!,
                _ => Text(frame, "native_address") ?? "?",
            };
        }

        private static string? Text(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()
                : null;

        // A crash Android recorded in its exit history (MainActivity's
        // CollectCrashExitReasons), which says little more than why. For the
        // log and the GitHub banner: Sentry's Android SDK has its own handler
        // for the same crash, and reports it with the right release.
        public static PendingCrash? DescribeAndroidExitReasons(IReadOnlyList<string> reasons, DateTimeOffset when) =>
            reasons.Count == 0
                ? null
                : new PendingCrash("Crash recorded by Android", string.Join("\n", reasons), null, null, when, Native: true, ReachedSentry: true);

        [SupportedOSPlatform("windows")]
        private static PendingCrash? ScanWindowsEventLog(ILogger logger)
        {
            // First run ever (no marker yet): only look back 24h rather than
            // the whole Application log's history, since anything older is
            // very unlikely to be the crash that just preceded this launch.
            var since = ReadWindowsMarker() ?? DateTime.UtcNow.AddHours(-24);
            var now = DateTime.UtcNow;
            var newest = ReadWindowsEvents(logger, since, processId: null);
            WriteWindowsMarker(now);
            return newest;
        }

        // Windows writes the event from a helper process, a moment after the
        // crash.
        [SupportedOSPlatform("windows")]
        private static PendingCrash? TakeWindowsEvent(ILogger logger, int processId, DateTimeOffset startedAt, TimeSpan wait)
        {
            var crash = Await(() => ReadWindowsEvents(logger, startedAt.UtcDateTime, processId), wait);
            WriteWindowsMarker(DateTime.UtcNow + LateReport);
            return crash;
        }

        // Which process an Application Error (1000) event is about. A .NET
        // Runtime event does not say, and neither does one in a language whose
        // label differs: null, which any process matches.
        public static int? WindowsEventProcessId(string description)
        {
            const string label = "Faulting process id:";
            var line = description
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith(label, StringComparison.OrdinalIgnoreCase));
            if (line == null)
                return null;

            var value = line[label.Length..].Trim();
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                value = value[2..];
            return int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ? id : null;
        }

        [SupportedOSPlatform("windows")]
        private static PendingCrash? ReadWindowsEvents(ILogger logger, DateTime since, int? processId)
        {
            PendingCrash? newest = null;

            // The exe name as it appears in the event's formatted description
            // ("Faulting application name: Flower.Desktop.exe", "Application:
            // Flower.Desktop.exe ...") - there's no reliable structured field
            // to match our process against instead, since ID 1000 is often
            // logged by a separate WerFault.exe helper process.
            var exeName = Path.GetFileName(Environment.ProcessPath);

            try
            {
                var sinceUtc = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                var query = new EventLogQuery("Application", PathType.LogName,
                    $"*[System[(Provider[@Name='{WindowsEventSources}'] or Provider[@Name='{DotNetRuntimeEventSource}']) and TimeCreated[@SystemTime>='{sinceUtc}']]]");

                using var reader = new EventLogReader(query);
                for (var record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
                {
                    using (record)
                    {
                        string? description;
                        try
                        {
                            description = record.FormatDescription();
                        }
                        catch
                        {
                            // Provider manifest not resolvable on this machine - skip, not worth failing the whole scan over one entry.
                            continue;
                        }

                        if (string.IsNullOrEmpty(exeName) || description == null ||
                            !description.Contains(exeName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (processId is { } wanted && WindowsEventProcessId(description) is { } named && named != wanted)
                            continue;

                        logger.LogCritical("Crash found in Windows Event Log ({Provider}, ID {Id}, {Time}): {Description}",
                            record.ProviderName, record.Id, record.TimeCreated, description);
                        var when = record.TimeCreated is { } created ? new DateTimeOffset(created) : DateTimeOffset.Now;
                        if (newest == null || when > newest.When)
                            newest = DescribeWindowsEvent(description, when);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to scan Windows Event Log for crash records");
            }

            return newest;
        }

        // An Application Error (1000) names the faulting module; a .NET
        // Runtime (1026) entry carries the exception. Either line makes a
        // better title than the event's first, which only names the app.
        public static PendingCrash DescribeWindowsEvent(string description, DateTimeOffset when)
        {
            var lines = description.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var exception = lines.FirstOrDefault(line => line.StartsWith("Exception Info:", StringComparison.OrdinalIgnoreCase));
            var module = lines.FirstOrDefault(line => line.StartsWith("Faulting module name:", StringComparison.OrdinalIgnoreCase));
            var summary = exception != null
                ? exception["Exception Info:".Length..].Trim()
                : module != null
                    ? $"Native crash in {module["Faulting module name:".Length..].Split(',')[0].Trim()}"
                    : "Native crash";
            return new PendingCrash(summary, description, null, null, when, Native: true);
        }

        [SupportedOSPlatform("windows")]
        private static DateTime? ReadWindowsMarker() => ReadMarker(WindowsMarkerPath);

        private static DateTime? ReadMarker(string path)
        {
            try
            {
                if (File.Exists(path) &&
                    DateTime.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
                    return since;
            }
            catch
            {
                // Best effort - fall through to the 24h default lookback in the caller.
            }
            return null;
        }

        [SupportedOSPlatform("windows")]
        private static void WriteWindowsMarker(DateTime timestamp) => WriteMarker(WindowsMarkerPath, timestamp);

        private static void WriteMarker(string path, DateTime timestamp)
        {
            try
            {
                Directory.CreateDirectory(AppLogging.LogsDirectory);
                File.WriteAllText(path, timestamp.ToString("o", CultureInfo.InvariantCulture));
            }
            catch
            {
                // Best effort - if this fails we just rescan the same window next time.
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Best effort - e.g. permissions; not worth failing startup over a leftover crash-report file.
            }
        }
    }
}
