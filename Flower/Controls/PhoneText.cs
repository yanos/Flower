using System;
using System.Collections.Generic;

using Avalonia.Controls;

namespace Flower.Controls;

/// <summary>
/// The phone's text sizes at the size its owner has set for the whole phone.
/// Views name a size by what it is unscaled (<c>PhoneText17</c>); the defaults
/// are in Theme.axaml, and <see cref="Apply"/> overrides them for the shell.
/// </summary>
public static class PhoneText
{
    // Past this a title keeps too few words to tell songs apart.
    private const double MostScale = 2;

    // The mini player is one height, which its shape and the slide into Now
    // Playing are built on: as large as two lines in it can be.
    private const double MostChromeScale = 1.25;

    /// <summary>From here a song row gives its duration's room to its title.</summary>
    public const double LargeScale = 1.4;

    // The size body text is; everything larger grows by as much as it does,
    // not by the same proportion, as Dynamic Type's own headings do.
    private const double Body = 17;

    private static readonly double[] Sizes = [10, 11, 12, 13, 14, 15, 16, 17, 18, 20, 22, 24, 28, 32, 34, 38, 40];
    private static readonly double[] ChromeSizes = [13, 16];

    // Lines pinned to a height for scripts a fallback font draws (AlbumCard).
    private static readonly (double Line, double Size)[] Lines = [(20, 12), (24, 14), (29, 17)];

    // A song row's cover, and what it gains as the text doubles: level with the
    // top of the title and the foot of the artist, and no wider, since what it
    // gains the title loses.
    private const double RowArt = 52;
    private const double RowArtGrowth = 16;

    public static double Scaled(double size, double scale) =>
        size + Math.Min(size, Body) * (Math.Min(scale, MostScale) - 1);

    public static bool IsLarge(double scale) => scale >= LargeScale;

    public static void Apply(IDictionary<object, object?> resources, double scale)
    {
        foreach (var size in Sizes)
            resources[$"PhoneText{size}"] = Scaled(size, scale);
        foreach (var size in ChromeSizes)
            resources[$"PhoneChromeText{size}"] = Scaled(size, Math.Min(scale, MostChromeScale));
        foreach (var (line, size) in Lines)
            resources[$"PhoneLine{line}"] = Math.Ceiling(line * Scaled(size, scale) / size);

        var rowArt = Math.Round(RowArt + RowArtGrowth * Math.Max(0, Math.Min(scale, MostScale) - 1));
        resources["PhoneRowArt"] = rowArt;
        // An artist's, which is round.
        resources["PhoneRowArtRadius"] = rowArt / 2;

        // What Fluent gives a button, a text box or a check box with no size
        // of its own.
        resources["ControlContentThemeFontSize"] = Scaled(14, scale);
    }
}
