using System;

namespace Flower.Controls;

/// <summary>
/// How things move when they are driven frame by frame off the AnimationClock:
/// one curve for all of them, and one duration for a screen, a sheet and a
/// list springing back, which are the same gesture to a finger.
/// </summary>
internal static class ScreenEasing
{
    public const double DurationMs = 280;

    /// <summary>Cubic ease-out; <paramref name="t"/> runs from 0 to 1.</summary>
    public static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
}
