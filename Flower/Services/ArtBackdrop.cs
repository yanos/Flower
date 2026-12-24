using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Flower.Services;

// What a cover looks like from far away: a tiny copy of it, and the colour
// it is mostly made of. The album page draws the tiny copy stretched back up
// behind its header (Soft), which a smooth upscale turns into a soft blur for
// nothing - a live blur effect would be redrawn every frame the page scrolls,
// on a phone. Now Playing and the album page wash themselves in the colour,
// darkened far enough that white reads on it.
//
// Both are worked out once per bitmap and remembered for as long as the
// bitmap lives: AlbumArtLoader hands the same instance to everything showing
// one album, so this is once per album.
public static class ArtBackdrop
{
    // Small enough that fine detail does not survive the stretch back up,
    // large enough that the cover's shapes do - a flower still reads as a
    // flower, softened, rather than as a blot of red where it was.
    // 40 rather than 32, a touch sharper behind the album page and Now Playing.
    private const int TinySide = 40;

    // How large the tiny copy is smoothed back up to before anything draws
    // it, so the pages can draw it the cheap, bilinear way: stretching 32
    // pixels across a screen that way leaves it creased. Smoothed to 128
    // first, the cheap way is within a level or so of the smooth one; a
    // quarter as large was no better than not smoothing at all.
    private const int SoftSide = 128;

    private static readonly ConditionalWeakTable<Bitmap, Bitmap> Tinies = new();
    private static readonly ConditionalWeakTable<Bitmap, Bitmap> Softs = new();
    // NoColor for a bitmap that could not be measured.
    private static readonly ConditionalWeakTable<Bitmap, object> Tints = new();
    private static readonly object NoColor = new();

    // What a page falls back to with no cover to take a colour from: a warm
    // stone, near what a black-and-white cover gives, since only covers bring
    // colour. Darkened the way a cover's colour is.
    public static Color FallbackTint =>
        Application.Current is { } app
        && app.TryGetResource("PaletteNoCover", app.ActualThemeVariant, out var value)
        && value is Color color
            ? color
            : default;

    public static Bitmap? Tiny(Bitmap? source)
    {
        if (source is null)
            return null;

        try
        {
            return Tinies.GetValue(source, s =>
                s.CreateScaledBitmap(new PixelSize(TinySide, TinySide), BitmapInterpolationMode.HighQuality));
        }
        catch (Exception)
        {
            // A bitmap that cannot be scaled (disposed under us, a format
            // Skia will not resample) just has no backdrop.
            return null;
        }
    }

    // Several covers as one small picture, four of them two by two, two side
    // by side: what a playlist's page takes its backdrop from, as an album's
    // does from its cover.
    public static Bitmap? Mosaic(IReadOnlyList<Bitmap> covers)
    {
        if (covers.Count <= 1)
            return covers.Count == 0 ? null : covers[0];

        var rows = covers.Count >= 4 ? 2 : 1;
        const int half = TinySide / 2;
        var pixels = new byte[TinySide * TinySide * 4];
        for (var i = 0; i < rows * 2; i++)
        {
            // Two side by side each give their middle, not a squeeze.
            var (tile, from) = rows == 2 ? (Scale(covers[i], half), 0) : (Tiny(covers[i]), half / 2);
            if (tile is null || Read(tile) is not { } read)
                return covers[0];

            for (var y = 0; y < TinySide / rows; y++)
            {
                for (var x = 0; x < half; x++)
                {
                    var source = (y * read.Width + from + x) * 4;
                    var target = ((i / 2 * half + y) * TinySide + i % 2 * half + x) * 4;
                    // One order for all of them, whatever each was read in.
                    pixels[target] = read.Pixels[source + (read.Rgba ? 2 : 0)];
                    pixels[target + 1] = read.Pixels[source + 1];
                    pixels[target + 2] = read.Pixels[source + (read.Rgba ? 0 : 2)];
                    pixels[target + 3] = read.Pixels[source + 3];
                }
            }
        }
        return FromPixels(pixels, new PixelSize(TinySide, TinySide), rgba: false, AlphaFormat.Premul, new Vector(96, 96));
    }

