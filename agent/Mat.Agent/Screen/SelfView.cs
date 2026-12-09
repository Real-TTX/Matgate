namespace Matgate.Agent.Screen;

// The viewer sits at the PC it shows (docs/thixdesk-plan.md, Desk-API "Selbstansicht"): its picture shows itself, a move of its mouse moves the very pointer the person moves, and "auto"
// makes the monitor smaller with every change. The viewer put a random mark into its window's title (ScreenFrames.SelfMark); a window of this desktop with that title is the viewer.
public static class SelfView
{
    public sealed record Found(long Window, WindowBounds? Bounds, int Monitor);

    // The viewer's window, or null when no window carries the mark.
    public static Found? Find(IWindowList windows, string mark, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!Mat.Remote.Contracts.Desk.ScreenFrames.IsMark(mark))
        {
            return null;
        }

        foreach (var window in windows.List())
        {
            if (window.Title.Contains(mark, StringComparison.Ordinal))
            {
                var bounds = windows.Bounds(window.Id);
                return new Found(window.Id, bounds, bounds is { } where ? MonitorOf(where, monitors) : -1);
            }
        }

        return null;
    }

    // The monitor a window is on: the one with its centre, else the one it covers most; -1 when none.
    public static int MonitorOf(WindowBounds bounds, IReadOnlyList<MonitorInfo> monitors)
    {
        var x = bounds.Left + bounds.Width / 2;
        var y = bounds.Top + bounds.Height / 2;
        foreach (var monitor in monitors)
        {
            if (x >= monitor.Left && x < monitor.Left + monitor.Width && y >= monitor.Top && y < monitor.Top + monitor.Height)
            {
                return monitor.Index;
            }
        }

        var best = -1;
        var most = 0L;
        foreach (var monitor in monitors)
        {
            var width = Math.Min(bounds.Left + bounds.Width, monitor.Left + monitor.Width) - Math.Max(bounds.Left, monitor.Left);
            var height = Math.Min(bounds.Top + bounds.Height, monitor.Top + monitor.Height) - Math.Max(bounds.Top, monitor.Top);
            if (width > 0 && height > 0 && (long)width * height > most)
            {
                most = (long)width * height;
                best = monitor.Index;
            }
        }

        return best;
    }

    // The monitor to show by default: the primary one (not the first a graphics card lists); 0 when none says it is.
    public static int Primary(IReadOnlyList<MonitorInfo> monitors) =>
        monitors.FirstOrDefault(monitor => monitor.Primary)?.Index ?? (monitors.Count > 0 ? monitors[0].Index : 0);

    // Another monitor than the viewer's to show: the primary when the viewer is not on it, else the first other one; null when there is none.
    public static int? Elsewhere(IReadOnlyList<MonitorInfo> monitors, int viewerMonitor)
    {
        var others = monitors.Where(monitor => monitor.Index != viewerMonitor).ToList();
        return others.Count == 0 ? null : (others.FirstOrDefault(monitor => monitor.Primary) ?? others[0]).Index;
    }

    // A move of the viewer's mouse in a picture of `pictureWidth` x `pictureHeight` (w/h of the move), on a picture that is `width` x `height` now: scaled to it, kept inside.
    public static (int X, int Y) Scale(int x, int y, int pictureWidth, int pictureHeight, int width, int height)
    {
        if (pictureWidth > 0 && pictureHeight > 0 && (pictureWidth != width || pictureHeight != height))
        {
            x = (int)Math.Round((double)x * width / pictureWidth);
            y = (int)Math.Round((double)y * height / pictureHeight);
        }

        return (Math.Clamp(x, 0, Math.Max(0, width - 1)), Math.Clamp(y, 0, Math.Max(0, height - 1)));
    }

    // What a list of monitors looks like, to see that it changed (a monitor came or went, or changed its resolution or place).
    public static string Fingerprint(IReadOnlyList<MonitorInfo> monitors) =>
        string.Join(";", monitors.Select(monitor => $"{monitor.Index}:{monitor.Name}:{monitor.Left},{monitor.Top},{monitor.Width}x{monitor.Height}:{(monitor.Primary ? 1 : 0)}"));
}
