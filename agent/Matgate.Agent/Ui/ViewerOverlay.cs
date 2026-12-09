using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Matgate.Agent.Overlay;
using Matgate.Agent.Setup;
using AvaloniaScreen = Avalonia.Platform.Screen;

namespace Matgate.Agent.Ui;

// What the person at a PC sees while somebody looks at it through a device that an app or a QuickDesk session set up (docs/thixdesk-plan.md, step 11 B): a red frame around the monitor
// that is shown and a bar on top of it - "Anna sieht diesen PC" / "Anna steuert diesen PC", under it "Fernwartung durch Anna Support (Support Schmoldt IT)"; every other monitor gets a small
// hint. A device like that is reached without anybody being asked, so the person who happens to sit at it must be able to see that it is happening. It lives in the tray program (the
// one in the signed-in person's session - the agent itself, a service, can show nothing) and follows the agent's status (AgentStatus.Snapshot: Desk, Viewed, Viewer, Controls, and
// the monitor shown). The frame is four thin windows (one per edge), so that nothing but the edges is covered; the bar is one more. All of them stay on top and out of the task bar,
// cannot be closed with Alt+F4, are left out of screen captures (a viewer at this PC would see them inside its own picture) and are taken down when the session ends.
// Where they go is OverlayLayout's (Mat.Agent, shared with ThixDesk): in physical pixels, from the monitors as they are now - laid out again whenever a monitor comes, goes,
// or changes its resolution, scale or place, or another monitor is shown.
internal sealed class ViewerOverlay
{
    // The width of the frame in device-independent pixels.
    public const double Thickness = OverlayLayout.Thickness;

    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#C62828"));
    private static readonly IBrush OnRed = Brushes.White;

    private readonly Func<IReadOnlyList<AvaloniaScreen>>? _screens;
    private readonly List<Window> _windows = [];
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private IDisposable? _watch;
    private TextBlock? _text;
    private TextBlock? _detail;
    // The words on the hints of the other monitors: they change with the bar's (watching -> steering and back).
    private readonly List<TextBlock> _hints = [];
    private bool _hiding;
    private string _fingerprint = "";
    private OverlayRect? _captured;
    private (string Text, string? Detail) _shownText;

    // screens: the screens of this computer (tests give their own); null = asked from a window of its own.
    public ViewerOverlay(Func<IReadOnlyList<AvaloniaScreen>>? screens = null)
    {
        _screens = screens;
        _settle.Tick += (_, _) =>
        {
            // The displays changed a moment ago and have settled: laid out again.
            _settle.Stop();
            Relayout();
        };
    }

    public bool IsShown => _windows.Count > 0;

    // True when every window of the frame and the bar is still up (somebody may have closed one: they refuse that, but it is checked, not assumed).
    public bool IsComplete => IsShown && _windows.All(window => window.IsVisible);

    // The windows that are up (tests): four edges and the bar on the monitor shown, a hint on every other.
    public IReadOnlyList<Window> Windows => _windows;

    public string? BarText => _text?.Text;

    public string? DetailText => _detail?.Text;

    // The words of every hint on the other monitors (tests).
    public IReadOnlyList<string?> HintTexts => _hints.Select(hint => hint.Text).ToList();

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

    // The monitor the snapshot says is shown, as a rectangle of the desktop; null when it does not say.
    public static OverlayRect? Captured(AgentStatus.Snapshot status) =>
        status.MonitorWidth > 0 && status.MonitorHeight > 0 ? new OverlayRect(status.MonitorLeft, status.MonitorTop, status.MonitorWidth, status.MonitorHeight) : null;

    // Follows the agent's status: up while a device that is shared is looked at, down otherwise; laid out again when the monitors or the monitor shown changed.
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
        var captured = Captured(status);
        if (IsShown && (!IsComplete || OverlayLayout.Fingerprint(ScreensOf(ScreensNow()), captured) != _fingerprint))
        {
            Hide();
        }

        if (IsShown)
        {
            _text!.Text = text;
            _detail!.Text = detail ?? "";
            _detail.IsVisible = detail is not null;
            foreach (var hint in _hints)
            {
                hint.Text = text;
            }

            _shownText = (text, detail);
            return;
        }

