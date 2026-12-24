using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Flower.Controls;

// A title that is cut short only where its last line runs out of room. A
// TextBlock that wraps and trims cuts the last line where it would have
// wrapped, giving up half a line to a long next word; and it leaves the line it
// cut out of the width it asks for, so it is laid out again in less room and
// cut shorter still.
public sealed class FilledTitle : TextBlock
{
    private double _room = double.PositiveInfinity;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    // A title that does not fit is laid out again with the lines before the
    // last broken where they were, and nothing else allowed to wrap.
    protected override TextLayout CreateTextLayout(string? text)
    {
        var layout = base.CreateTextLayout(text);
        if (text is null || double.IsInfinity(_room)
            || layout.TextLines is not { Count: > 0 } lines || !lines[^1].HasCollapsed)
            return layout;

        var broken = "";
        var start = 0;
        for (var i = 0; i < lines.Count - 1; i++)
        {
            broken += text.Substring(start, lines[i].Length).TrimEnd() + "\n";
            start += lines[i].Length;
        }

        layout.Dispose();
        return new TextLayout(broken + text[start..],
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize, Foreground,
            TextAlignment, TextWrapping.NoWrap, TextTrimming,
            maxWidth: _room, lineHeight: LineHeight, letterSpacing: LetterSpacing, maxLines: MaxLines);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _room = availableSize.Width;
        var size = base.MeasureOverride(availableSize);
        var width = size.Width;
        foreach (var line in TextLayout.TextLines)
            width = Math.Max(width, Math.Ceiling(line.Width));
        return size.WithWidth(Math.Min(width, availableSize.Width));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _room = finalSize.Width;
        return base.ArrangeOverride(finalSize);
    }
}
