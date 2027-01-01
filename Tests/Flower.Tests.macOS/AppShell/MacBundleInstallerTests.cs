using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Flower.Services;

using Xunit;

namespace Flower.Tests.macOS.AppShell;

// The Mac replacing its own bundle: real dmgs, real signatures, and a process
// standing in for the running Flower.
[SupportedOSPlatform("macos")]
public sealed class MacBundleInstallerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flower-bundle-test-").FullName;
    private readonly Process _running = Process.Start("/bin/sleep", "60");

    private string Bundle => Path.Combine(_folder, "Applications", "Flower.app");
    private string Log => Path.Combine(_folder, "update.txt");

    public void Dispose()
    {
        if (!_running.HasExited)
            _running.Kill();
        _running.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private MacBundleInstaller Installer() => new(Bundle, Log, _running.Id, reopen: false);

    private static void Run(string tool, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors);
    }

    private static void MakeApp(string app, string version, string id = "test.flower")
    {
        Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>CFBundleIdentifier</key><string>{id}</string>
              <key>CFBundleExecutable</key><string>Flower</string>
              <key>CFBundlePackageType</key><string>APPL</string>
              <key>CFBundleShortVersionString</key><string>{version}</string>
            </dict></plist>
            """);
        File.Copy("/usr/bin/true", Path.Combine(app, "Contents", "MacOS", "Flower"));
        Run("/usr/bin/codesign", "--force", "--sign", "-", app);
    }

    private string MakeDmg(Action<string> fill)
    {
        var stage = Directory.CreateDirectory(Path.Combine(_folder, "stage")).FullName;
        fill(stage);
        var dmg = Path.Combine(_folder, "Flower.dmg");
        Run("/usr/bin/hdiutil", "create", "-volname", "Flower", "-srcfolder", stage, "-fs", "HFS+", "-format", "UDZO", dmg);
        return dmg;
    }

    private string Work() => Directory.CreateDirectory(Path.Combine(_folder, "work")).FullName;

    private string InstalledPlist() => File.ReadAllText(Path.Combine(Bundle, "Contents", "Info.plist"));

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
            await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True(done());
    }

    [Fact]
    public async Task The_new_bundle_takes_the_old_ones_place_once_flower_has_exited()
    {
        MakeApp(Bundle, "1.0.0");
        var dmg = MakeDmg(stage => MakeApp(Path.Combine(stage, "Flower.app"), "1.1.0"));
        var work = Work();

        await Installer().InstallOnExitAsync(dmg, work, TestContext.Current.CancellationToken);
        Assert.Contains("1.0.0", InstalledPlist());

        _running.Kill();
        _running.WaitForExit();

        await UntilAsync(() => !Directory.Exists(work));
        Assert.Contains("1.1.0", InstalledPlist());
        // Nothing of the old bundle or the staged one left beside it.
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(Bundle)!));
    }

    [Fact]
    public async Task Another_app_in_the_dmg_is_refused_and_nothing_is_left_behind()
    {
        MakeApp(Bundle, "1.0.0");
        var dmg = MakeDmg(stage => MakeApp(Path.Combine(stage, "Flower.app"), "1.1.0", id: "test.other"));

        await Assert.ThrowsAsync<UpdateFailedException>(
            () => Installer().InstallOnExitAsync(dmg, Work(), TestContext.Current.CancellationToken));

        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(Bundle)!));
    }

    [Fact]
    public async Task A_bundle_that_does_not_match_its_seal_is_refused()
    {
        MakeApp(Bundle, "1.0.0");
        var dmg = MakeDmg(stage =>
        {
            var app = Path.Combine(stage, "Flower.app");
            MakeApp(app, "1.1.0");
            File.AppendAllText(Path.Combine(app, "Contents", "Info.plist"), "<!-- changed -->");
        });

        await Assert.ThrowsAsync<UpdateFailedException>(
            () => Installer().InstallOnExitAsync(dmg, Work(), TestContext.Current.CancellationToken));
        Assert.Contains("1.0.0", InstalledPlist());
    }

    [Fact]
    public void A_folder_it_may_not_write_to_is_said_before_anything_is_downloaded()
    {
        MakeApp(Bundle, "1.0.0");
        var parent = Path.GetDirectoryName(Bundle)!;
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Throws<UpdateFailedException>(Installer().ThrowIfNotReplaceable);
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void A_copy_macos_runs_from_a_hidden_place_is_told_to_move_first() =>
        Assert.Throws<UpdateFailedException>(new MacBundleInstaller(
            "/private/var/folders/x/T/AppTranslocation/ABC/d/Flower.app", Log).ThrowIfNotReplaceable);
}
