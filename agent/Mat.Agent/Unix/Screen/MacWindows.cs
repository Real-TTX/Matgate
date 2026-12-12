using Matgate.Agent.Screen;

namespace Matgate.Agent.Unix.Screen;

// The windows of a Mac, as the window server lists them (front to back), with what the Dock would show:
// the windows of programs, not menus, the Dock or the menu bar. A minimised window is not on the screen; it is
// listed when the accessibility API says it is one of the program's minimised windows (windows on another
// desktop and of hidden programs are not). Bringing one to the front goes through the accessibility API as
// well - the permission "Accessibility" the mouse and the keys need anyway.
internal sealed unsafe class MacWindowList : IWindowList
{
    private const uint ListAll = 0;
    private const uint ListOne = 8;
    private const uint WithoutDesktop = 16;

    private static readonly nint KeyNumber = Mac.GraphicsConstant("kCGWindowNumber");
    private static readonly nint KeyLayer = Mac.GraphicsConstant("kCGWindowLayer");
    private static readonly nint KeyBounds = Mac.GraphicsConstant("kCGWindowBounds");
    private static readonly nint KeyPid = Mac.GraphicsConstant("kCGWindowOwnerPID");
    private static readonly nint KeyOwner = Mac.GraphicsConstant("kCGWindowOwnerName");
    private static readonly nint KeyName = Mac.GraphicsConstant("kCGWindowName");
    private static readonly nint KeyOnScreen = Mac.GraphicsConstant("kCGWindowIsOnscreen");
    private static readonly nint KeyAlpha = Mac.GraphicsConstant("kCGWindowAlpha");

    private readonly object _gate = new();

    private sealed record Window(long Id, int Pid, string App, string Title, bool OnScreen, CGRect Points);

    public IReadOnlyList<WindowInfo> List()
    {
        lock (_gate)
        {
            var own = Environment.ProcessId;
            var windows = Read(ListAll | WithoutDesktop, 0).Where(window => window.Pid != own).ToList();
            var minimised = Minimised(windows.Where(window => !window.OnScreen).Select(window => window.Pid).Distinct());
            var list = new List<WindowInfo>();
            var front = true;
            foreach (var window in windows)
            {
                if (!window.OnScreen && !minimised.Contains(window.Id))
                {
                    continue;
                }

                // The window server lists front to back: the first window on the screen is the one in front.
                list.Add(new WindowInfo(window.Id, window.Title.Length > 0 ? window.Title : window.App, window.App, window.OnScreen && front, !window.OnScreen));
                front &= !window.OnScreen;
            }

            return list;
        }
    }

    public WindowBounds? Bounds(long id)
    {
        lock (_gate)
        {
            var window = One(id);
            return window is { OnScreen: true } ? ToPixels(window.Points) : null;
        }
    }

    public bool Activate(long id)
    {
        lock (_gate)
        {
            var window = One(id) ?? Read(ListAll | WithoutDesktop, 0).FirstOrDefault(each => each.Id == id);
            if (window is null)
            {
                return false;
            }

            var app = Mac.AXUIElementCreateApplication(window.Pid);
            if (app == 0)
            {
                return false;
            }

            try
            {
                Mac.AXUIElementSetMessagingTimeout(app, 1);
                var element = Find(app, window);
                if (element != 0)
                {
                    try
                    {
                        using (var minimisedKey = new CfText("AXMinimized"))
                        {
                            if (Mac.AXUIElementCopyAttributeValue(element, minimisedKey, out var value) == 0 && value != 0)
                            {
                                var isMinimised = Mac.BoolOf(value) == true;
                                Mac.CFRelease(value);
                                if (isMinimised)
                                {
                                    Mac.AXUIElementSetAttributeValue(element, minimisedKey, Mac.False);
                                }
                            }
                        }

                        using (var raise = new CfText("AXRaise"))
                        {
                            Mac.AXUIElementPerformAction(element, raise);
                        }

                        using (var main = new CfText("AXMain"))
                        {
                            Mac.AXUIElementSetAttributeValue(element, main, Mac.True);
                        }
                    }
                    finally
                    {
                        Mac.CFRelease(element);
                    }
                }

                int frontmost;
                using (var key = new CfText("AXFrontmost"))
                {
                    frontmost = Mac.AXUIElementSetAttributeValue(app, key, Mac.True);
                }

                // And the way the Dock does it, for whatever the accessibility API did not reach.
                var pool = Mac.objc_autoreleasePoolPush();
                try
                {
                    System.Runtime.InteropServices.NativeLibrary.TryLoad(Mac.AppKit, out _);
                    var running = Mac.Call(Mac.objc_getClass("NSRunningApplication"), "runningApplicationWithProcessIdentifier:", window.Pid);
                    var activated = running != 0 && Mac.Yes(Mac.Call(running, "activateWithOptions:", 1 | 2));
                    return frontmost == 0 || activated;
                }
                finally
                {
                    Mac.objc_autoreleasePoolPop(pool);
                }
            }
            finally
            {
                Mac.CFRelease(app);
            }
        }
    }

