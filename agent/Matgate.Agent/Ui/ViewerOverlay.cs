using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Matgate.Agent.Setup;
using AvaloniaScreen = Avalonia.Platform.Screen;

namespace Matgate.Agent.Ui;

// What the person at a PC sees while somebody looks at it through a device that an app or a QuickDesk session set up (docs/thixdesk-plan.md, step 11 B): a red frame around every screen and a bar
// on top - "Anna sieht diesen PC" / "Anna steuert diesen PC", under it "Fernwartung durch Anna Support (Support Schmoldt IT)". A device like that is reached without anybody being asked, so the
// person who happens to sit at it must be able to see that it is happening. It lives in the tray program (the one in the signed-in person's session - the agent itself, a service, can show
// nothing) and follows the agent's status (AgentStatus.Snapshot: Desk, Viewed, Viewer, Controls). The frame is four thin windows (one per edge), so that nothing but the edges is covered; the
// bar is one more. All of them stay on top and out of the task bar, cannot be closed with Alt+F4 and are taken down when the session ends.
internal sealed class ViewerOverlay
{
    // The width of the frame in device-independent pixels.
    public const double Thickness = 6;

    private const double BarWidth = 640;
    private const double BarHeight = 56;

    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#C62828"));
    private static readonly IBrush OnRed = Brushes.White;

    private readonly Func<IReadOnlyList<AvaloniaScreen>>? _screens;
    private readonly List<Window> _windows = [];
    private TextBlock? _text;
    private TextBlock? _detail;
    private bool _hiding;

    // screens: the screens of this computer (tests give their own); null = asked from a window of its own.
    public ViewerOverlay(Func<IReadOnlyList<AvaloniaScreen>>? screens = null)
    {
        _screens = screens;
    }

    public bool IsShown => _windows.Count > 0;

    // True when every window of the frame and the bar is still up (somebody may have closed one: they refuse that, but it is checked, not assumed).
    public bool IsComplete => IsShown && _windows.All(window => window.IsVisible);

    // The windows that are up (tests): four per screen and the bar.
    public IReadOnlyList<Window> Windows => _windows;

    public string? BarText => _text?.Text;

    public string? DetailText => _detail?.Text;

    // "Anna sieht diesen PC" / "Anna steuert diesen PC"; without a name "Jemand ...".
    public static string Describe(string? viewer, bool controls)
    {
        var who = string.IsNullOrWhiteSpace(viewer) ? "Jemand" : viewer.Trim();
        return controls ? $"{who} steuert diesen PC" : $"{who} sieht diesen PC";
    }

    // "Fernwartung durch Anna Support (Support Schmoldt IT)"; null when nothing is known of who set it up.
    public static string? DescribeOrigin(string? supporter, string? serverName)
    {
        if (string.IsNullOrWhiteSpace(supporter))
        {
            return null;
        }

        return $"Fernwartung durch {supporter.Trim()}" + (string.IsNullOrWhiteSpace(serverName) ? "" : $" ({serverName.Trim()})");
    }

    // Follows the agent's status: up while a device that is shared is looked at, down otherwise.
    public void Update(AgentStatus.Snapshot? status)
    {
        if (status is not { Desk: true, Viewed: true })
        {
            if (IsShown)
            {
                Hide();
            }

            return;
        }

        var text = Describe(status.Viewer, status.Controls);
        var detail = DescribeOrigin(status.Supporter, status.ServerName);
        if (IsShown && !IsComplete)
        {
            Hide();
        }

        if (IsShown)
        {
            _text!.Text = text;
            _detail!.Text = detail ?? "";
            _detail.IsVisible = detail is not null;
            return;
        }

        Show(text, detail);
    }

    public void Show(string text, string? detail)
    {
        var screens = ScreensNow();
        var rectangles = screens.Count > 0
            ? screens.Select(screen => (screen.Bounds, screen.Scaling, screen.IsPrimary)).ToList()
            : [(new PixelRect(0, 0, 1280, 800), 1.0, true)];
        foreach (var (bounds, scaling, primary) in rectangles)
        {
            var thickness = Math.Max(2, (int)Math.Round(Thickness * scaling));
            AddEdge(new PixelRect(bounds.X, bounds.Y, bounds.Width, thickness), scaling);
            AddEdge(new PixelRect(bounds.X, bounds.Bottom - thickness, bounds.Width, thickness), scaling);
            AddEdge(new PixelRect(bounds.X, bounds.Y + thickness, thickness, bounds.Height - (2 * thickness)), scaling);
            AddEdge(new PixelRect(bounds.Right - thickness, bounds.Y + thickness, thickness, bounds.Height - (2 * thickness)), scaling);
            if (primary || screens.Count == 0)
            {
                AddBar(bounds, scaling, text, detail);
            }
        }

        if (_text is null && rectangles.Count > 0)
        {
            var first = rectangles[0];
            AddBar(first.Bounds, first.Scaling, text, detail);
        }
    }

    public void Hide()
    {
        _hiding = true;
        try
        {
            foreach (var window in _windows)
            {
                window.Close();
            }
        }
        finally
        {
            _hiding = false;
        }

        _windows.Clear();
        _text = null;
        _detail = null;
    }

    // The screens of this computer: the ones given, or those a window of ours says (a tray program has no window to ask).
    private IReadOnlyList<AvaloniaScreen> ScreensNow()
    {
        if (_screens is not null)
        {
            return _screens();
        }

        var probe = new Window { Width = 1, Height = 1, SystemDecorations = SystemDecorations.None, ShowInTaskbar = false, ShowActivated = false, Opacity = 0, Focusable = false };
        try
        {
            probe.Show();
            return probe.Screens.All;
        }
        finally
        {
            probe.Close();
        }
    }

    private Window NewOverlayWindow(PixelRect area, double scaling)
    {
        var window = new Window
        {
            SystemDecorations = SystemDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            CanResize = false,
            Focusable = false,
            Position = area.Position,
            Width = area.Width / scaling,
            Height = area.Height / scaling,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Title = AgentInstall.ProductName,
            Background = Red,
        };

        // Whoever looks steers the mouse and the keys: the frame and the bar must not be closable by them (Alt+F4). Only Hide() takes them down - not on shutdown of the program or of Windows, which go through.
        window.Closing += (_, e) =>
        {
            if (!_hiding && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
            }
        };
        _windows.Add(window);
        return window;
    }

    private void AddEdge(PixelRect area, double scaling)
    {
        var window = NewOverlayWindow(area, scaling);
        window.MinWidth = 0;
        window.MinHeight = 0;
        window.Show();
    }

    private void AddBar(PixelRect screen, double scaling, string text, string? detail)
    {
        var width = (int)Math.Round(BarWidth * scaling);
        var height = (int)Math.Round(BarHeight * scaling);
        var area = new PixelRect(screen.X + ((screen.Width - width) / 2), screen.Y + (int)Math.Round(Thickness * scaling), width, height);
        var window = NewOverlayWindow(area, scaling);
        _text = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 15, Foreground = OnRed, TextTrimming = TextTrimming.CharacterEllipsis };
        _detail = new TextBlock { Text = detail ?? "", FontSize = 12, Foreground = OnRed, TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = detail is not null };
        window.Content = new Border
        {
            Padding = new Thickness(16, 0),
            Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Children = { _text, _detail } },
        };
        window.Show();
    }
}
