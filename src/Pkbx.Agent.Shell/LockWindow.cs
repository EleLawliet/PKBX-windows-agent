using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Pkbx.Ipc;

namespace Pkbx.Agent.Shell;

/// <summary>
/// Covers one monitor while the station is locked. The primary one shows the arena's brand, the
/// server's message and the check-in QR (at least 400 px), the pairing code, or "see staff"; the
/// others show the brand and the message. Every monitor lists the server's notices under the message
/// (staff messages show with or without a session). It cannot be closed by the player.
/// </summary>
internal sealed class LockWindow : Window
{
    private const double QrSide = 440;

    private readonly bool _primary;
    private readonly System.Drawing.Rectangle _bounds;
    private readonly TextBlock _arena = new() { FontSize = 28, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _station = new() { FontSize = 22, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 0, 0) };
    private readonly TextBlock _offline = new() { FontSize = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 0, 0), Text = "Sin conexión" };
    private readonly TextBlock _title = new() { FontSize = 56, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _body = new() { FontSize = 28, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
    private readonly TextBlock _code = new() { FontSize = 120, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Consolas"), TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 40, 0, 0) };
    private readonly Image _qr = new() { Width = QrSide, Height = QrSide, Margin = new Thickness(0, 40, 0, 0) };
    private readonly Border _header = new() { Padding = new Thickness(32, 20, 32, 20) };
    private readonly NoticeList _notices = new(fontSize: 26, maxWidth: 1000) { Margin = new Thickness(0, 24, 0, 0) };
    private string? _qrText;
    private bool _closing;

    public LockWindow(System.Drawing.Rectangle bounds, bool primary)
    {
        _bounds = bounds;
        _primary = primary;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.NearestNeighbor);

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal };
        headerRow.Children.Add(_arena);
        headerRow.Children.Add(_station);
        headerRow.Children.Add(_offline);
        _header.Child = headerRow;

        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 1400 };
        center.Children.Add(_title);
        center.Children.Add(_body);
        center.Children.Add(_notices);
        if (_primary)
        {
            center.Children.Add(_code);
            center.Children.Add(_qr);
        }

        var root = new DockPanel();
        DockPanel.SetDock(_header, Dock.Top);
        root.Children.Add(_header);
        root.Children.Add(center);
        Content = root;

        SourceInitialized += (_, _) => Native.CoverMonitor(this, _bounds);
    }

    public void Show(UiState state, Look look)
    {
        Background = look.Background;
        Foreground = look.Foreground;
        FontFamily = look.Font;
        _header.Background = look.Header;
        _arena.Foreground = _station.Foreground = _offline.Foreground = look.HeaderForeground;
        _arena.Text = look.ArenaName;
        _station.Text = state.StationLabel ?? "";
        _offline.Visibility = state.Online ? Visibility.Collapsed : Visibility.Visible;

        _title.Text = state.Title ?? "";
        _body.Text = state.Body ?? "";
        _body.Visibility = string.IsNullOrEmpty(state.Body) ? Visibility.Collapsed : Visibility.Visible;
        _notices.Show(state.Notices, look);

        if (_primary)
        {
            _code.Text = state.PairingCode ?? "";
            _code.Foreground = look.Foreground;
            _code.Visibility = state.PairingCode is null ? Visibility.Collapsed : Visibility.Visible;

            var qrText = state.Qr is { } qr ? qr.Url ?? qr.Token : null;
            if (qrText != _qrText)
            {
                _qr.Source = qrText is null ? null : QrImage.Render(qrText);
                _qrText = qrText;
            }
            _qr.Visibility = qrText is null ? Visibility.Collapsed : Visibility.Visible;
        }

        if (!IsVisible) Show();
        Native.CoverMonitor(this, _bounds);
    }

    /// <summary>Closes for good (monitor removed, shell exiting).</summary>
    public void Retire()
    {
        _closing = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !_closing; // Alt+F4 does nothing
        base.OnClosing(e);
    }
}