    // What the probe says: the windows and where they are.
    public static IEnumerable<string> Describe()
    {
        var list = new MacWindowList();
        foreach (var window in list.List().Take(12))
        {
            var bounds = list.Bounds(window.Id);
            yield return $"window:   {window.Id} \"{window.Title}\" ({window.App})" + (window.Active ? " active" : "") + (window.Minimized ? " minimised" : "")
                + (bounds is { } at ? $" {at.Width}x{at.Height} at {at.Left},{at.Top}" : "");
        }
    }

    private static Window? One(long id) => id is > 0 and <= uint.MaxValue
        ? Read(ListOne, (uint)id).FirstOrDefault(window => window.Id == id)
        : null;

    // The window server's list, without what is no program's window: menus, the menu bar, the Dock (other
    // layers than 0), see-through and tiny ones, and nameless windows that are not on the screen.
    private static List<Window> Read(uint option, uint relativeTo)
    {
        var list = new List<Window>();
        var array = Mac.CGWindowListCopyWindowInfo(option, relativeTo);
        if (array == 0)
        {
            return list;
        }

        try
        {
            var count = Mac.CFArrayGetCount(array);
            for (nint index = 0; index < count; index++)
            {
                var entry = Mac.CFArrayGetValueAtIndex(array, index);
                var id = Mac.LongOf(Mac.CFDictionaryGetValue(entry, KeyNumber)) ?? 0;
                var layer = Mac.LongOf(Mac.CFDictionaryGetValue(entry, KeyLayer)) ?? -1;
                var alpha = Mac.DoubleOf(Mac.CFDictionaryGetValue(entry, KeyAlpha)) ?? 1;
                var app = Mac.StringOf(Mac.CFDictionaryGetValue(entry, KeyOwner)) ?? "";
                var title = Mac.StringOf(Mac.CFDictionaryGetValue(entry, KeyName)) ?? "";
                var onScreen = Mac.BoolOf(Mac.CFDictionaryGetValue(entry, KeyOnScreen)) ?? false;
                var pid = (int)(Mac.LongOf(Mac.CFDictionaryGetValue(entry, KeyPid)) ?? 0);
                var boundsEntry = Mac.CFDictionaryGetValue(entry, KeyBounds);
                if (id <= 0 || layer != 0 || alpha <= 0 || app.Length == 0 || pid <= 0 || boundsEntry == 0
                    || Mac.CGRectMakeWithDictionaryRepresentation(boundsEntry, out var points) == 0
                    || points.Width < 40 || points.Height < 40 || (!onScreen && title.Length == 0))
                {
                    continue;
                }

                list.Add(new Window(id, pid, app, title, onScreen, points));
            }
        }
        finally
        {
            Mac.CFRelease(array);
        }

        return list;
    }

