using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Pkbx.Ipc;

namespace Pkbx.Agent.Shell;

/// <summary>
/// Draws the server's notices, one under the other: a <c>warning</c> as a bold line on the arena's
/// brand colour, an <c>info</c> in the foreground colour, each with its hint below. Text only, set
/// with <see cref="TextBlock.Text"/>: never markup, never a link (staff messages are plain text).
/// </summary>
internal sealed class NoticeList : StackPanel
{
    private readonly double _fontSize;

    public NoticeList(double fontSize, double maxWidth)
    {
        _fontSize = fontSize;
        MaxWidth = maxWidth;
        HorizontalAlignment = HorizontalAlignment.Center;
    }

    public void Show(IReadOnlyList<NoticeItem> notices, Look look)
    {
        Children.Clear();
        foreach (var n in notices)
        {
            var warning = n.Level == "warning";
            var lines = new StackPanel();
            lines.Children.Add(Line(n.Text, _fontSize, warning ? FontWeights.Bold : FontWeights.Normal,
                warning ? look.BrandForeground : look.Foreground));
            if (n.Hint is { } hint)
                lines.Children.Add(Line(hint, _fontSize * 0.8, FontWeights.Normal, warning ? look.BrandForeground : look.Foreground));
            Children.Add(new Border
            {
                Child = lines,
                Background = warning ? look.Brand : look.Background,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 8, 16, 8),
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
        Visibility = notices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static TextBlock Line(string text, double size, FontWeight weight, Brush color) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = color,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
    };
}
