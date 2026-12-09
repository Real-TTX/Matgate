using System.Runtime.InteropServices;

namespace Matgate.Agent.Overlay;

// What a notice window needs of Windows beyond what a UI toolkit gives (Matgate's ViewerOverlay and ThixDesk's/QuickDesk's SessionOverlay take it from here, by the window's handle):
//   - Place: exactly onto a rectangle of physical pixels, after the window is shown - a toolkit works in device-independent pixels with the scale of the monitor the window was
//     created on, which is wrong for a window on another monitor of another scale (and wrong again after a change of resolution);
//   - ExcludeFromCapture: left out of every screen capture (Windows 10 2004 and later; older ones simply capture it) - a viewer sitting at the PC would otherwise see the frame
//     inside the frame inside the frame;
//   - WatchDisplays: told when a monitor comes, goes or changes its resolution, so the notice can be laid out again (OverlayLayout.Plan).
// On other systems every call does nothing.
public static class OverlayWindows
{
    private static readonly IntPtr TopMost = new(-1);
    private const uint NoActivate = 0x0010;
    private const uint ShowWindow = 0x0040;
    private const uint NoOwnerZOrder = 0x0200;
    private const uint ExcludeFromCaptureAffinity = 0x00000011;

    // True when the window now covers exactly `area`.
    public static bool Place(nint window, OverlayRect area)
    {
        if (!OperatingSystem.IsWindows() || window == 0)
        {
            return false;
        }

        try
        {
            return SetWindowPos(window, TopMost, area.X, area.Y, area.Width, area.Height, NoActivate | ShowWindow | NoOwnerZOrder);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // True when Windows leaves the window out of captures; false (and nothing else happens) where it cannot.
    public static bool ExcludeFromCapture(nint window)
    {
        if (!OperatingSystem.IsWindows() || window == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            return false;
        }

        try
        {
            return SetWindowDisplayAffinity(window, ExcludeFromCaptureAffinity);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // Calls `changed` (on a thread of Windows' own) whenever the displays change; disposing the result stops it.
    public static IDisposable WatchDisplays(Action changed)
    {
#if AGENT_WINDOWS
        EventHandler handler = (_, _) => changed();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += handler;
        return new Unsubscribe(() => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= handler);
#else
        return new Nothing();
#endif
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class Unsubscribe(Action undo) : IDisposable
    {
        private Action? _undo = undo;

        public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
}