        Show(text, detail, captured);
    }

    public void Show(string text, string? detail) => Show(text, detail, _captured);

    public void Show(string text, string? detail, OverlayRect? captured)
    {
        _captured = captured;
        _shownText = (text, detail);
        var screens = ScreensOf(ScreensNow());
        if (screens.Count == 0)
        {
            screens = [new OverlayScreen(new OverlayRect(0, 0, 1280, 800), 1.0, true)];
        }

        _fingerprint = OverlayLayout.Fingerprint(screens, captured);
        foreach (var piece in OverlayLayout.Plan(screens, captured))
        {
            switch (piece.Part)
            {
                case OverlayPart.Bar:
                    AddBar(piece, text, detail);
                    break;
                case OverlayPart.Hint:
                    AddHint(piece, text);
                    break;
                default:
                    AddEdge(piece);
                    break;
            }
        }

        // Whatever changes the displays from now on lays the notice out again, a moment after it settled.
        _watch ??= OverlayWindows.WatchDisplays(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsShown)
            {
                _settle.Stop();
                _settle.Start();
            }
        }));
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
        _hints.Clear();
        _settle.Stop();
        _watch?.Dispose();
        _watch = null;
    }

    private void Relayout()
    {
        if (!IsShown)
        {
            return;
        }

        var (text, detail) = _shownText;
        Hide();
        Show(text, detail, _captured);
    }

    private static IReadOnlyList<OverlayScreen> ScreensOf(IReadOnlyList<AvaloniaScreen> screens) =>
        screens.Select(screen => new OverlayScreen(new OverlayRect(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height), screen.Scaling, screen.IsPrimary)).ToList();

    // The screens of this computer: the ones given, those a window of the notice knows, or those a window of ours says (a tray program has no window to ask).
    private IReadOnlyList<AvaloniaScreen> ScreensNow()
    {
        if (_screens is not null)
        {
            return _screens();
        }

        if (_windows.Count > 0)
        {
            return _windows[0].Screens.All;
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

    private Window NewOverlayWindow(OverlayPiece piece)
    {
        var area = piece.Area;
        var window = new Window
        {
            SystemDecorations = SystemDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            CanResize = false,
            Focusable = false,
            Position = new PixelPoint(area.X, area.Y),
            Width = area.Width / piece.Scaling,
            Height = area.Height / piece.Scaling,
            MinWidth = 0,
            MinHeight = 0,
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

        // Once shown: exactly onto its physical rectangle (the size in device-independent pixels above is only a first guess - a window is made with the scale of the monitor
        // it starts on), and out of every capture. Again when Windows gives it another scale (WM_DPICHANGED moves and sizes it by itself).
        void Fix()
        {
            if (window.TryGetPlatformHandle()?.Handle is { } handle and not 0)
            {
                OverlayWindows.Place(handle, area);
            }
        }

        window.Opened += (_, _) =>
        {
            Fix();
            if (window.TryGetPlatformHandle()?.Handle is { } handle and not 0)
            {
                OverlayWindows.ExcludeFromCapture(handle);
            }
        };
        window.ScalingChanged += (_, _) => Dispatcher.UIThread.Post(Fix);
        _windows.Add(window);
        return window;
    }

    private void AddEdge(OverlayPiece piece) => NewOverlayWindow(piece).Show();

    private void AddBar(OverlayPiece piece, string text, string? detail)
    {
        var window = NewOverlayWindow(piece);
        _text = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 15, Foreground = OnRed, TextTrimming = TextTrimming.CharacterEllipsis };
        _detail = new TextBlock { Text = detail ?? "", FontSize = 12, Foreground = OnRed, TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = detail is not null };
        window.Content = new Border
        {
            Padding = new Thickness(16, 0),
            Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Children = { _text, _detail } },
        };
        window.Show();
    }

    // The other monitors: the same words, small.
    private void AddHint(OverlayPiece piece, string text)
    {
        var window = NewOverlayWindow(piece);
        var words = new TextBlock { Text = text, FontSize = 11, Foreground = OnRed, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        _hints.Add(words);
        window.Content = new Border
        {
            Padding = new Thickness(8, 0),
            Child = words,
        };
        window.Show();
    }
}
