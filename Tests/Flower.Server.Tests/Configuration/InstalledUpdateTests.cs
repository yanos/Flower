using Flower.Server.Services;

namespace Flower.Server.Tests.Configuration;

// Which build a start of the server runs once one was installed from the app,
// and that one which cannot start never keeps the server down.
public sealed class InstalledUpdateTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("flower-installed-update-").FullName;

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private InstalledUpdate Image(string version) => new(_data, version, "/app");

    // The installed build, as it runs.
    private InstalledUpdate Installed(string version) => new(_data, version, Image("0").FolderFor(version));

    private void Install(string version)
    {
        var image = Image("0.1.0");
        Directory.CreateDirectory(image.FolderFor(version));
        File.WriteAllText(Path.Combine(image.FolderFor(version), InstalledUpdate.ServerDllName), "");
        image.Commit(version);
    }

    private static string? Run(InstalledUpdate build) => build.DllToRun(_ => { });

    [Fact]
    public void Nothing_installed_runs_what_was_started() =>
        Assert.Null(Run(Image("1.0.0")));

    [Fact]
    public void A_newer_build_installed_takes_over()
    {
        Install("1.1.0");
        Assert.Equal(Path.Combine(_data, "updates", "1.1.0", InstalledUpdate.ServerDllName), Run(Image("1.0.0")));
    }

    [Fact]
    public void The_installed_build_itself_goes_nowhere()
    {
        Install("1.1.0");
        Assert.Null(Run(Installed("1.1.0")));
    }

    [Theory]
    [InlineData("1.1.0")]
    [InlineData("1.2.0")]
    public void An_image_that_has_caught_up_puts_the_installed_build_away(string image)
    {
        Install("1.1.0");

        Assert.Null(Run(Image(image)));
        Assert.False(Directory.Exists(Image(image).FolderFor("1.1.0")));
        // For good: an older image started later does not find it again.
        Assert.Null(Run(Image("1.0.0")));
    }

    [Fact]
    public void A_build_that_cannot_start_is_dropped_and_said()
    {
        Install("1.1.0");
        for (var i = 0; i < InstalledUpdate.MaxAttempts; i++)
            Assert.NotNull(Run(Image("1.0.0")));

        Assert.Null(Run(Image("1.0.0")));
        Assert.Equal("1.1.0", Image("1.0.0").FailedVersion);
        Assert.Null(Run(Image("1.0.0")));
    }

    [Fact]
    public void Dropping_one_that_never_worked_brings_the_database_back()
    {
        Install("1.1.0");
        File.WriteAllText(Image("1.0.0").DatabaseBackup, "before");
        File.WriteAllText(Path.Combine(_data, "flower.db"), "changed");
        File.WriteAllText(Path.Combine(_data, "flower.db-wal"), "changed too");

        for (var i = 0; i <= InstalledUpdate.MaxAttempts; i++)
            Run(Image("1.0.0"));

        Assert.Equal("before", File.ReadAllText(Path.Combine(_data, "flower.db")));
        Assert.False(File.Exists(Path.Combine(_data, "flower.db-wal")));
        Assert.Equal("changed", File.ReadAllText(Path.Combine(_data, "flower-failed-update.db")));
    }

    [Fact]
    public void One_that_has_worked_survives_quick_restarts_and_never_loses_the_database()
    {
        Install("1.1.0");
        File.WriteAllText(Image("1.0.0").DatabaseBackup, "before");
        File.WriteAllText(Path.Combine(_data, "flower.db"), "months of plays");
        Installed("1.1.0").Confirm();

        for (var i = 0; i < InstalledUpdate.MaxAttemptsOnceConfirmed; i++)
            Assert.NotNull(Run(Image("1.0.0")));
        Assert.Null(Run(Image("1.0.0")));

        Assert.Equal("months of plays", File.ReadAllText(Path.Combine(_data, "flower.db")));
    }

    [Fact]
    public void Running_for_a_while_clears_the_attempts_and_older_builds()
    {
        Install("1.1.0");
        Install("1.2.0");
        Run(Image("1.0.0"));
        Run(Image("1.0.0"));

        Installed("1.2.0").Confirm();

        Assert.False(Directory.Exists(Image("1.0.0").FolderFor("1.1.0")));
        for (var i = 0; i < InstalledUpdate.MaxAttempts; i++)
            Assert.NotNull(Run(Image("1.0.0")));
    }

    [Fact]
    public void A_record_that_cannot_be_read_runs_what_was_started()
    {
        Install("1.1.0");
        File.WriteAllText(Path.Combine(_data, "updates", "installed.json"), "{");
        Assert.Null(Run(Image("1.0.0")));
    }
}
