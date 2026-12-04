using Pkbx.Agent.Shell.Rules;

namespace Pkbx.Agent.Shell.Tests;

public class PaletteTests
{
    [Theory]
    [InlineData("#000000", 0, 0, 0)]
    [InlineData("#FF0066", 255, 0, 102)]
    [InlineData("#ff0066", 255, 0, 102)]
    [InlineData("#f06", 255, 0, 102)]
    public void Hex_colours_parse(string hex, byte r, byte g, byte b) =>
        Assert.Equal(new Rgb(r, g, b), Rgb.TryParse(hex));

    [Theory]
    [InlineData("")]
    [InlineData("red")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("000000")]
    [InlineData("#00000000")]
    [InlineData(null)]
    public void Anything_else_is_not_a_colour(string? hex) => Assert.Null(Rgb.TryParse(hex));

    [Fact]
    public void Contrast_follows_wcag()
    {
        Assert.Equal(21.0, Palette.Contrast(new Rgb(0, 0, 0), new Rgb(255, 255, 255)), 2);
        Assert.Equal(1.0, Palette.Contrast(new Rgb(120, 30, 200), new Rgb(120, 30, 200)), 2);
        // #777777 on white is the classic just-below-AA case
        Assert.InRange(Palette.Contrast(new Rgb(0x77, 0x77, 0x77), new Rgb(255, 255, 255)), 4.47, 4.49);
    }

    [Fact]
    public void A_readable_brand_is_kept_as_is()
    {
        var p = Palette.From("#000000", "#ffffff", "#ff0066", "#000000", "#111111", "#eeeeee");
        Assert.Equal(new Rgb(0xff, 0x00, 0x66), p.Brand);
        Assert.Equal(new Rgb(0, 0, 0), p.BrandForeground);
        Assert.False(p.UsedDefaults);
    }

    [Fact]
    public void An_unreadable_pair_falls_back_to_the_default_pair_only()
    {
        // grey on white fails 4.5:1; the brand pair is fine
        var p = Palette.From("#ffffff", "#777777", "#ff0066", "#000000", "#111111", "#eeeeee");
        Assert.Equal((Palette.Default.Background, Palette.Default.Foreground), (p.Background, p.Foreground));
        Assert.Equal(new Rgb(0xff, 0x00, 0x66), p.Brand);
        Assert.True(p.UsedDefaults);
    }

    [Fact]
    public void An_invalid_colour_falls_back_to_the_default_pair()
    {
        var p = Palette.From("#000000", "#ffffff", "pink", "#000000", "#111111", "#eeeeee");
        Assert.Equal((Palette.Default.Brand, Palette.Default.BrandForeground), (p.Brand, p.BrandForeground));
    }

    [Fact]
    public void No_brand_is_the_default_palette_and_the_default_is_readable()
    {
        Assert.Equal(Palette.Default, Palette.From(null, null, null, null, null, null) with { UsedDefaults = false });
        var d = Palette.Default;
        Assert.True(Palette.Contrast(d.Foreground, d.Background) >= 4.5);
        Assert.True(Palette.Contrast(d.BrandForeground, d.Brand) >= 4.5);
        Assert.True(Palette.Contrast(d.HeaderForeground, d.Header) >= 4.5);
    }
}
