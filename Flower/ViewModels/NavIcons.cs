using Avalonia;
using Avalonia.Media;

namespace Flower.ViewModels;

// Flower's navigation glyphs (NavIcon*Geometry in App.axaml): the phone's tab
// bar and the desktop sidebar draw from the one set.
public static class NavIcons
{
    public static string Key(string name) => $"NavIcon{name}Geometry";

    public static Geometry? Find(string key) =>
        Application.Current?.TryGetResource(key, null, out var value) == true
            ? value as Geometry
            : null;
}
