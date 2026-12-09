using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Matgate.Agent.Screen;

// The monitor's resolution, as RDP adapts it to the window it is shown in. A real monitor only has the modes
// its driver offers, so "automatic" takes the largest one that fits the browser's picture area. The change is
// temporary: the viewer leaving puts the monitor back - on every way a session ends (DisplayRestore), and a
// marker file puts it back on the next start when the process could not (DisplayChangeMarker).
public interface IDisplayControl
{
    // Every size the monitor can be set to, largest first.
    IReadOnlyList<(int Width, int Height)> Modes(MonitorInfo monitor);

    // The size Windows has saved for it - what it returns to.
    (int Width, int Height) Saved(MonitorInfo monitor);

    bool Apply(MonitorInfo monitor, int width, int height);

    void Restore(MonitorInfo monitor);
}

public static class Resolution
{
    // "1920x1080" -> (1920, 1080)
    public static (int Width, int Height)? Parse(string? value)
    {
        var parts = (value ?? "").Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out var width) && int.TryParse(parts[1], out var height) && width >= 320 && height >= 200
            ? (width, height)
            : null;
    }

    public static string Text((int Width, int Height) size) => $"{size.Width}x{size.Height}";

    // The largest mode that fits into width x height; of equally large ones the one closest in shape. When
    // none fits (a tiny window), the smallest there is.
    public static (int Width, int Height)? Pick(IReadOnlyList<(int Width, int Height)> modes, int width, int height)
    {
        if (modes.Count == 0 || width <= 0 || height <= 0)
        {
            return null;
        }

        var shape = (double)width / height;
        var fitting = modes.Where(mode => mode.Width <= width && mode.Height <= height).ToList();
        return fitting.Count > 0
            ? fitting.OrderByDescending(mode => (long)mode.Width * mode.Height).ThenBy(mode => Math.Abs((double)mode.Width / mode.Height - shape)).First()
            : modes.OrderBy(mode => (long)mode.Width * mode.Height).First();
    }
}

// The guard of "auto" against the picture chasing itself (docs/thixdesk-plan.md, Desk-API "Bildschirm"): a viewer that sits on the monitor it shows makes the monitor smaller with every
// change, its window shrinks with it, it asks for a smaller mode again - down to 800 x 600. So "auto" only follows a size that does not come from the person
//   - never within HoldOff after the host's own change (the viewer's window is still settling; the request is looked at again afterwards),
//   - never towards the size it set last,
//   - and at most once per session in the smaller direction (the first fit when the session opens is that once),
// while a size that comes from the person (FitUser: a resolution or scale chosen, the window resized by hand) is followed at once and opens the way for one more shrink.
public sealed class AutoResolutionGuard
{
    public static readonly TimeSpan HoldOff = TimeSpan.FromSeconds(5);

    private long _changedAt = long.MinValue;
    private (int Width, int Height)? _lastTarget;
    private int _shrinks;
    private bool _user;

    public enum Verdict
    {
        Apply,
        Same,
        Hold,
        Loop,
    }

    // A new size was asked for; `user` when it comes from the person.
    public void Asked(bool user)
    {
        if (user)
        {
            _user = true;
            _shrinks = 0;
        }
    }

    // What to do with `target` while the monitor has `current`, at `now` (milliseconds of a monotonic clock).
    public Verdict Decide((int Width, int Height) current, (int Width, int Height) target, long now)
    {
        if (target == current)
        {
            return Verdict.Same;
        }

        if (!_user && _lastTarget == target)
        {
            return Verdict.Same;
        }

        if (!_user && _changedAt != long.MinValue && now - _changedAt < (long)HoldOff.TotalMilliseconds)
        {
            return Verdict.Hold;
        }

        var shrink = (long)target.Width * target.Height < (long)current.Width * current.Height;
        if (shrink && !_user && _shrinks >= 1)
        {
            return Verdict.Loop;
        }

        return Verdict.Apply;
    }

    // When a held request is to be looked at again.
    public long HoldsUntil => _changedAt == long.MinValue ? 0 : _changedAt + (long)HoldOff.TotalMilliseconds;

    // The host changed the monitor to `target` (from `current`).
    public void Applied((int Width, int Height) current, (int Width, int Height) target, long now)
    {
        var shrink = (long)target.Width * target.Height < (long)current.Width * current.Height;
        if (shrink && !_user)
        {
            _shrinks++;
        }

        _changedAt = now;
        _lastTarget = target;
        _user = false;
    }

    // The monitor was put back (the viewer chose "native", or left "auto"): the next "auto" starts afresh, after the hold-off.
    public void Restored(long now)
    {
        _changedAt = now;
        _lastTarget = null;
        _user = false;
    }
}

