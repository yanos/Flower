using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;

using Flower.Models;
using Flower.Persistence;
using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.ViewModels;

namespace Flower.Tests.ViewModels;

public class ReplaceFilesViewModelTests
{
    // Files by name, and what was asked to be replaced with which.
    private sealed class Service() : SongReplacementService(
        new Library([]), new AppSettings(), null!, null!, new FakeAudioProbe(),
        null!, NullLogger<SongReplacementService>.Instance, NullLogger<Flower.Importer.Importer>.Instance)
    {
        public Dictionary<string, ReplacementFile> Files { get; } = [];
        public List<(string Title, string File, bool KeepTags)> Replaced { get; } = [];
        public HashSet<string> Fails { get; } = [];
        public List<string> Added { get; } = [];
        public List<string> Removed { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public CancellationToken LastToken { get; private set; }

        public override Task<ReplacementFile?> ReadAsync(string path, string name) =>
            Task.FromResult(Files.GetValueOrDefault(name));

        public override async Task<string?> ReplaceAsync(
            Track track, ReplacementFile file, bool keepTags, Action<double>? progress = null, CancellationToken ct = default)
        {
            LastToken = ct;
            if (Gate is { } gate)
                await gate.Task.WaitAsync(ct);
            if (Fails.Contains(track.Title!))
                return "No.";
            Replaced.Add((track.Title!, file.Name, keepTags));
            return null;
        }

        public override Task<string?> AddAsync(
            IReadOnlyList<Track> album, ReplacementFile file, bool matchAlbum, Action<double>? progress = null, CancellationToken ct = default)
        {
            if (Fails.Contains(file.Name))
                return Task.FromResult<string?>("No.");
            Added.Add(file.Name);
            return Task.FromResult<string?>(null);
        }

        public override Task<string?> RemoveAsync(Track track)
        {
            Removed.Add(track.Title!);
            return Task.FromResult<string?>(null);
        }

        public void Add(string name, string title, uint number, int seconds, int? plays = null, int bitrate = 320)
        {
            var tags = new Track { Title = title, TrackNumber = number, Duration = TimeSpan.FromSeconds(seconds) };
            Files[name] = new ReplacementFile("/picked/" + name, name, tags, new AudioQuality("MP3", false, 0, 44100, bitrate),
                TimeSpan.FromSeconds(plays ?? seconds));
        }
    }

    private static Track Song(string title, uint number, int seconds) => new()
    {
        Title = title, TrackNumber = number, Album = "Album", Duration = TimeSpan.FromSeconds(seconds),
        Path = $"/music/{title}.mp3", Bitrate = 192,
    };

    private static List<Track> Album => [Song("One", 1, 100), Song("Two", 2, 200), Song("Three", 3, 300)];

    private static Task PickAsync(ReplaceFilesViewModel viewModel, params string[] names) =>
        viewModel.AddFilesAsync(names.Select(n => PickedFile.At("/picked/" + n, n)).ToList());

    private static ReplaceFilesViewModel For(Service service, List<Track> tracks) => new(service, tracks, NullLogger.Instance);

    [Fact]
    public async Task An_albums_files_are_matched_and_only_the_songs_that_have_one_are_replaced()
    {
        var service = new Service();
        service.Add("2.mp3", "Two", 2, 200);
        service.Add("1.mp3", "One", 1, 100);
        var viewModel = For(service, Album);
        var finished = false;
        viewModel.Finished += (_, _) => finished = true;
        Assert.False(viewModel.CanReplace);

        await PickAsync(viewModel, "2.mp3", "1.mp3");
        await viewModel.ReplaceCommand.ExecuteAsync(null);

        Assert.Equal([("One", "1.mp3", true), ("Two", "2.mp3", true)], service.Replaced);
        Assert.True(finished);
    }

    [Fact]
    public async Task A_file_set_on_one_song_leaves_the_song_that_had_it()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100);
        var viewModel = For(service, Album);
        await PickAsync(viewModel, "1.mp3");