    // Which windows of these programs the accessibility API calls minimised (empty without the permission).
    private static HashSet<long> Minimised(IEnumerable<int> programs)
    {
        var found = new HashSet<long>();
        if (!Mac.Trusted(ask: false))
        {
            return found;
        }

        using var windowsKey = new CfText("AXWindows");
        using var minimisedKey = new CfText("AXMinimized");
        foreach (var pid in programs)
        {
            var app = Mac.AXUIElementCreateApplication(pid);
            if (app == 0)
            {
                continue;
            }

            try
            {
                Mac.AXUIElementSetMessagingTimeout(app, 0.5f);
                if (Mac.AXUIElementCopyAttributeValue(app, windowsKey, out var windows) != 0 || windows == 0)
                {
                    continue;
                }

                try
                {
                    var count = Mac.CFArrayGetCount(windows);
                    for (nint index = 0; index < count; index++)
                    {
                        var element = Mac.CFArrayGetValueAtIndex(windows, index);
                        if (Mac.AXUIElementCopyAttributeValue(element, minimisedKey, out var value) != 0 || value == 0)
                        {
                            continue;
                        }

                        var isMinimised = Mac.BoolOf(value) == true;
                        Mac.CFRelease(value);
                        if (isMinimised && Mac.WindowOf(element) is var number and not 0)
                        {
                            found.Add(number);
                        }
                    }
                }
                finally
                {
                    Mac.CFRelease(windows);
                }
            }
            finally
            {
                Mac.CFRelease(app);
            }
        }

        return found;
    }

    // The accessibility API's element of a window (retained): by its number where macOS says it, otherwise by
    // its title, otherwise the program's first window.
    private static nint Find(nint app, Window window)
    {
        using var windowsKey = new CfText("AXWindows");
        using var titleKey = new CfText("AXTitle");
        if (Mac.AXUIElementCopyAttributeValue(app, windowsKey, out var windows) != 0 || windows == 0)
        {
            return 0;
        }

        try
        {
            var count = Mac.CFArrayGetCount(windows);
            nint byTitle = 0;
            for (nint index = 0; index < count; index++)
            {
                var element = Mac.CFArrayGetValueAtIndex(windows, index);
                if (Mac.WindowOf(element) == window.Id)
                {
                    return Mac.CFRetain(element);
                }

                if (byTitle == 0 && window.Title.Length > 0 && Mac.AXUIElementCopyAttributeValue(element, titleKey, out var title) == 0 && title != 0)
                {
                    if (Mac.StringOf(title) == window.Title)
                    {
                        byTitle = element;
                    }

                    Mac.CFRelease(title);
                }
            }

            return byTitle != 0 ? Mac.CFRetain(byTitle) : count > 0 ? Mac.CFRetain(Mac.CFArrayGetValueAtIndex(windows, 0)) : 0;
        }
        finally
        {
            Mac.CFRelease(windows);
        }
    }

    // From the points macOS places windows in to the pixels of the desktop's picture, by the monitor the
    // window's middle is on.
    private static WindowBounds ToPixels(CGRect points)
    {
        var monitors = MacMonitors.List();
        var middleX = points.X + points.Width / 2;
        var middleY = points.Y + points.Height / 2;
        var monitor = monitors.FirstOrDefault(each => middleX >= each.Points.X && middleY >= each.Points.Y
            && middleX < each.Points.X + each.Points.Width && middleY < each.Points.Y + each.Points.Height) ?? monitors[0];
        return new WindowBounds(
            monitor.Info.Left + (int)Math.Round((points.X - monitor.Points.X) * monitor.Scale),
            monitor.Info.Top + (int)Math.Round((points.Y - monitor.Points.Y) * monitor.Scale),
            (int)Math.Round(points.Width * monitor.Scale),
            (int)Math.Round(points.Height * monitor.Scale));
    }

    // A CFString for as long as it is used.
    private readonly struct CfText(string text) : IDisposable
    {
        private readonly nint _value = Mac.Text(text);

        public static implicit operator nint(CfText text) => text._value;

        public void Dispose()
        {
            if (_value != 0)
            {
                Mac.CFRelease(_value);
            }
        }
    }
}
