namespace Matgate.Agent.Overlay;

// A rectangle of the desktop in physical pixels (the agent and the apps are per-monitor DPI aware).
public readonly record struct OverlayRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public long Area => (long)Math.Max(0, Width) * Math.Max(0, Height);

    public OverlayRect Intersect(OverlayRect other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new OverlayRect(left, top, right - left, bottom - top) : default;
    }
}

// A monitor as the overlay sees it: where it is (physical pixels), its scale (1.0 = 96 dpi) and whether it is the primary one.
public sealed record OverlayScreen(OverlayRect Bounds, double Scaling, bool Primary);

public enum OverlayPart
{
    Top,
    Bottom,
    Left,
    Right,
    Bar,
    Hint,
}

public sealed record OverlayPiece(OverlayPart Part, OverlayRect Area, double Scaling);

// Where the notice "Somebody looks at this PC" goes (Matgate's ViewerOverlay, ThixDesk's and QuickDesk's SessionOverlay - one calculation for all of them, docs/thixdesk-plan.md
// "Hinweis am PC"): a red frame around the monitor that is shown and the bar on it; every other monitor gets at most a small hint. All of it in physical pixels, worked out from
// the monitors as they are NOW - whoever draws it works it out again whenever the monitors change (Fingerprint), so nothing stays behind at an old size or on another monitor.
public static class OverlayLayout
{
    // The frame: 6 device-independent pixels, between 2 and 12 physical ones whatever the scale.
    public const double Thickness = 6;
    public const int MinThickness = 2;
    public const int MaxThickness = 12;

    // The bar: 640 x 56 device-independent pixels, but never wider than 40 % of its monitor nor higher than 8 % of it (at least 32 px) - a monitor turned down to 800 x 600 does not
    // get a bar across most of it.
    public const double BarWidth = 640;
    public const double BarHeight = 56;
    public const double BarShare = 0.4;
    public const double BarHeightShare = 0.08;

    // The hint on the other monitors: a small tag at the top.
    public const double HintWidth = 260;
    public const double HintHeight = 28;
    public const double HintShare = 0.3;

    public static int Frame(double scaling) => Math.Clamp((int)Math.Round(Thickness * scaling), MinThickness, MaxThickness);

    public static OverlayRect Bar(OverlayRect screen, double scaling, double width = BarWidth, double height = BarHeight)
    {
        var w = (int)Math.Min(Math.Round(width * scaling), Math.Floor(screen.Width * BarShare));
        var h = (int)Math.Min(Math.Round(height * scaling), Math.Max(32, Math.Floor(screen.Height * BarHeightShare)));
        return new OverlayRect(screen.X + ((screen.Width - w) / 2), screen.Y + Frame(scaling), Math.Max(1, w), Math.Max(1, h));
    }

    public static OverlayRect Hint(OverlayRect screen, double scaling)
    {
        var w = (int)Math.Min(Math.Round(HintWidth * scaling), Math.Floor(screen.Width * HintShare));
        var h = (int)Math.Min(Math.Round(HintHeight * scaling), Math.Max(20, Math.Floor(screen.Height * 0.05)));
        return new OverlayRect(screen.X + ((screen.Width - w) / 2), screen.Y, Math.Max(1, w), Math.Max(1, h));
    }

    // The monitor that is shown: the one whose place matches `captured` best (the agent's snapshot says it); without that the primary one; without that the first.
    public static OverlayScreen? Shown(IReadOnlyList<OverlayScreen> screens, OverlayRect? captured)
    {
        if (screens.Count == 0)
        {
            return null;
        }

        if (captured is { Width: > 0, Height: > 0 } where)
        {
            var best = screens.OrderByDescending(screen => screen.Bounds.Intersect(where).Area).First();
            if (best.Bounds.Intersect(where).Area > 0)
            {
                return best;
            }
        }

        return screens.FirstOrDefault(screen => screen.Primary) ?? screens[0];
    }

    // Every window of the notice: the frame's four edges and the bar on the monitor that is shown, a hint on each other one (`hints` false: none). `barWidth`/`barHeight`: the bar's
    // wanted size in device-independent pixels (a program with a larger bar - ThixDesk's 900 x 58 - passes its own); the caps of Bar apply all the same.
    public static IReadOnlyList<OverlayPiece> Plan(IReadOnlyList<OverlayScreen> screens, OverlayRect? captured, bool hints = true, double barWidth = BarWidth, double barHeight = BarHeight)
    {
        var shown = Shown(screens, captured);
        if (shown is null)
        {
            return [];
        }

        var bounds = shown.Bounds;
        var thickness = Frame(shown.Scaling);
        var pieces = new List<OverlayPiece>
        {
            new(OverlayPart.Top, new OverlayRect(bounds.X, bounds.Y, bounds.Width, thickness), shown.Scaling),
            new(OverlayPart.Bottom, new OverlayRect(bounds.X, bounds.Bottom - thickness, bounds.Width, thickness), shown.Scaling),
            new(OverlayPart.Left, new OverlayRect(bounds.X, bounds.Y + thickness, thickness, Math.Max(1, bounds.Height - (2 * thickness))), shown.Scaling),
            new(OverlayPart.Right, new OverlayRect(bounds.Right - thickness, bounds.Y + thickness, thickness, Math.Max(1, bounds.Height - (2 * thickness))), shown.Scaling),
            new(OverlayPart.Bar, Bar(bounds, shown.Scaling, barWidth, barHeight), shown.Scaling),
        };
        if (hints)
        {
            pieces.AddRange(screens.Where(screen => !ReferenceEquals(screen, shown)).Select(screen => new OverlayPiece(OverlayPart.Hint, Hint(screen.Bounds, screen.Scaling), screen.Scaling)));
        }

        return pieces;
    }

    // What the monitors look like (place, size, scale, primary) - and which one is shown: when this changes, the notice is laid out again.
    public static string Fingerprint(IReadOnlyList<OverlayScreen> screens, OverlayRect? captured) =>
        string.Join(";", screens.Select(screen => $"{screen.Bounds.X},{screen.Bounds.Y},{screen.Bounds.Width}x{screen.Bounds.Height}@{screen.Scaling.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}{(screen.Primary ? "*" : "")}"))
        + "|" + (captured is { } where ? $"{where.X},{where.Y},{where.Width}x{where.Height}" : "-");
}
