using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Pkbx.Ipc;

namespace Pkbx.Agent.Shell;

/// <summary>
/// The player's desktop during a session: the arena's games (only those this PC can start), the
/// time left, and buttons to ask for more time or end the session. It holds no logic: it raises
/// what the player picked.
/// </summary>
internal sealed class LauncherWindow : Window
{
    private readonly TextBlock _title = new() { FontSize = 36, FontWeight = FontWeights.Bold };
    private readonly TextBlock _station = new() { FontSize = 20, Margin = new Thickness(0, 4, 0, 0) };
    private readonly WrapPanel _games = new() { Margin = new Thickness(0, 24, 0, 0) };
    private readonly TextBlock _noGames = new() { FontSize = 22, Text = "No hay juegos disponibles en esta estación.", Margin = new Thickness(0, 24, 0, 0) };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 32, 0, 0) };
    private Look? _look;
    private bool _closing;

    public LauncherWindow()
    {
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        var stack = new StackPanel { Margin = new Thickness(48) };
        stack.Children.Add(_title);
        stack.Children.Add(_station);
        stack.Children.Add(_games);
        stack.Children.Add(_noGames);
        stack.Children.Add(_actions);
        Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    public event Action<GameItem>? GamePicked;
    public event Action<int>? ExtendPicked;
    public event Action? StopPicked;

    public void Show(UiState state, Look look)
    {
        _look = look;
        Background = look.Background;
        Foreground = look.Foreground;
        FontFamily = look.Font;
        _title.Text = state.Title ?? look.ArenaName;
        _station.Text = state.StationLabel ?? "";

        _games.Children.Clear();
        foreach (var game in state.Games.Where(g => g.Launch is not null))
            _games.Children.Add(Button(game.Name, () => GamePicked?.Invoke(game), large: true));
        _noGames.Visibility = _games.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _actions.Children.Clear();
        foreach (var minutes in state.ExtendOptions)
            _actions.Children.Add(Button($"+{minutes} min", () => ExtendPicked?.Invoke(minutes)));
        if (state.SessionId is not null)
            _actions.Children.Add(Button("Terminar sesión", () => StopPicked?.Invoke()));

        if (!IsVisible) Show();
    }

    private Button Button(string text, Action onClick, bool large = false)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            Width = large ? 260 : double.NaN,
            Height = large ? 140 : 64,
            FontSize = large ? 24 : 20,
            Margin = new Thickness(0, 0, 16, 16),
            Padding = new Thickness(24, 8, 24, 8),
            Background = _look?.Brand,
            Foreground = _look?.BrandForeground,
            BorderThickness = new Thickness(0),
        };
        button.Click += (_, _) => onClick();
        return button;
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
