using System;
using System.Threading;
using System.Threading.Tasks;

using Flower.Persistence;
using Flower.Services;
using Flower.ViewModels;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.ViewModels;

// When a desktop installed from a release looks for a newer one, and what it
// says - AppUpdatesViewModel. Where the update comes from is the head's
// (Velopack, or GitHub for the dmg); this holds the shared half: once a day
// across launches, never with the setting off, a failure tried again rather
// than counted as a check, betas only when asked for, and an update found
// offered rather than installed.
public class AppUpdatesTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeUpdate(string version) : AppUpdate(version)
    {
        public int Installs { get; private set; }
        public Exception? Failure { get; set; }

        public override Task InstallAsync(IProgress<double>? progress, CancellationToken ct = default)
        {
            Installs++;
            return Failure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
        }
    }

    private sealed class FakeUpdater : IAppUpdater
    {
        public AppUpdate? Next { get; set; }
        public Exception? Failure { get; set; }
        public int Checks { get; private set; }
        public UpdateChannel? LastChannel { get; private set; }

        public Task<AppUpdate?> FindAsync(UpdateChannel channel, CancellationToken ct = default)
        {
            Checks++;
            LastChannel = channel;
            return Failure is { } failure ? Task.FromException<AppUpdate?>(failure) : Task.FromResult(Next);
        }
    }

    private static AppUpdatesViewModel Updates(FakeUpdater updater, AppSettings settings) =>
        new(updater, settings, () => Task.CompletedTask, NullLogger<AppUpdatesViewModel>.Instance, new FixedClock());

    private static Task InstallAsync(AppUpdatesViewModel updates) =>
        ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)updates.InstallCommand).ExecuteAsync(null);

    [Fact]
    public async Task A_first_launch_checks_and_remembers_when()
    {
        var updater = new FakeUpdater();
        var settings = new AppSettings();

        await Updates(updater, settings).CheckIfDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, updater.Checks);
        Assert.Equal(Now, settings.LastUpdateCheck);
    }

    [Fact]
    public async Task A_check_within_the_day_is_not_repeated_even_across_a_relaunch()
    {
        var updater = new FakeUpdater();
        var settings = new AppSettings { LastUpdateCheck = Now.AddHours(-23) };

        await Updates(updater, settings).CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, updater.Checks);

        settings.LastUpdateCheck = Now.AddHours(-24);
        await Updates(updater, settings).CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    public async Task Turned_off_it_never_checks_on_its_own_but_still_checks_when_asked()
    {
        var updater = new FakeUpdater();
        var updates = Updates(updater, new AppSettings { CheckForUpdatesAutomatically = false });

        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, updater.Checks);

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)updates.CheckNowCommand).ExecuteAsync(null);
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    public async Task A_failed_check_is_tried_again_at_the_next_poll_rather_than_tomorrow()
    {
        var updater = new FakeUpdater { Failure = new System.Net.Http.HttpRequestException("offline") };
        var settings = new AppSettings { LastUpdateCheck = Now.AddDays(-2) };
        var updates = Updates(updater, settings);

        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Now.AddDays(-2), settings.LastUpdateCheck);
        Assert.True(updates.IsDue);
        Assert.Null(updates.Available);
    }

    [Fact]
    public async Task Only_a_check_asked_for_says_why_it_failed()
    {
        var updater = new FakeUpdater { Failure = new System.Net.Http.HttpRequestException("offline") };
        var updates = Updates(updater, new AppSettings());

        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Couldn't check", updates.Status);

        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)updates.CheckNowCommand).ExecuteAsync(null);
        Assert.Contains("internet connection", updates.Status);
    }

    [Fact]
    public async Task An_update_found_is_offered_not_installed_and_nothing_looks_again()
    {
        var update = new FakeUpdate("0.5.0");
        var updater = new FakeUpdater { Next = update };
        var settings = new AppSettings();
        var updates = Updates(updater, settings);

        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        Assert.Same(update, updates.Available);
        Assert.True(updates.ShowsBanner);
        Assert.Equal(0, update.Installs);

        settings.LastUpdateCheck = Now.AddDays(-2);
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)updates.CheckNowCommand).ExecuteAsync(null);
        Assert.Equal(1, updater.Checks);

        await InstallAsync(updates);
        Assert.Equal(1, update.Installs);
    }

    [Fact]
    public async Task Dismissing_the_banner_leaves_the_update_on_offer_in_settings()
    {
        var updates = Updates(new FakeUpdater { Next = new FakeUpdate("0.5.0") }, new AppSettings());
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        updates.DismissCommand.Execute(null);

        Assert.False(updates.ShowsBanner);
        Assert.NotNull(updates.Available);
    }

    [Fact]
    public async Task Releases_only_until_betas_are_asked_for()
    {
        var updater = new FakeUpdater();
        var settings = new AppSettings();

        await Updates(updater, settings).CheckIfDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(UpdateChannel.Stable, updater.LastChannel);
    }

    [Fact]
    public async Task Asking_for_betas_looks_for_one_there_and_then_and_every_check_after()
    {
        var updater = new FakeUpdater();
        var settings = new AppSettings { LastUpdateCheck = Now.AddHours(-1) };
        var updates = Updates(updater, settings);

        // The switch starts its check without waiting on it; the fake answers
        // at once, so it is over by the next line.
        updates.Channel = UpdateChannel.Beta;

        Assert.Equal(UpdateChannel.Beta, settings.UpdateChannel);
        Assert.Equal(1, updater.Checks);
        Assert.Equal(UpdateChannel.Beta, updater.LastChannel);

        settings.LastUpdateCheck = Now.AddDays(-2);
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, updater.Checks);
        Assert.Equal(UpdateChannel.Beta, updater.LastChannel);
    }

    [Fact]
    public void Turning_betas_off_looks_again_for_releases_only()
    {
        var updater = new FakeUpdater();
        var settings = new AppSettings { UpdateChannel = UpdateChannel.Beta, LastUpdateCheck = Now.AddHours(-1) };
        var updates = Updates(updater, settings);

        updates.Channel = UpdateChannel.Stable;

        Assert.Equal(UpdateChannel.Stable, settings.UpdateChannel);
        Assert.Equal(UpdateChannel.Stable, updater.LastChannel);
    }

    [Fact]
    public async Task A_failed_install_says_why_and_can_be_tried_again()
    {
        var update = new FakeUpdate("0.5.0") { Failure = new UpdateFailedException("the disk is full") };
        var updates = Updates(new FakeUpdater { Next = update }, new AppSettings());
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        await InstallAsync(updates);

        Assert.Contains("the disk is full", updates.BannerText);
        Assert.False(updates.IsInstalling);
        Assert.True(updates.InstallCommand.CanExecute(null));

        update.Failure = null;
        await InstallAsync(updates);
        Assert.Equal(2, update.Installs);
        Assert.True(updates.IsInstalling);
    }

    [Fact]
    public async Task Changing_the_channel_drops_an_update_the_old_one_offered()
    {
        var updater = new FakeUpdater { Next = new FakeUpdate("0.6.0-beta.1") };
        var settings = new AppSettings { UpdateChannel = UpdateChannel.Beta };
        var updates = Updates(updater, settings);
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        updater.Next = null;
        updates.Channel = UpdateChannel.Stable;

        Assert.Null(updates.Available);
        Assert.Equal(UpdateChannel.Stable, updater.LastChannel);
    }

    [Fact]
    public async Task The_dev_channel_looks_hourly_and_moves_on_to_the_newer_build()
    {
        var updater = new FakeUpdater { Next = new FakeUpdate("0.6.0-alpha.0.1") };
        var settings = new AppSettings { UpdateChannel = UpdateChannel.Dev, LastUpdateCheck = Now.AddMinutes(-59) };
        var updates = Updates(updater, settings);

        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, updater.Checks);

        settings.LastUpdateCheck = Now.AddHours(-1);
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal("0.6.0-alpha.0.1", updates.Available?.Version);

        settings.LastUpdateCheck = Now.AddHours(-1);
        updater.Next = new FakeUpdate("0.6.0-alpha.0.2");
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal("0.6.0-alpha.0.2", updates.Available?.Version);
    }

    [Fact]
    public async Task Installing_a_dev_build_takes_the_newest_there_is_by_then()
    {
        var found = new FakeUpdate("0.6.0-alpha.0.1");
        var updater = new FakeUpdater { Next = found };
        var updates = Updates(updater, new AppSettings { UpdateChannel = UpdateChannel.Dev });
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        var newer = new FakeUpdate("0.6.0-alpha.0.2");
        updater.Next = newer;
        await InstallAsync(updates);

        Assert.Equal(0, found.Installs);
        Assert.Equal(1, newer.Installs);
    }

    [Fact]
    public async Task A_dev_build_already_found_still_installs_when_looking_again_fails()
    {
        var found = new FakeUpdate("0.6.0-alpha.0.1");
        var updater = new FakeUpdater { Next = found };
        var updates = Updates(updater, new AppSettings { UpdateChannel = UpdateChannel.Dev });
        await updates.CheckIfDueAsync(TestContext.Current.CancellationToken);

        updater.Failure = new System.Net.Http.HttpRequestException("rate limited");
        await InstallAsync(updates);

        Assert.Equal(1, found.Installs);
    }
}
