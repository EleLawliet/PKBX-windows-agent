using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Pkbx.Agent.Shell.Rules;
using Pkbx.Ipc;

namespace Pkbx.Agent.Shell;

/// <summary>
/// The countdown in the corner of the primary monitor during the last 5 minutes, or while the server
/// has notices, listed under it. Click-through and never focused, so it cannot get in the way of the
/// game (<see cref="OverlayPolicy"/>).
/// </summary>
internal sealed class OverlayWindow : Window
{
    private const double DimmedOpacity = 0.45;

    private readonly Border _box = new() { CornerRadius = new CornerRadius(12), Padding = new Thickness(24, 12, 24, 12) };
    private readonly TextBlock _time = new() { FontSize = 40, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _label = new() { FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly NoticeList _notices = new(fontSize: 18, maxWidth: 420);
    private IReadOnlyList<NoticeItem>? _shown;
    private bool _closing;

    public OverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;

        var stack = new StackPanel();
        stack.Children.Add(_time);
        stack.Children.Add(_label);
        _box.Child = stack;
        var root = new StackPanel();
        root.Children.Add(_box);
        root.Children.Add(_notices);
        Content = root;
        SourceInitialized += (_, _) => Native.MakeClickThrough(this);
    }

    public void Update(OverlayLook lookNow, TimeSpan remaining, string label, Look look, IReadOnlyList<NoticeItem> notices)
    {
        if (lookNow == OverlayLook.Hidden)
        {
            if (IsVisible) Hide();
            return;
        }
        _box.Background = look.Brand;
        _time.Foreground = _label.Foreground = look.BrandForeground;
        FontFamily = look.Font;
        _time.Text = OverlayPolicy.Format(remaining);
        _label.Text = label;
        if (!ReferenceEquals(notices, _shown))
        {
            _notices.Show(notices, look);
            _shown = notices;
        }
        Opacity = lookNow == OverlayLook.Full ? 1 : DimmedOpacity;
        if (!IsVisible) Show();
        // the notices change its size: keep it in the top right corner
        var area = SystemParameters.WorkArea;
        UpdateLayout();
        Left = area.Right - ActualWidth - 24;
        Top = area.Top + 24;
        Native.KeepOnTop(this);
    }

    public void Retire()
    {
        _closing = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !_closing;
        base.OnClosing(e);
    }
}
