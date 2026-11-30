using System;
using System.Collections.Generic;
using System.Linq;

using Flower.Models;
using Flower.Services;

namespace Flower.Tests.MusicLibrary;

public class AlbumFileMatcherTests
{
    private static Track Song(string? title, uint number = 0, int seconds = 200, uint disc = 0) =>
        new() { Title = title, TrackNumber = number, DiscNumber = disc, Duration = TimeSpan.FromSeconds(seconds) };

    private static Track File(string name, string? title = null, uint number = 0, int seconds = 200, uint disc = 0)
    {
        var file = Song(title, number, seconds, disc);
        file.Path = name;
        return file;
    }

    private static IReadOnlyList<int?> Match(IReadOnlyList<Track> songs, IReadOnlyList<Track> files) =>
        new AlbumFileMatcher(songs, files).Match();

    [Fact]
    public void Tagged_files_find_their_songs_in_whatever_order_they_were_chosen()
    {
        var matches = Match(
            [Song("One", 1, 100), Song("Two", 2, 200), Song("Three", 3, 300)],
            [File("c.flac", "three", 3, 301), File("a.flac", "One", 1, 100), File("b.flac", "Two!", 2, 199)]);

        Assert.Equal([1, 2, 0], matches);
    }

    [Fact]
    public void Untagged_files_are_known_by_their_names()
    {
        var matches = Match(
            [Song("One", 1, 100), Song("Two", 2, 200)],
            [File("02 - Two.wav", seconds: 200), File("01 - One.wav", seconds: 100)]);

        Assert.Equal([1, 0], matches);
    }