// One monitor's mode as it is set: size, colours, refresh rate and its place on the desktop.
public sealed record DisplayState(string Device, int Width, int Height, int BitsPerPel, int Frequency, int Left, int Top);

// Changing one monitor of several: every monitor is written with the place it has now, the one changed with its new size, and the whole is applied at once - so Windows does not
// rearrange the others (a monitor made smaller would otherwise leave a gap the others are moved into).
public static class DisplayLayout
{
    public static IReadOnlyList<DisplayState> Plan(IReadOnlyList<DisplayState> displays, string device, int width, int height) =>
        displays.Select(display => string.Equals(display.Device, device, StringComparison.OrdinalIgnoreCase) ? display with { Width = width, Height = height } : display).ToList();
}

// What a process changed, written down before it changes it: a process that ends without putting the monitors back (killed, crashed, the update that ends it hard) leaves its file,
// and the next process that shows a screen puts them back (DisplayRestore.Leftovers). One file per process, so that two processes (the service's helper, ThixDesk's host) do not
// take each other's.
public sealed class DisplayChangeMarker(string folder)
{
    public sealed record Entry(int Process, long ProcessStarted, bool Registry, IReadOnlyList<DisplayState> Originals);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Folder { get; } = folder;

    private string PathOf(int process) => Path.Combine(Folder, $"display-changed-{process}.json");

