using System.Globalization;

namespace Pkbx.Agent.Shell.Rules;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    /// <summary><c>#RRGGBB</c> or <c>#RGB</c>; anything else is null.</summary>
    public static Rgb? TryParse(string? hex)
    {
        if (hex is null || hex.Length is not (4 or 7) || hex[0] != '#') return null;
        var digits = hex.Length == 4 ? string.Concat(hex[1..].Select(c => $"{c}{c}")) : hex[1..];
        return uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)
            ? new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : null;
    }

    public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";
}

/// <summary>
/// The arena's colours, made safe to draw: each text/background pair must parse and reach WCAG AA
/// contrast (4.5:1), otherwise that pair falls back to the default one. A brand can make the screen
/// ugly, never unreadable.
/// </summary>
public sealed record Palette(
    Rgb Background,
    Rgb Foreground,
    Rgb Brand,
    Rgb BrandForeground,
    Rgb Header,
    Rgb HeaderForeground,
    bool UsedDefaults = false)
{
    public const double MinContrast = 4.5;

    public static Palette Default { get; } = new(
        Background: new Rgb(0x0b, 0x0b, 0x10),
        Foreground: new Rgb(0xff, 0xff, 0xff),
        Brand: new Rgb(0xc2, 0x18, 0x5b),
        BrandForeground: new Rgb(0xff, 0xff, 0xff),
        Header: new Rgb(0x1a, 0x1a, 0x22),
        HeaderForeground: new Rgb(0xff, 0xff, 0xff));

    public static Palette From(string? background, string? foreground, string? brand, string? brandForeground,
        string? header, string? headerForeground)
    {
        var d = Default;
        var used = false;
        (Rgb Back, Rgb Text) Pair(string? back, string? text, Rgb defaultBack, Rgb defaultText)
        {
            if (Rgb.TryParse(back) is { } b && Rgb.TryParse(text) is { } t && Contrast(t, b) >= MinContrast) return (b, t);
            used |= back is not null || text is not null;
            return (defaultBack, defaultText);
        }

        var main = Pair(background, foreground, d.Background, d.Foreground);
        var accent = Pair(brand, brandForeground, d.Brand, d.BrandForeground);
        var head = Pair(header, headerForeground, d.Header, d.HeaderForeground);
        return new Palette(main.Back, main.Text, accent.Back, accent.Text, head.Back, head.Text, used);
    }

    /// <summary>WCAG 2.x contrast ratio, 1 to 21.</summary>
    public static double Contrast(Rgb a, Rgb b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Rgb c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte v)
    {
        var s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