    private static Bitmap? Scale(Bitmap source, int side)
    {
        try
        {
            return source.CreateScaledBitmap(new PixelSize(side, side), BitmapInterpolationMode.HighQuality);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Bitmap FromPixels(byte[] pixels, PixelSize size, bool rgba, AlphaFormat alpha, Vector dpi)
    {
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(rgba ? PixelFormats.Rgba8888 : PixelFormats.Bgra8888, alpha,
                handle.AddrOfPinnedObject(), size, dpi, size.Width * 4);
        }
        finally
        {
            handle.Free();
        }
    }

    // The blurred cover behind an album's header: the tiny copy, smoothed
    // back up to SoftSide, and no brighter anywhere than white reads on.
    public static Bitmap? Soft(Bitmap? source)
    {
        if (Tiny(source) is not { } tiny)
            return null;

        try
        {
            return Softs.GetValue(source!, _ =>
                Darkened(tiny.CreateScaledBitmap(new PixelSize(SoftSide, SoftSide), BitmapInterpolationMode.HighQuality)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The cover's most common colourful colour, rather than its average: the
    // average of red flowers on cream is a muddy beige no one would pick. The
    // pixels are sorted into coarse buckets, each counted by how colourful it
    // is, so a large pale background does not outvote a smaller vivid subject;
    // the winning bucket's pixels are averaged. A cover with no colour at all
    // (black and white) comes back grey, which is what it is.
    public static Color DominantColor(Bitmap? source) => CoverColor(source) ?? FallbackTint;

    // Of several covers, the most vivid one's: taken together, their shadows
    // outvote every colour, and most playlists would be grey.
    public static Color DominantColor(IReadOnlyList<Bitmap> covers) =>
        covers.Select(CoverColor).OfType<Color>().OrderByDescending(Vividness).Cast<Color?>().FirstOrDefault() ?? FallbackTint;

    private static int Vividness(Color color) =>
        Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));

    // The same, or null with no cover to measure.
    private static Color? CoverColor(Bitmap? source)
    {
        if (source is null)
            return null;

        if (Tints.TryGetValue(source, out var known))
            return known as Color?;

        var tint = Measure(source);
        Tints.AddOrUpdate(source, tint ?? NoColor);
        return tint;
    }

    // The desktop's open album (OpenAlbumOutline): its background and outline
    // in its cover's hue, pale in light and deep in dark. Null for a missing
    // cover or a black-and-white one, whose hue is an accident of rounding -
    // the caller has a grey for those.
    public static (Color Fill, Color Line)? CardTint(Bitmap? cover, bool dark) =>
        CoverColor(cover) is { } color ? CardTint(color, dark) : null;

    // Below this much between a colour's strongest and weakest channel, it is
    // a grey.
    private const int LeastColor = 20;

    public static (Color Fill, Color Line)? CardTint(Color cover, bool dark)
    {
        var strongest = Math.Max(cover.R, Math.Max(cover.G, cover.B));
        var weakest = Math.Min(cover.R, Math.Min(cover.G, cover.B));
        if (strongest - weakest < LeastColor)
            return null;

        var hsl = cover.ToHsl();
        // Quieter the nearer it is to the Play button's red, which sits on it.
        var fromRed = Math.Abs((hsl.H - PlayHue + 540) % 360 - 180);
        var quieter = 1 - 0.3 * Math.Max(0, 1 - fromRed / 40);
        var saturation = Math.Min(hsl.S * 0.6, dark ? 0.26 : 0.32) * quieter;

        Color At(double lightness) => new HslColor(1, hsl.H, saturation, lightness).ToRgb();
        return dark ? (At(0.18), At(0.33)) : (At(0.89), At(0.75));
    }

    // PaletteAccent's hue (Theme.axaml).
    private const double PlayHue = 350;

    // The tiny copy's pixels, top row first, four bytes each, and whether
    // they are RGBA (rather than BGRA) - whichever the platform's decoder
    // produced.
    private static (byte[] Pixels, int Width, bool Rgba)? Pixels(Bitmap source)
    {
        return Tiny(source) is { } tiny ? Read(tiny) : null;
    }

    private static (byte[] Pixels, int Width, bool Rgba)? Read(Bitmap tiny)
    {
        var width = tiny.PixelSize.Width;
        var height = tiny.PixelSize.Height;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            tiny.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), pixels.Length, stride);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            handle.Free();
        }

        return (pixels, width, tiny.Format == PixelFormats.Rgba8888);
    }

    private static Color? Measure(Bitmap source)
    {
        if (Pixels(source) is not { } read)
            return null;

        var (pixels, _, rgba) = read;

        // 4 levels a channel: 64 buckets, coarse enough that one flower's
        // reds land together.
        var weight = new double[64];
        var sumR = new double[64];
        var sumG = new double[64];
        var sumB = new double[64];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var r = rgba ? pixels[i] : pixels[i + 2];
            var g = pixels[i + 1];
            var b = rgba ? pixels[i + 2] : pixels[i];
            var a = pixels[i + 3];
            if (a < 128)
                continue;

            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var saturation = max == 0 ? 0 : (max - min) / (double)max;
            // Every pixel counts a little, so a grey cover still has an answer,
            // but colour counts far more, and more than in proportion: red
            // flowers on a cream ground are a red cover, though the cream has
            // the most pixels. Squared, a vivid pixel outweighs a pale one
            // several times over rather than twice.
            var w = 0.05 + 4 * saturation * saturation * (max / 255.0);

            var bucket = (r >> 6) * 16 + (g >> 6) * 4 + (b >> 6);
            weight[bucket] += w;
            sumR[bucket] += r * w;
            sumG[bucket] += g * w;
            sumB[bucket] += b * w;
        }