    // A track number and a length agreeing, with a title spelt differently.
    [Fact]
    public void A_track_number_and_a_length_are_enough()
    {
        var matches = Match(
            [Song("Part I", 1, 100), Song("Part II", 2, 250)],
            [File("a.flac", "Pt. 2", 2, 251), File("b.flac", "Pt. 1", 1, 100)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void A_track_number_alone_is_not()
    {
        var matches = Match(
            [Song("One", 1, 100), Song("Two", 2, 200)],
            [File("a.flac", "Something else", 1, 400), File("b.flac", "Another", 2, 500)]);

        Assert.All(matches, Assert.Null);
    }

    [Fact]
    public void A_live_take_of_the_same_title_is_left_for_the_person_to_choose()
    {
        var matches = Match(
            [Song("One", seconds: 200), Song("Two", seconds: 200)],
            [File("a.flac", "One", seconds: 420), File("b.flac", "Two", seconds: 200)]);

        Assert.Equal([null, 1], matches);
    }

    [Fact]
    public void Two_songs_of_one_title_are_told_apart_by_where_they_are_and_how_long()
    {
        var matches = Match(
            [Song("Interlude", 2, 30), Song("Interlude", 5, 60)],
            [File("x.flac", "Interlude", 5, 60), File("y.flac", "Interlude", 2, 30)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void The_same_number_on_another_disc_is_another_song()
    {
        var matches = Match(
            [Song("Alpha", 1, 100, disc: 1), Song("Omega", 1, 103, disc: 2)],
            [File("a.flac", null, 1, 102, disc: 2), File("b.flac", null, 1, 101, disc: 1)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void One_song_takes_the_one_file_chosen_for_it()
    {
        Assert.Equal([0], Match([Song("One", 1, 100)], [File("whatever.flac", "Else", 9, 400)]));
    }

    // Doolittle, with lengths close enough that they tell nothing.
    private static readonly string[] Titles =
        ["Debaser", "Tame", "Wave of Mutilation", "I Bleed", "Here Comes Your Man", "Dead", "Monkey Gone to Heaven"];

    private static List<Track> Album => Titles.Select((t, i) => Song(t, (uint)i + 1, 180 + i)).ToList();

    // A song added in front, so that every number is one out.
    private static List<Track> Edition(Func<string, string> title, uint shift = 1) =>
    [
        File("intro.flac", title("Intro"), 1, 181),
        .. Titles.Select((t, i) => File($"{i}.flac", title(t), (uint)i + 1 + shift, 182 + i)),
    ];

    [Theory]
    [InlineData("{0} (Remastered)")]
    [InlineData("{0} - 2011年リマスター")]
    [InlineData("{0} [Édition de luxe] (2019)")]
    [InlineData("{0} – Remasterizado en 2014")]
    [InlineData("Pixies - {0}")]
    [InlineData("{0}（リマスター）")]
    public void What_an_edition_adds_to_every_title_is_seen_through_and_so_is_a_shifted_number(string format)
    {
        var matches = Match(Album, Edition(t => string.Format(format, t)));

        Assert.Equal(Enumerable.Range(1, Titles.Length).Select(i => (int?)i), matches);
    }

    [Fact]
    public void And_so_it_is_when_the_album_here_is_the_edition()
    {
        var songs = Album;
        foreach (var song in songs)
            song.Title += " - 2011 Remaster";

        Assert.Equal(Enumerable.Range(1, Titles.Length).Select(i => (int?)i), Match(songs, Edition(t => t + " (Remasterizado)")));
    }

    [Fact]
    public void Words_added_to_one_title_only_are_seen_through()
    {
        var matches = Match(
            [Song("Debaser", 1), Song("Tame", 2)],
            [File("a.flac", "Tame, as played in Boston", 7), File("b.flac", "Debaser (with the first verse)", 8)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void Typos_accents_and_punctuation_are_seen_through()
    {
        var matches = Match(
            [Song("Monkey Gone to Heaven"), Song("Déjà Vu"), Song("Don't Stop"), Song("Wave of Mutilation")],
            [File("a.flac", "Wave of Mutliation"), File("b.flac", "Dont stop"), File("c.flac", "Monkey Gone To Heavn (Remaster)"), File("d.flac", "Deja-vu")]);

        Assert.Equal([2, 3, 1, 0], matches);
    }

    [Fact]
    public void Parts_of_one_song_are_told_apart()
    {
        var matches = Match(
            [Song("Shine On (Part 1)"), Song("Shine On (Part 2)"), Song("Shine On, Pt. III")],
            [File("a.flac", "Shine On, Pt. 3 (Remastered)"), File("b.flac", "Shine On (Pt 2)"), File("c.flac", "Shine On (Part I) [Remastered]")]);

        Assert.Equal([2, 1, 0], matches);
    }

    [Fact]
    public void The_other_part_is_not_taken_when_a_part_is_missing()
    {
        Assert.Equal([null, null], Match([Song("Part 1", 1, 100), Song("Else", 2, 300)], [File("a.flac", "Part 2", 5, 110)]));
    }

    [Fact]
    public void A_title_that_starts_another_is_left_to_its_own_file()
    {
        var matches = Match(
            [Song("One"), Song("One More Time")],
            [File("a.flac", "One More Time"), File("b.flac", "One")]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void Two_different_titles_at_one_number_are_not_one_song()
    {
        Assert.Equal([null, null], Match([Song("Tame", 2, 115), Song("Dead", 6, 140)], [File("a.flac", "Hey", 2, 120)]));
    }

    [Fact]
    public void Names_with_the_artist_and_album_in_front_are_read()
    {
        var matches = Match(
            [Song("99 Problems", 1, 100), Song("Encore", 2, 200), Song("Lucifer", 3, 300)],
            [
                File("Jay-Z - The Black Album - 03 - Lucifer.wav", seconds: 300),
                File("Jay-Z - The Black Album - 01 - 99 Problems.wav", seconds: 101),
                File("Jay-Z - The Black Album - 02 - Encore.wav", seconds: 200),
            ]);

        Assert.Equal([1, 2, 0], matches);
    }

    [Fact]
    public void A_rip_named_by_number_alone_goes_by_number_and_length()
    {
        var matches = Match(
            [Song("Debaser", 1, 172), Song("Tame", 2, 115)],
            [File("Track 02.wav", seconds: 115), File("Track 01.wav", seconds: 172)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void A_disc_in_a_files_name_is_read()
    {
        var matches = Match(
            [Song("Alpha", 1, 100, disc: 1), Song("Omega", 1, 100, disc: 2)],
            [File("2-01.wav", seconds: 100), File("1-01.wav", seconds: 100)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void Titles_of_symbols_and_of_other_scripts_are_compared_as_they_are()
    {
        var matches = Match(
            [Song("+"), Song("÷"), Song("夜に駆ける"), Song("Ночь")],
            [File("a.flac", "ночь"), File("b.flac", "夜に駆ける (リマスター)"), File("c.flac", "÷"), File("d.flac", "+")]);

        Assert.Equal([3, 2, 1, 0], matches);
    }

    [Fact]
    public void The_whole_album_is_matched_at_once()
    {
        // Each would do for the first song; only one does for the second.
        var matches = Match(
            [Song("Intro (Live)", 1, 60), Song("Intro", 2, 60)],
            [File("a.flac", "Intro", 2, 60), File("b.flac", "Intro (Live) (2011)", 1, 60)]);

        Assert.Equal([1, 0], matches);
    }

    [Fact]
    public void A_pair_made_on_its_number_and_length_alone_has_titles_that_disagree()
    {
        var matcher = new AlbumFileMatcher(
            [Song("Tame", 2, 115), Song("Debaser", 1, 172)],
            [File("a.flac", "Dompté", 2, 115), File("b.flac", "Debaser (Remastered)", 1, 172)]);

        Assert.Equal([0, 1], matcher.Match());
        Assert.False(matcher.TitlesAgree(0, 0));
        Assert.True(matcher.TitlesAgree(1, 1));
    }

    [Fact]
    public void A_pair_is_explained_by_what_it_was_judged_on()
    {
        var matcher = new AlbumFileMatcher(
            [Song("Tame", 2, 115), Song("Debaser", 1, 172)],
            [File("a.flac", "Debaser", 1, 173), File("b.flac", "Something Else Entirely", 9, 400)]);

        var same = matcher.Explain(1, 0);
        Assert.Equal((100, 1, true, TimeSpan.FromSeconds(1)), (same.Percent, same.Title, same.NumberAgrees, same.Longer));
        var other = matcher.Explain(0, 1);
        Assert.Equal((0, false, false), (other.Percent, other.NumberAgrees, other.IsEnough));
        Assert.Equal(0, matcher.ClosestFile(1));
        Assert.Equal(1, matcher.ClosestSong(0));
    }
}
