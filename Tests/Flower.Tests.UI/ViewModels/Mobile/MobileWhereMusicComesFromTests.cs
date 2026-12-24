using System;
using System.Collections.Generic;
using System.Threading;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using Flower.Models;
using Flower.Persistence;
using Flower.Tests.TestSupport;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.ViewModels.Mobile;

// What the phone's screens say about where its music comes from: with none
// yet, and with a server that has stopped answering.
[Collection("PlatformDataDirectory")]
public class MobileWhereMusicComesFromTests : PinnedDataDirectory
{
    private readonly ManualClock _clock = new();

    private MainViewModelHarness.MobileParts Build(bool paired, params Track[] tracks)
    {
        var settings = new AppSettings();
        if (paired)
        {
            settings.PairedServerFingerprint = "fp-attic";
            settings.PairedServerAlias = "Attic";
            settings.PairedServerTrustConfirmed = true;
        }
        var parts = MainViewModelHarness.BuildParts(new Library([.. tracks]), new MainPlaylist(new List<Track>()), settings);
        MainViewModelHarness.UseSuiteTabs(parts);
        var mobile = new MobileMainViewModel(parts.Main, parts.PlaylistControl, parts.CurrentlyPlaying,
            NullLogger<MobileMainViewModel>.Instance, clock: _clock);
        Dispatcher.UIThread.RunJobs();
        return new MainViewModelHarness.MobileParts(mobile, parts);
    }

    [AvaloniaTheory]
    [InlineData(MobileTab.Home)]
    [InlineData(MobileTab.Songs)]
    [InlineData(MobileTab.Albums)]
    public void A_phone_with_no_songs_and_no_server_offers_both_ways_to_get_music(MobileTab tab)
    {
        using var scope = Build(paired: false);
        scope.Mobile.SelectTabCommand.Execute(tab.ToString());

        UiWait.Settle(() => scope.Mobile.ShowsWaysToAddMusic, "never offered a way to add music");
        Assert.False(scope.Mobile.ShowsEmptyMessage);
    }

    [AvaloniaFact]
    public void An_empty_paired_phone_says_its_server_does_not_answer_instead()
    {
        using var scope = Build(paired: true);
        scope.Mobile.SelectTabCommand.Execute(nameof(MobileTab.Songs));

        UiWait.Settle(() => scope.Mobile.ShowsEmptyMessage, "never said why it is empty");
        Assert.False(scope.Mobile.ShowsWaysToAddMusic);
        Assert.Contains("Attic", scope.Mobile.EmptyStateMessage);
    }

    [AvaloniaFact]
    public void A_library_with_songs_and_no_playlists_says_how_to_make_one()
    {
        using var scope = Build(paired: false, new Track { Title = "Kept", Path = "/kept.mp3" });
        scope.Mobile.SelectTabCommand.Execute(nameof(MobileTab.Playlists));

        UiWait.Settle(() => scope.Mobile.ShowsEmptyMessage, "never said why it is empty");
        Assert.Equal("No playlists yet", scope.Mobile.EmptyStateTitle);
        Assert.Contains("New", scope.Mobile.EmptyStateMessage);
    }

    [AvaloniaFact]
    public void A_server_gets_a_moment_to_answer_before_the_screens_say_it_does_not()
    {
        using var scope = Build(paired: true, new Track { Title = "Kept", Path = "/kept.mp3" });
        Assert.False(scope.Mobile.ShowsServerUnreachable);

        _clock.Fire();
        Dispatcher.UIThread.RunJobs();

        Assert.True(scope.Mobile.ShowsServerUnreachable);
        Assert.Equal("Can't reach Attic", scope.Mobile.ServerUnreachableTitle);

        scope.Mobile.Pairing.UnpairServerCommand.Execute(null);
        scope.Mobile.Pairing.ConfirmUnpairServerCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(scope.Mobile.ShowsServerUnreachable);
    }

    [AvaloniaFact]
    public void A_phone_with_no_server_never_says_one_is_away()
    {
        using var scope = Build(paired: false, new Track { Title = "Kept", Path = "/kept.mp3" });

        _clock.Fire();
        Dispatcher.UIThread.RunJobs();

        Assert.False(scope.Mobile.ShowsServerUnreachable);
    }

    // Runs its timers when told to.
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state));
            _timers.Add(timer);
            return timer;
        }

        public void Fire()
        {
            foreach (var timer in _timers.ToArray())
                timer.Fire();
        }

        private sealed class ManualTimer(Action callback) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                if (!_disposed)
                    callback();
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;
            public void Dispose() => _disposed = true;

            public System.Threading.Tasks.ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }
}
