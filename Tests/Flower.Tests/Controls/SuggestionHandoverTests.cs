using System.Collections.Generic;

using Flower.Controls;
using Flower.ViewModels;

using Xunit;

namespace Flower.Tests.Controls;

// When the desktop Search box is handed a new list of suggestions
// (SuggestionHandover): only the list it asked for, so a list that follows a
// pick, a remembered search or a rescan never takes the picked row back out
// of the box.
public class SuggestionHandoverTests
{
    private readonly List<IReadOnlyList<SearchSuggestion>> _handed = [];

    private static IReadOnlyList<SearchSuggestion> List(params string[] texts)
    {
        var list = new List<SearchSuggestion>();
        foreach (var text in texts)
            list.Add(new SearchSuggestion(text, SearchSuggestionKind.Artist));
        return list;
    }

    private SuggestionHandover Handover() => new(_handed.Add);

    [Fact]
    public void The_list_for_what_was_typed_is_handed_over_once()
    {
        var handover = Handover();
        var forMon = List("Thelonious Monk", "Money Jungle");

        handover.Asked("mon");
        handover.Arrived(forMon);
        handover.Arrived(List("Thelonious Monk"));

        Assert.Equal([forMon], _handed);
    }

    // A pick is a new query, and remembering it or a rescan refreshes the
    // list: none of those lists was asked for, and each would drop the row
    // the box shows.
    [Fact]
    public void A_list_the_box_did_not_ask_for_is_not_handed_over()
    {
        var handover = Handover();

        handover.Arrived(List("Thelonious Monk"));

        Assert.Empty(_handed);
    }

    // A row walked to on the list on show before the one for the last key
    // arrived: that list then came for the walk instead, dropped the row and
    // put back what was typed, and Enter searched for that.
    [Fact]
    public void A_row_picked_before_the_last_keys_list_arrives_keeps_its_place()
    {
        var handover = Handover();

        handover.Asked("mon");
        handover.Picked();
        handover.Arrived(List("Thelonious Monk", "Money Jungle"));

        Assert.Empty(_handed);
    }

    // Blank has no list to wait for: SearchViewModel answers it at once with
    // nothing, before the box asked.
    [Fact]
    public void A_blank_box_is_emptied_at_once_and_waits_for_nothing()
    {
        var handover = Handover();

        handover.Asked("  ");
        handover.Arrived(List("Thelonious Monk"));

        Assert.Single(_handed);
        Assert.Empty(_handed[0]);
    }

    // Typing on after a pick asks again, and that list is the box's.
    [Fact]
    public void Typing_after_a_pick_is_answered_again()
    {
        var handover = Handover();
        handover.Asked("mon");
        handover.Picked();

        var forMonk = List("Thelonious Monk");
        handover.Asked("monk");
        handover.Arrived(forMonk);

        Assert.Equal([forMonk], _handed);
    }
}
