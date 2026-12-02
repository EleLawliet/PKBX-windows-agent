using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Pkbx.Agent.Shell.Rules;
using Pkbx.Ipc;
using QRCoder;

namespace Pkbx.Agent.Shell;

/// <summary>The arena's look as WPF brushes and fonts, through <see cref="Palette"/> so it is always readable.</summary>
internal sealed class Look
{
    private Look(Palette palette, FontFamily font, string arenaName)
    {
        Palette = palette;
        Font = font;
        ArenaName = arenaName;
    }

    public Palette Palette { get; }
    public FontFamily Font { get; }
    public string ArenaName { get; }

    public Brush Background => Solid(Palette.Background);
    public Brush Foreground => Solid(Palette.Foreground);
    public Brush Brand => Solid(Palette.Brand);
    public Brush BrandForeground => Solid(Palette.BrandForeground);
    public Brush Header => Solid(Palette.Header);
    public Brush HeaderForeground => Solid(Palette.HeaderForeground);

    public static Look From(BrandInfo? brand) => brand is null
        ? new Look(Palette.Default, new FontFamily("Segoe UI"), "PKBX")
        : new Look(
            Palette.From(brand.Background, brand.Foreground, brand.Brand, brand.BrandForeground, brand.Header, brand.HeaderForeground),
            new FontFamily(string.IsNullOrWhiteSpace(brand.Font) ? "Segoe UI" : brand.Font + ", Segoe UI"),
            brand.Name);

    private static SolidColorBrush Solid(Rgb c)
    {
        var brush = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }
}

internal static class QrImage
{
    /// <summary>Black on white with a quiet zone, whatever the brand: phones must read it.</summary>
    public static BitmapImage Render(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(20);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }
}
