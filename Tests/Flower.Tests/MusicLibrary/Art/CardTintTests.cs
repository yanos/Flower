using Avalonia.Media;

using Flower.Services;

using Xunit;

namespace Flower.Tests.MusicLibrary.Art;

// Which covers an open album takes a colour from; one with none leaves the
// card its grey.
public class CardTintTests
{
    [Theory]
    [InlineData(40, 80, 160, true)]
    [InlineData(128, 128, 128, false)]
    // As good as grey, though it has a hue: near-black and near-white scans.
    [InlineData(20, 12, 10, false)]
    [InlineData(250, 246, 240, false)]
    public void Only_a_cover_with_a_colour_tints_its_card(byte r, byte g, byte b, bool tints)
    {
        Assert.Equal(tints, ArtBackdrop.CardTint(Color.FromRgb(r, g, b), dark: false) != null);
        Assert.Equal(tints, ArtBackdrop.CardTint(Color.FromRgb(r, g, b), dark: true) != null);
    }

    [Fact]
    public void A_missing_cover_does_not_tint_its_card()
    {
        Assert.Null(ArtBackdrop.CardTint(cover: null, dark: false));
    }
}