    public void Write(Entry entry)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(PathOf(entry.Process), JsonSerializer.Serialize(entry, Json));
    }

    public void Delete(int process)
    {
        try
        {
            File.Delete(PathOf(process));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The entries of processes that are gone (`alive` says whether a process with that id and start time still runs); a file that cannot be read is dropped.
    public IReadOnlyList<Entry> Leftovers(Func<int, long, bool> alive)
    {
        var found = new List<Entry>();
        if (!Directory.Exists(Folder))
        {
            return found;
        }

        foreach (var file in Directory.EnumerateFiles(Folder, "display-changed-*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(file), Json);
                if (entry is null)
                {
                    File.Delete(file);
                }
                else if (!alive(entry.Process, entry.ProcessStarted))
                {
                    found.Add(entry);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return found;
    }
}

// The service of the agent starts: a process that changed the resolution and was ended before it could put it back (an update ends the screen helper hard) left its marker -
// then the service starts a helper at once (`startHelper`), which puts the monitors back as it starts (WindowsDisplay.RestoreLeftovers), rather than at the next viewer. True when
// it did.
public static class LeftoverRestore
{
    public static bool AtServiceStart(DisplayChangeMarker marker, Func<int, long, bool> alive, Action startHelper)
    {
        if (marker.Leftovers(alive).Count == 0)
        {
            return false;
        }

        startHelper();
        return true;
    }
}

#if AGENT_WINDOWS
public sealed class WindowsDisplay : IDisplayControl
{
    private const int EnumCurrentSettings = -1;
    private const int EnumRegistrySettings = -2;
    private const int FullScreen = 0x00000004;
    private const int UpdateRegistry = 0x00000001;
    private const int NoReset = 0x10000000;
    private const int FieldsPosition = 0x00000020;
    private const int FieldsPelsWidth = 0x00080000;
    private const int FieldsPelsHeight = 0x00100000;
    private const int FieldsBitsPerPel = 0x00040000;
    private const int FieldsDisplayFrequency = 0x00400000;

    // What this process changed: per monitor, what it was (all monitors, when one of several was changed through the registry).
    private static readonly ConcurrentDictionary<string, (bool Registry, IReadOnlyList<DisplayState> Originals)> Changed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();
    private static int _hooked;

    // %ProgramData%\Matgate Agent for SYSTEM (the service's helper), the person's own %LOCALAPPDATA%\Matgate Agent otherwise (the agent in user mode, ThixDesk's host).
    public static DisplayChangeMarker Marker { get; } = new(Path.Combine(
        Environment.GetFolderPath(SessionNative.IsLocalSystem ? Environment.SpecialFolder.CommonApplicationData : Environment.SpecialFolder.LocalApplicationData), "Matgate Agent"));

    private static string Device(MonitorInfo monitor) => Device(monitor.Name);

    private static string Device(string name) => name.StartsWith(@"\\.\", StringComparison.Ordinal) ? name : @"\\.\" + name;

    public WindowsDisplay()
    {
        // A process that ends (Environment.Exit of an update, the service stopping) puts back what it changed.
        if (Interlocked.Exchange(ref _hooked, 1) == 0)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreEverything("the program ends");
        }
    }

    public IReadOnlyList<(int Width, int Height)> Modes(MonitorInfo monitor)
    {
        var modes = new HashSet<(int, int)>();
        var mode = NewMode();
        for (var i = 0; EnumDisplaySettingsEx(Device(monitor), i, ref mode, 0); i++)
        {
            if (mode.BitsPerPel >= 24 && mode.PelsWidth >= 800 && mode.PelsHeight >= 600)
            {
                modes.Add((mode.PelsWidth, mode.PelsHeight));
            }
        }

        modes.Add((monitor.Width, monitor.Height));
        return modes.OrderByDescending(size => size.Item1).ThenByDescending(size => size.Item2).ToList();
    }

    public (int Width, int Height) Saved(MonitorInfo monitor)
    {
        // While this process holds a change written to the registry, the registry has the new mode: what the monitor returns to is the one noted down.
        if (Changed.TryGetValue(Device(monitor), out var change) && change.Originals.FirstOrDefault(display => string.Equals(display.Device, Device(monitor), StringComparison.OrdinalIgnoreCase)) is { } original)
        {
            return (original.Width, original.Height);
        }

        var mode = NewMode();
        return EnumDisplaySettingsEx(Device(monitor), EnumRegistrySettings, ref mode, 0) && mode.PelsWidth > 0
            ? (mode.PelsWidth, mode.PelsHeight)
            : (monitor.Width, monitor.Height);
    }

    public bool Apply(MonitorInfo monitor, int width, int height)
    {
        lock (Gate)
        {
            var device = Device(monitor);
            if (Current(device) is not { } current)
            {
                return false;
            }

            // The same refresh rate where the mode has it, otherwise whatever the driver picks for it.
            var target = NewMode();
            var found = false;
            var candidate = NewMode();
            for (var i = 0; EnumDisplaySettingsEx(device, i, ref candidate, 0); i++)
            {
                if (candidate.PelsWidth == width && candidate.PelsHeight == height && candidate.BitsPerPel == current.BitsPerPel
                    && (!found || candidate.DisplayFrequency == current.DisplayFrequency))
                {
                    target = candidate;
                    found = true;
                }
            }

            if (!found)
            {
                return false;
            }

            var others = DesktopCapture.Monitors().Select(other => Device(other.Name)).Where(other => !string.Equals(other, device, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count == 0)
            {
                // One monitor: a temporary mode (not written anywhere), as before.
                var first = Note(device, false, [State(device, current)]);
                target.Fields = FieldsPelsWidth | FieldsPelsHeight | FieldsBitsPerPel | FieldsDisplayFrequency;
                if (ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, FullScreen, IntPtr.Zero) == 0)
                {
                    return true;
                }

                if (first)
                {
                    Forget(device);
                }

                return false;
            }

            // One of several: every monitor where it is, written together and applied once (Windows' way of changing several at the same time), so that none is moved.
            var states = new List<DisplayState> { State(device, current) };
            foreach (var other in others)
            {
                if (Current(other) is { } mode)
                {
                    states.Add(State(other, mode));
                }
            }

            var noted = Note(device, true, states);
            var plan = DisplayLayout.Plan(states, device, width, height);
            var ok = Write(plan, own => own == device ? target : null);
            if (!ok)
            {
                // Whatever was written goes back.
                Write(states, _ => null);
                if (noted)
                {
                    Forget(device);
                }
            }

            return ok;
        }
    }

    public void Restore(MonitorInfo monitor) => RestoreDevice(Device(monitor));

    // The marker files of processes that ended without putting back what they changed: put back now (the first screen of a new process).
    public static void RestoreLeftovers()
    {
        try
        {
            foreach (var entry in Marker.Leftovers(Alive))
            {
                AgentLog.Write($"Screen: putting back what process {entry.Process} changed and left - " + string.Join(", ", entry.Originals.Select(display => $"{display.Device.TrimStart('\\', '.')} {display.Width}x{display.Height}")));
                Put(entry.Registry, entry.Originals);
                Marker.Delete(entry.Process);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AgentLog.Write("Screen: the resolution left by an earlier run could not be put back - " + exception.Message);
        }
    }

    private static void RestoreEverything(string reason)
    {
        foreach (var device in Changed.Keys.ToList())
        {
            AgentLog.Write($"Screen: {device.TrimStart('\\', '.')} put back ({reason}).");
            RestoreDevice(device);
        }
    }

    private static void RestoreDevice(string device)
    {
        lock (Gate)
        {
            if (Changed.TryRemove(device, out var change))
            {
                Put(change.Registry, change.Originals);
            }
            else
            {
                // Nothing noted (an older change, or one of another kind): back to what Windows has saved.
                ChangeDisplaySettingsEx(device, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            }

            if (Changed.IsEmpty)
            {
                Marker.Delete(Environment.ProcessId);
            }
            else
            {
                WriteMarker();
            }
        }
    }

    private static void Put(bool registry, IReadOnlyList<DisplayState> originals)
    {
        if (!registry)
        {
            foreach (var original in originals)
            {
                ChangeDisplaySettingsEx(Device(original.Device), IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            }

            return;
        }

        Write(originals, _ => null);
    }

    // Every display with its size and place into the registry without applying, then all at once.
    private static bool Write(IReadOnlyList<DisplayState> displays, Func<string, DevMode?> given)
    {
        var ok = true;
        foreach (var display in displays)
        {
            var device = Device(display.Device);
            var mode = given(device) ?? NewMode();
            mode.PelsWidth = display.Width;
            mode.PelsHeight = display.Height;
            mode.BitsPerPel = display.BitsPerPel;
            mode.DisplayFrequency = display.Frequency;
            mode.PositionX = display.Left;
            mode.PositionY = display.Top;
            mode.Fields = FieldsPelsWidth | FieldsPelsHeight | FieldsBitsPerPel | FieldsDisplayFrequency | FieldsPosition;
            ok &= ChangeDisplaySettingsEx(device, ref mode, IntPtr.Zero, UpdateRegistry | NoReset, IntPtr.Zero) == 0;
        }

        ok &= ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) == 0;
        return ok;
    }

    // True when this is the monitor's first change; a second one (another size) keeps what the first noted.
    private static bool Note(string device, bool registry, IReadOnlyList<DisplayState> originals)
    {
        var added = Changed.TryAdd(device, (registry, originals));
        WriteMarker();
        return added;
    }

    private static void Forget(string device)
    {
        Changed.TryRemove(device, out _);
        if (Changed.IsEmpty)
        {
            Marker.Delete(Environment.ProcessId);
        }
    }

    private static void WriteMarker()
    {
        try
        {
            var all = Changed.Values.ToList();
            Marker.Write(new DisplayChangeMarker.Entry(Environment.ProcessId, StartTicks(Environment.ProcessId), all.Any(change => change.Registry),
                all.SelectMany(change => change.Originals).GroupBy(display => display.Device, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList()));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentLog.WriteLimited("display-marker", "Screen: the note of the changed resolution could not be written - " + exception.Message);
        }
    }

    // Whether the process with this id and start time still runs (DisplayChangeMarker.Leftovers).
    public static bool Alive(int process, long started)
    {
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById(process);
            return running.StartTime.ToUniversalTime().Ticks == started;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static long StartTicks(int process)
    {
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById(process);
            return running.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    private static DevMode? Current(string device)
    {
        var mode = NewMode();
        return EnumDisplaySettingsEx(device, EnumCurrentSettings, ref mode, 0) ? mode : null;
    }

    private static DisplayState State(string device, DevMode mode) =>
        new(device, mode.PelsWidth, mode.PelsHeight, mode.BitsPerPel, mode.DisplayFrequency, mode.PositionX, mode.PositionY);

    private static DevMode NewMode() => new() { Size = (short)Marshal.SizeOf<DevMode>() };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public short SpecVersion;
        public short DriverVersion;
        public short Size;
        public short DriverExtra;
        public int Fields;
        public int PositionX;
        public int PositionY;
        public int DisplayOrientation;
        public int DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
        public short LogPixels;
        public int BitsPerPel;
        public int PelsWidth;
        public int PelsHeight;
        public int DisplayFlags;
        public int DisplayFrequency;
        public int IcmMethod;
        public int IcmIntent;
        public int MediaType;
        public int DitherType;
        public int Reserved1;
        public int Reserved2;
        public int PanningWidth;
        public int PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string device, int mode, ref DevMode devMode, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref DevMode devMode, IntPtr window, int flags, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? device, IntPtr devMode, IntPtr window, int flags, IntPtr parameter);
}
#endif

// For the tests: monitors whose size only exists in here (TestPattern draws in it), every change reported.
public sealed class TestDisplay(Action<string> report) : IDisplayControl
{
    private static readonly ConcurrentDictionary<int, (int Width, int Height)> Sizes = new();
    private static readonly (int, int)[] Available = [(1920, 1080), (1600, 900), (1280, 1024), (1280, 720), (1024, 768), (800, 600)];

    public static (int Width, int Height) Default(int index) => index == 1 ? (800, 600) : (1280, 720);

    public static (int Width, int Height) Size(int index) => Sizes.TryGetValue(index, out var size) ? size : Default(index);

    public IReadOnlyList<(int Width, int Height)> Modes(MonitorInfo monitor) => Available;

    public (int Width, int Height) Saved(MonitorInfo monitor) => Default(monitor.Index);

    public bool Apply(MonitorInfo monitor, int width, int height)
    {
        Sizes[monitor.Index] = (width, height);
        report($"display {monitor.Name} {width}x{height}");
        return true;
    }

    public void Restore(MonitorInfo monitor)
    {
        Sizes.TryRemove(monitor.Index, out _);
        report($"display {monitor.Name} restored");
    }
}