        var best = -1;
        for (var i = 0; i < 64; i++)
        {
            if (weight[i] > 0 && (best < 0 || weight[i] > weight[best]))
                best = i;
        }
        if (best < 0)
            return null;

        return Color.FromRgb(
            (byte)(sumR[best] / weight[best]),
            (byte)(sumG[best] / weight[best]),
            (byte)(sumB[best] / weight[best]));
    }

    // The brightest anything white is drawn over may be, as relative luminance:
    // white at 80% (AppOnArtSecondaryBrush) on it is just past 4.5:1. The wash
    // and the blurred cover are both held to it, so one laid over the other
    // is too.
    private const double MaxLuminance = 0.12;

    // How much of its light a colour keeps to come under MaxLuminance; 1 if it
    // is under already. Applied to all three channels alike, which keeps the
    // hue.
    private static double Kept(byte r, byte g, byte b)
    {
        var luminance = 0.2126 * Linear[r] + 0.7152 * Linear[g] + 0.0722 * Linear[b];
        return luminance <= MaxLuminance ? 1 : MaxLuminance / luminance;
    }

    private static readonly double[] Linear = BuildLinear();

    private static double[] BuildLinear()
    {
        var linear = new double[256];
        for (var i = 0; i < linear.Length; i++)
        {
            var v = i / 255.0;
            linear[i] = v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return linear;
    }

    private static byte Scaled(byte channel, double kept)
    {
        var v = Linear[channel] * kept;
        return (byte)(255 * (v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055));
    }

    private static Color Darkened(Color color)
    {
        var kept = Kept(color.R, color.G, color.B);
        return kept >= 1
            ? color
            : Color.FromRgb(Scaled(color.R, kept), Scaled(color.G, kept), Scaled(color.B, kept));
    }

    // Unreadable pixels leave the bitmap as it is.
    private static Bitmap Darkened(Bitmap soft)
    {
        if (Read(soft) is not { } read)
            return soft;

        var (pixels, _, rgba) = read;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var kept = rgba
                ? Kept(pixels[i], pixels[i + 1], pixels[i + 2])
                : Kept(pixels[i + 2], pixels[i + 1], pixels[i]);
            if (kept >= 1)
                continue;
            for (var channel = i; channel < i + 3; channel++)
                pixels[channel] = Scaled(pixels[channel], kept);
        }

        return FromPixels(pixels, soft.PixelSize, rgba, soft.AlphaFormat ?? AlphaFormat.Premul, soft.Dpi);
    }

    // Now Playing's background: the cover's colour pulled into a band dark
    // enough for white text, lit from the top left - lighter there, deepening
    // to the bottom right, the way the design's mockup is.
    //
    // The hue is the cover's own, untouched, and so is the lack of one: a
    // black-and-white cover gets a grey sheet. There used to be a floor on
    // saturation, which gave a grey cover the hue grey nominally has - red -
    // and turned it mauve; and a nudge toward orange that suited the mockup's
    // rust and nothing else, which turned a pink cover into a dull raspberry.
    // Saturation is only scaled down a fifth (and capped), so a vivid cover
    // stays recognisably its colour without the sheet shouting. A yellow or a
    // pale cover is still too bright at these lightnesses, so each stop is
    // held to MaxLuminance as well.
    public static IBrush SheetBrush(Color dominant)
    {
        var hsl = dominant.ToHsl();
        var saturation = Math.Min(hsl.S * 0.8, 0.55);
        var lightness = Math.Clamp(hsl.L, 0.30, 0.40);

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Darkened(new HslColor(1, hsl.H, saturation * 0.9, lightness + 0.16).ToRgb()), 0),
                new GradientStop(Darkened(new HslColor(1, hsl.H, saturation, lightness + 0.05).ToRgb()), 0.35),
                new GradientStop(Darkened(new HslColor(1, hsl.H, saturation, lightness).ToRgb()), 0.6),
                new GradientStop(Darkened(new HslColor(1, hsl.H, saturation, lightness - 0.10).ToRgb()), 1),
            },
        };
    }
}
