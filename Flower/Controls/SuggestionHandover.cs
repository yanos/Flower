using System;
using System.Collections.Generic;

using Flower.ViewModels;

namespace Flower.Controls;

// When the desktop Search box (SearchView's AutoCompleteBox) is handed a new
// list of suggestions: only when it asked, which is when what is in it was
// typed or set - never when a suggestion put it there. Bound straight to
// SearchViewModel.Suggestions, picking one went wrong: the pick is a new
// query, so a new list followed 150ms later; a new list empties the box's
// dropdown, which drops the row it had picked; and a box whose picked row
// goes puts back what it last had typed. So the pick was replaced by the
// words it was picked for, and walking the list with the arrows snapped back
// at every step. Remembering the search and a rescan refresh the list too,
// and were the same trap.
public sealed class SuggestionHandover
{
    private readonly Action<IReadOnlyList<SearchSuggestion>> _fill;

    // The box has asked and is waiting for SearchViewModel's next list.
    private bool _awaiting;

    public SuggestionHandover(Action<IReadOnlyList<SearchSuggestion>> fill) => _fill = fill;

    // The box asks for suggestions for what is in it. Blank is answered at
    // once, with nothing, as SearchViewModel answers it - so no list follows.
    public void Asked(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            _awaiting = false;
            _fill([]);
            return;
        }
        _awaiting = true;
    }

    // A row picked or walked to ends the wait. The pick is a new query, whose
    // list would otherwise be the one handed over - and a new list drops the
    // picked row, putting back what was typed. That happened whenever a row
    // was picked from the list on show before the one for the last key had
    // arrived.
    public void Picked() => _awaiting = false;

    // Every query change starts a fresh list and cancels the one before, so a
    // list arriving while the box waits is the list for what is in it.
    public void Arrived(IReadOnlyList<SearchSuggestion> suggestions)
    {
        if (!_awaiting)
            return;
        _awaiting = false;
        _fill(suggestions);
    }
}
