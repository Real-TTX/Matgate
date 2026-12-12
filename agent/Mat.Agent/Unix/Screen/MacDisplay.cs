using Matgate.Agent.Screen;

namespace Matgate.Agent.Unix.Screen;

// A Mac's monitor in another of its modes - what "automatic" asks for, as on Windows: the largest mode that
// fits into the viewer's window. A mode is a size in pixels and a size in points; a Retina mode has twice as
// many pixels as points, so the same pixels come as a large or as a small desktop. Of the modes with the
// pixels asked for, the one as large as what the monitor was set to before is taken, so the desktop keeps the
// size of its text. The change belongs to this process: macOS puts the mode back when the process ends (and
// when Restore asks for what is set in the system's settings).
internal sealed unsafe class MacDisplay : IDisplayControl
{
    // Changed by Apply and Restore: whoever keeps a list of the monitors makes a new one.
    public static int Changes;

    // The mode each monitor had before it was changed here.
    private readonly Dictionary<uint, Mode> _saved = [];

    private readonly record struct Mode(nint Handle, int Width, int Height, int PointWidth, int PointHeight, double Refresh, bool Usable)
    {
        public double Scale => PointWidth > 0 ? (double)Width / PointWidth : 1;
    }

    public IReadOnlyList<(int Width, int Height)> Modes(MonitorInfo monitor)
    {
        var id = IdOf(monitor);
        var sizes = WithModes(id, modes => modes
            .Where(mode => mode.Usable && mode.Width >= 800 && mode.Height >= 600)
            .Select(mode => (mode.Width, mode.Height))
            .ToHashSet());
        sizes.Add((monitor.Width, monitor.Height));
        return sizes.OrderByDescending(size => size.Width).ThenByDescending(size => size.Height).ToList();
    }

    public (int Width, int Height) Saved(MonitorInfo monitor)
    {
        if (_saved.TryGetValue(IdOf(monitor), out var saved))
        {
            return (saved.Width, saved.Height);
        }

        return Current(IdOf(monitor)) is { } now ? (now.Width, now.Height) : (monitor.Width, monitor.Height);
    }

    public bool Apply(MonitorInfo monitor, int width, int height)
    {
        var id = IdOf(monitor);
        if (Current(id) is not { } now)
        {
            return false;
        }

        if (!_saved.TryGetValue(id, out var saved))
        {
            saved = now;
        }

        var status = WithModes(id, modes =>
        {
            var candidates = modes.Where(mode => mode.Usable && mode.Width == width && mode.Height == height).ToList();
            if (candidates.Count == 0)
            {
                return -1;
            }

            var chosen = candidates
                .OrderBy(mode => Math.Abs(mode.Scale - saved.Scale))
                .ThenBy(mode => Math.Abs(mode.Refresh - now.Refresh))
                .ThenByDescending(mode => mode.Refresh)
                .First();
            return Mac.CGDisplaySetDisplayMode(id, chosen.Handle, 0);
        });
        if (status != 0)
        {
            AgentLog.Write($"Screen: macOS did not switch display {id} to {width}x{height} ({status}).");
            return false;
        }

        _saved[id] = saved;
        Interlocked.Increment(ref Changes);
        return true;
    }

    public void Restore(MonitorInfo monitor)
    {
        if (_saved.Remove(IdOf(monitor)))
        {
            // What the person set in the system's settings, for every monitor.
            Mac.CGRestorePermanentDisplayConfiguration();
            Interlocked.Increment(ref Changes);
        }
    }

    // What the probe says: every mode a monitor has, and which one it is in.
    public static IEnumerable<string> Describe(uint id)
    {
        var now = Current(id);
        return WithModes(id, modes => modes
            .Where(mode => mode.Usable)
            .OrderByDescending(mode => mode.Width).ThenByDescending(mode => mode.Height).ThenBy(mode => mode.Scale)
            .Select(mode => $"{mode.Width}x{mode.Height}" + (mode.Scale > 1.5 ? " (Retina)" : "") + (now is { } current && current.Width == mode.Width && current.Height == mode.Height && current.PointWidth == mode.PointWidth ? " (now)" : ""))
            .Distinct()
            .ToList());
    }

    private static uint IdOf(MonitorInfo monitor)
    {
        var monitors = MacMonitors.List();
        return monitors.FirstOrDefault(each => each.Info.Index == monitor.Index)?.Id ?? monitors[0].Id;
    }

    private static Mode? Current(uint id)
    {
        var mode = Mac.CGDisplayCopyDisplayMode(id);
        if (mode == 0)
        {
            return null;
        }

        try
        {
            return Read(mode);
        }
        finally
        {
            Mac.CGDisplayModeRelease(mode);
        }
    }

    // The monitor's modes, Retina ones included, while the list that holds them is alive.
    private static T WithModes<T>(uint id, Func<List<Mode>, T> use)
    {
        var key = Mac.GraphicsConstant("kCGDisplayShowDuplicateLowResolutionModes");
        var options = key == 0 ? 0 : Mac.Dictionary(key, Mac.True);
        var array = Mac.CGDisplayCopyAllDisplayModes(id, options);
        if (options != 0)
        {
            Mac.CFRelease(options);
        }

        try
        {
            var modes = new List<Mode>();
            var count = array == 0 ? 0 : Mac.CFArrayGetCount(array);
            for (nint index = 0; index < count; index++)
            {
                modes.Add(Read(Mac.CFArrayGetValueAtIndex(array, index)));
            }

            return use(modes);
        }
        finally
        {
            if (array != 0)
            {
                Mac.CFRelease(array);
            }
        }
    }

    private static Mode Read(nint mode) => new(
        mode,
        (int)Mac.CGDisplayModeGetPixelWidth(mode),
        (int)Mac.CGDisplayModeGetPixelHeight(mode),
        (int)Mac.CGDisplayModeGetWidth(mode),
        (int)Mac.CGDisplayModeGetHeight(mode),
        Mac.CGDisplayModeGetRefreshRate(mode),
        Mac.CGDisplayModeIsUsableForDesktopGUI(mode) != 0);
}
