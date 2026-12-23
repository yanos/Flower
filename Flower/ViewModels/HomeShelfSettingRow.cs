using CommunityToolkit.Mvvm.ComponentModel;

using Flower.Persistence;

using Material.Icons;

namespace Flower.ViewModels;

// One of Home's shelves in Settings, on either head: its name, how much it
// holds, and - by the list these are in (MainViewModel.HomeShelfSettings) -
// where it comes on the page. The amount is MainViewModel's own setting for
// that shelf, read and written through, so it is applied and saved the way
// it always was.
public sealed class HomeShelfSettingRow(HomeShelf shelf, MainViewModel main) : ObservableObject
{
    public HomeShelf Shelf { get; } = shelf;

    public string Title => HomeShelfOrder.Title(Shelf);

    public MaterialIconKind Icon => HomeShelfOrder.Icon(Shelf);

    // Continue Playing is albums, Recently Played songs, Recently Added
    // months back.
    // 0 hides the shelf. Settings has a switch for that, which brings back the
    // amount it had, or its default where that is not known.
    private int _amount;

    private int Default => Shelf switch
    {
        HomeShelf.ContinuePlaying => new AppSettings().HomeContinuePlayingLimit,
        HomeShelf.RecentlyPlayed => new AppSettings().HomeRecentlyPlayedLimit,
        _ => new AppSettings().HomeRecentlyAddedMonths,
    };

    public bool IsShown
    {
        get => Value > 0;
        set
        {
            if (value == IsShown)
                return;
            if (!value)
                _amount = Value;
            Value = value ? _amount > 0 ? _amount : Default : 0;
        }
    }

    // The amount while the shelf is hidden too.
    public int ShownValue
    {
        get => IsShown ? Value : _amount > 0 ? _amount : Default;
        set
        {
            if (IsShown)
                Value = value;
        }
    }

    public string CountText => ShownValue == 1 ? $"1 {Unit[..^1]}" : $"{ShownValue} {Unit}";

    public string Unit => Shelf switch
    {
        HomeShelf.ContinuePlaying => "albums",
        HomeShelf.RecentlyPlayed => "songs",
        _ => "months",
    };

    public int Maximum => Shelf == HomeShelf.RecentlyAdded ? HomeViewModel.MaxRecentlyAddedMonths : HomeViewModel.MaxAlbumsPerShelf;

    public int Value
    {
        get => Shelf switch
        {
            HomeShelf.ContinuePlaying => main.HomeContinuePlayingLimit,
            HomeShelf.RecentlyPlayed => main.HomeRecentlyPlayedLimit,
            _ => main.HomeRecentlyAddedMonths,
        };
        set
        {
            switch (Shelf)
            {
                case HomeShelf.ContinuePlaying:
                    main.HomeContinuePlayingLimit = value;
                    break;
                case HomeShelf.RecentlyPlayed:
                    main.HomeRecentlyPlayedLimit = value;
                    break;
                default:
                    main.HomeRecentlyAddedMonths = value;
                    break;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsShown));
            OnPropertyChanged(nameof(ShownValue));
            OnPropertyChanged(nameof(CountText));
        }
    }
}