        viewModel.Rows[2].Choice = viewModel.Rows[0].Choice;

        Assert.False(viewModel.Rows[0].IsReplacing);
        Assert.Equal("1.mp3", viewModel.Rows[2].File!.Name);
    }

    [Fact]
    public async Task Files_added_later_leave_a_pair_made_by_hand_alone()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100);
        service.Add("other.mp3", "One", 1, 100);
        var viewModel = For(service, Album);
        await PickAsync(viewModel, "1.mp3");

        await PickAsync(viewModel, "other.mp3");

        Assert.Equal("1.mp3", viewModel.Rows[0].File!.Name);
        Assert.Equal("other.mp3", Assert.Single(viewModel.Extras).File.Name);
    }

    [Fact]
    public async Task A_single_song_takes_the_file_chosen_last()
    {
        var service = new Service();
        service.Add("a.mp3", "Whatever", 9, 100);
        service.Add("b.mp3", "Whatever", 9, 100);
        var viewModel = For(service, [Song("One", 1, 100)]);
        await PickAsync(viewModel, "a.mp3");

        await PickAsync(viewModel, "b.mp3");

        Assert.Equal("b.mp3", viewModel.Rows[0].File!.Name);
    }

    [Fact]
    public async Task A_worse_shorter_or_damaged_file_is_said_to_be_one_and_can_still_be_chosen()
    {
        var service = new Service();
        service.Add("bad.mp3", "One", 1, 60, plays: 20, bitrate: 96);
        var viewModel = For(service, [Song("One", 1, 100)]);

        await PickAsync(viewModel, "bad.mp3");

        var warning = viewModel.Rows[0].Warning!;
        Assert.Contains("damaged", warning);
        Assert.Contains("shorter", warning);
        Assert.Contains("lower quality", warning);
        Assert.True(viewModel.CanReplace);
    }

    [Fact]
    public async Task A_song_that_could_not_be_replaced_says_so_and_is_the_only_one_tried_again()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100);
        service.Add("2.mp3", "Two", 2, 200);
        service.Fails.Add("One");
        var viewModel = For(service, Album);
        var finished = false;
        viewModel.Finished += (_, _) => finished = true;
        await PickAsync(viewModel, "1.mp3", "2.mp3");

        await viewModel.ReplaceCommand.ExecuteAsync(null);

        Assert.Equal("No.", viewModel.Rows[0].Error);
        Assert.True(viewModel.Rows[1].IsDone);
        Assert.False(finished);

        service.Fails.Clear();
        await viewModel.ReplaceCommand.ExecuteAsync(null);
        Assert.Equal(["Two", "One"], service.Replaced.Select(r => r.Title));
        Assert.True(finished);
    }

    [Fact]
    public async Task A_file_chosen_again_is_not_listed_twice()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100);
        service.Add("x.mp3", "Other", 9, 50);
        var viewModel = For(service, Album);
        await PickAsync(viewModel, "1.mp3", "x.mp3");

        await PickAsync(viewModel, "1.mp3", "x.mp3");

        Assert.Equal(4, viewModel.Rows[0].Choices.Count);
        Assert.Equal("x.mp3", Assert.Single(viewModel.Extras).File.Name);
        Assert.Contains("2 files were already chosen", viewModel.Status);
    }

    [Fact]
    public async Task A_single_song_chosen_a_file_again_takes_it_again()
    {
        var service = new Service();
        service.Add("a.mp3", "One", 1, 100);
        service.Add("b.mp3", "One", 1, 100);
        var viewModel = For(service, [Song("One", 1, 100)]);
        await PickAsync(viewModel, "a.mp3");
        await PickAsync(viewModel, "b.mp3");

        await PickAsync(viewModel, "a.mp3");

        Assert.Equal("a.mp3", viewModel.Rows[0].File!.Name);
        Assert.Equal(3, viewModel.Rows[0].Choices.Count);
    }

    [Fact]
    public async Task The_files_warned_about_are_counted_until_another_is_chosen()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100, bitrate: 96);
        service.Add("2.mp3", "Two", 2, 200, bitrate: 96);
        service.Add("3.mp3", "Three", 3, 300);
        var viewModel = For(service, Album);

        await PickAsync(viewModel, "1.mp3", "2.mp3", "3.mp3");
        Assert.Equal("2 files have a warning.", viewModel.WarningSummary);

        viewModel.Rows[0].Choice = viewModel.Rows[0].Choices[0];
        Assert.Equal("1 file has a warning.", viewModel.WarningSummary);
    }

    [Fact]
    public async Task The_changes_that_failed_are_counted()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100);
        service.Add("2.mp3", "Two", 2, 200);
        service.Fails.Add("One");
        var viewModel = For(service, Album);
        await PickAsync(viewModel, "1.mp3", "2.mp3");
        Assert.Null(viewModel.ErrorSummary);

        await viewModel.ReplaceCommand.ExecuteAsync(null);

        Assert.Equal("1 change could not be made.", viewModel.ErrorSummary);
    }

    [Fact]
    public async Task The_files_are_read_with_the_view_covered_and_a_copy_that_fails_is_not_a_song()
    {
        var service = new Service();
        service.Add("1.mp3", "One", 1, 100);
        var viewModel = For(service, Album);
        var copying = new TaskCompletionSource<string?>();
        var picked = new[]
        {
            PickedFile.At("/picked/1.mp3", "1.mp3"),
            new PickedFile("content://2", "2.mp3", () => copying.Task),
        };

        var reading = viewModel.AddFilesAsync(picked);
        Assert.True(viewModel.IsReading);
        copying.SetException(new IOException("gone"));
        await reading;

        Assert.False(viewModel.IsReading);
        Assert.Contains("1 file isn't a song", viewModel.Status);
        Assert.True(viewModel.Rows[0].IsReplacing);
    }

    [Fact]
    public async Task A_file_that_is_not_a_song_is_said_to_be_one()
    {
        var viewModel = For(new Service(), Album);

        await PickAsync(viewModel, "cover.jpg");

        Assert.Contains("isn't a song", viewModel.Status);
        Assert.False(viewModel.CanReplace);
    }

    [Fact]
    public async Task Closing_part_way_stops_what_is_being_sent_and_clears_what_was_copied()
    {
        var service = new Service { Gate = new TaskCompletionSource() };
        service.Add("1.mp3", "One", 1, 100);
        var viewModel = For(service, [Song("One", 1, 100)]);
        await PickAsync(viewModel, "1.mp3");
        var temporary = viewModel.TemporaryFolder;
        var replacing = viewModel.ReplaceCommand.ExecuteAsync(null);

        viewModel.Close();
        await replacing;

        Assert.True(service.LastToken.IsCancellationRequested);
        Assert.Empty(service.Replaced);
        Assert.False(Directory.Exists(temporary));
    }

    private static async Task<(Service Service, ReplaceFilesViewModel ViewModel)> DeluxeAsync()
    {
        var service = new Service();
        service.Add("1.mp3", "One (Deluxe)", 1, 100);
        service.Add("2.mp3", "Bonus (Deluxe)", 2, 500);
        service.Add("3.mp3", "Two (Deluxe)", 3, 200);
        var viewModel = For(service, Album);
        await PickAsync(viewModel, "1.mp3", "2.mp3", "3.mp3");
        return (service, viewModel);
    }

    [Fact]
    public async Task Nothing_is_added_or_removed_unless_asked_for()
    {
        var (service, viewModel) = await DeluxeAsync();

        Assert.Equal("2.mp3", Assert.Single(viewModel.Extras).File.Name);
        Assert.False(viewModel.Rows[2].IsChanging);
        await viewModel.ReplaceCommand.ExecuteAsync(null);

        Assert.Equal(["1.mp3", "3.mp3"], service.Replaced.Select(r => r.File));
        Assert.Empty(service.Added);
        Assert.Empty(service.Removed);
    }

    [Fact]
    public async Task A_file_left_over_can_be_added_and_a_song_left_without_one_removed()
    {
        var (service, viewModel) = await DeluxeAsync();
        var finished = false;
        viewModel.Finished += (_, _) => finished = true;

        viewModel.Extras[0].Adds = true;
        viewModel.Rows[2].Choice = viewModel.Rows[2].Choices.Single(c => c.Removes);
        Assert.Equal("Replace 2, Add 1, Remove 1", viewModel.ReplaceLabel);
        await viewModel.ReplaceCommand.ExecuteAsync(null);

        Assert.Equal(["2.mp3"], service.Added);
        Assert.Equal(["Three"], service.Removed);
        Assert.True(finished);
    }

    [Fact]
    public async Task A_file_taken_off_its_song_is_left_over_and_one_given_to_a_song_is_not()
    {
        var (_, viewModel) = await DeluxeAsync();

        viewModel.Rows[2].Choice = viewModel.Rows[2].Choices.Single(c => c.File?.Name == "2.mp3");
        Assert.Empty(viewModel.Extras);
        Assert.Contains("Bonus (Deluxe)", viewModel.Rows[2].Warning);

        viewModel.Rows[0].Choice = viewModel.Rows[0].Choices.Single(c => c is { File: null, Removes: false });
        Assert.Equal("1.mp3", Assert.Single(viewModel.Extras).File.Name);
    }

    [Fact]
    public async Task A_title_spelt_another_way_is_shown_and_one_that_is_another_is_warned_about()
    {
        var service = new Service();
        service.Add("a.mp3", "One (Deluxe)", 1, 100);
        service.Add("b.mp3", "Deux", 2, 200);
        service.Add("c.mp3", "THREE", 3, 300);
        var viewModel = For(service, Album);

        await PickAsync(viewModel, "a.mp3", "b.mp3", "c.mp3");

        Assert.Contains("One (Deluxe)", viewModel.Rows[0].TitleNote);
        Assert.Null(viewModel.Rows[0].Warning);
        Assert.Contains("Deux", viewModel.Rows[1].Warning);
        Assert.Null(viewModel.Rows[2].TitleNote);
        Assert.Null(viewModel.Rows[2].Warning);
    }

    [Fact]
    public async Task A_song_that_could_not_be_added_stops_nothing_else_and_is_tried_again()
    {
        var (service, viewModel) = await DeluxeAsync();
        viewModel.Extras[0].Adds = true;
        service.Fails.Add("2.mp3");
        await viewModel.ReplaceCommand.ExecuteAsync(null);
        Assert.Equal("No.", viewModel.Extras[0].Error);
        Assert.Equal("Add 1", viewModel.ReplaceLabel);

        service.Fails.Clear();
        await viewModel.ReplaceCommand.ExecuteAsync(null);
        Assert.Equal(["2.mp3"], service.Added);
        Assert.Equal(2, service.Replaced.Count);
    }

    [Fact]
    public async Task Songs_of_several_albums_have_none_to_add_a_file_to()
    {
        var service = new Service();
        service.Add("x.mp3", "Elsewhere", 9, 700);
        var songs = Album;
        songs[0].Album = "Another";
        var viewModel = For(service, songs);
        await PickAsync(viewModel, "x.mp3");

        viewModel.Extras[0].Adds = true;

        Assert.False(viewModel.CanReplace);
    }

    [Fact]
    public async Task How_well_everything_matches_is_shown_matched_or_not()
    {
        var (_, viewModel) = await DeluxeAsync();
        Assert.StartsWith("Match 9", viewModel.Rows[0].MatchText);
        Assert.Contains("Closest file", viewModel.Rows[2].MatchText);
        Assert.Contains("needs 33%", viewModel.Rows[2].MatchText);
        Assert.Contains("Closest song", viewModel.Extras[0].MatchText);

        viewModel.Rows[2].Choice = viewModel.Rows[2].Choices.Single(c => c.File?.Name == "2.mp3");

        Assert.StartsWith("Match 0%", viewModel.Rows[2].MatchText);
    }
}
