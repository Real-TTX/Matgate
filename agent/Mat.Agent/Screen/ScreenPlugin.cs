using Mat.Remote.Contracts.Desk;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Matgate.Agent.Screen;

// The screen as a plugin: the machine's real desktop as H.264 video in the browser, with mouse, keyboard,
// sound and a clipboard that works in both directions (text, pictures and files). Like AnyDesk rather
// than RDP: it shows what the monitor shows.
//
// Where it runs: in this process when the agent runs as the signed-in user (user mode); through a helper in
// the console session when the agent is a LocalSystem service (session 0 has no screen) - then also the
// sign-in screen, the lock screen, UAC prompts and administrator windows, and Ctrl+Alt+Del.
//
// One viewer at a time: a second one takes the screen over, the first is told so.
public sealed class ScreenPlugin : IAgentScreen
{
    private readonly AgentCoreConfig _config;
    private readonly object _gate = new();
    private readonly bool _helper;
    private readonly HostLink? _host;
    private readonly ConcurrentDictionary<string, Viewer> _viewers = new();
    // The sessions that only watch (screen.open { viewOnly } from the server for a viewer it holds to watching, switched by screen.mode { viewOnly }): nothing of what such a viewer sends
    // reaches the machine - mouse, keys, clipboard, files, windows - and it cannot change the machine's resolution (ViewOnly). A desk host's gate does this itself, before it gets here.
    private readonly ConcurrentDictionary<string, bool> _viewOnly = new();
    // Step 11 B: who looks, per session, as the server named them in screen.open for an installed device (the person at the PC sees it in the red bar); not for any other viewer.
    private readonly ConcurrentDictionary<string, string> _names = new();
    private ScreenSession? _session;

    // The monitor the open session shows, as its last screen.monitor said (for the notice on the PC: the frame goes around that one). Null while nothing is shown.
    private volatile ShownMonitor? _shown;
#if AGENT_WINDOWS
    private static int _leftoversChecked;
#endif

    // inThisProcess: the helper itself, which always does the work here.
    public ScreenPlugin(AgentCoreConfig config, bool inThisProcess = false)
    {
        _config = config;
        _helper = !inThisProcess && ScreenPlatform.Current.UsesHelper;
        if (_helper)
        {
            _host = new HostLink("screen", StartHelper, null, OnHelperEvent, OnHelperExit);
#if AGENT_WINDOWS
            if (!TestMode && config.Screen && Interlocked.Exchange(ref _leftoversChecked, 1) == 0)
            {
                // The service starts (after an update, which ends the helper hard; after a restart): a helper that was ended while it had changed the resolution left its marker.
                // One is started at once, only for that - it puts the monitors back as it starts (RestoreLeftovers, in the session whose monitors they are) - instead of when
                // somebody looks next (a change of one of several monitors is even in the registry and would outlive a restart).
                LeftoverRestore.AtServiceStart(WindowsDisplay.Marker, WindowsDisplay.Alive, () => _ = StartForLeftoversAsync());
            }
#endif
        }
#if AGENT_WINDOWS
        else if (!TestMode && config.Screen && Interlocked.Exchange(ref _leftoversChecked, 1) == 0)
        {
            // A process that showed this screen before and ended without putting the resolution back (killed, crashed): put back now.
            WindowsDisplay.RestoreLeftovers();
        }
#endif
    }

    public sealed record ShownMonitor(string Name, int Left, int Top, int Width, int Height);

    public (string Name, int Left, int Top, int Width, int Height)? ViewedMonitor =>
        IsViewed && _shown is { } shown ? (shown.Name, shown.Left, shown.Top, shown.Width, shown.Height) : null;

    // ViewedMonitor changed: another monitor is shown, the one shown changed its size or place, or nothing is shown any more (any thread). The notice on the PC is laid out again.
    public event Action? ViewedMonitorChanged;

    // What a session sends, looked at on the way: which monitor it shows.
    private void Observe(AgentFrame frame)
    {
        var before = _shown;
        if (frame.Op == "screen.monitor" && frame.Data is { } data)
        {
            _shown = new ShownMonitor(frame.Text("monitorName") ?? "", data["monitorLeft"]?.GetValue<int>() ?? 0, data["monitorTop"]?.GetValue<int>() ?? 0,
                data["monitorWidth"]?.GetValue<int>() ?? data["width"]?.GetValue<int>() ?? 0, data["monitorHeight"]?.GetValue<int>() ?? data["height"]?.GetValue<int>() ?? 0);
        }
        else if (frame.Op == "screen.ended")
        {
            _shown = null;
        }

        if (_shown != before)
        {
            ViewedMonitorChanged?.Invoke();
        }
    }

    // Every session ends now and puts back what it changed (the agent ends for an update).
    public void StopAll(string reason)
    {
        ScreenSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
        }

        session?.Stop(reason);
        if (_helper)
        {
            foreach (var viewer in _viewers.Values.ToList())
            {
                _viewers.TryRemove(viewer.Id, out _);
                _host!.Post("screen.close", new JsonObject { ["session"] = viewer.Id });
            }
        }
    }

    // MATGATE_AGENT_SCREEN_TEST=1: a generated picture, and input/clipboard reported instead of done -
    // the tests must not move anyone's mouse or overwrite anyone's clipboard.
    public static bool TestMode => Environment.GetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST") == "1";

    public bool IsAvailable => _config.Screen
        && (TestMode || (ScreenPlatform.Current.Supported && (_helper || ScreenPlatform.Current.CanCaptureHere)));

    // A session is open: somebody watches (the screen is the helper's in a service, this process's otherwise).
    public bool IsViewed
    {
        get
        {
            lock (_gate)
            {
                return _session is not null || !_viewers.IsEmpty;
            }
        }
    }

    public string? ViewerName => IsViewed ? _names.Values.FirstOrDefault() : null;

    public bool ViewerControls => IsViewed && _names.Keys.Any(id => !_viewOnly.ContainsKey(id));

    // "ok", or why the browser's microphone cannot be one here: "nodevice" (no virtual audio cable), "off".
    public string MicrophoneState => ScreenPlatform.Current.MicrophoneState(_config.Microphone);

    // "ok", or why the browser's controllers cannot be controllers here: "nodriver" (no ViGEmBus), "off".
    public string GamepadState => !_config.Gamepads ? "off" : TestMode ? "ok" : ScreenPlatform.Current.GamepadState;

    public static JsonArray Monitors() => Monitors(MonitorList());

    public static IReadOnlyList<MonitorInfo> MonitorList() => TestMode ? TestPattern.Monitors() : ScreenPlatform.Current.Monitors();

    // The monitors as a viewer gets them (ScreenFrames: index 0 is the primary; left/top place them, negative left of or above it).
    public static JsonArray Monitors(IReadOnlyList<MonitorInfo> monitors)
    {
        var list = new JsonArray();
        foreach (var monitor in monitors)
        {
            list.Add(new JsonObject
            {
                ["index"] = monitor.Index,
                ["name"] = monitor.Name,
                ["width"] = monitor.Width,
                ["height"] = monitor.Height,
                ["primary"] = monitor.Primary,
                ["left"] = monitor.Left,
                ["top"] = monitor.Top,
            });
        }

        return list;
    }

    public async Task<AgentFrame> OpenAsync(AgentFrame request, Func<AgentFrame, Task> send)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException(ScreenPlatform.Current.UnsupportedReason
                ?? "This agent does not share its screen - it has to run as the signed-in user or as the system's service.");
        }

        var id = request.Text("session");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64)
        {
            id = Guid.NewGuid().ToString("N");
        }

        if (request.Text("viewer") is { } viewerName && DeskViewerName(viewerName) is { Length: > 0 } cleanName)
        {
            _names[id] = cleanName;
        }
        else
        {
            _names.TryRemove(id, out _);
        }

        if (request.Bool("viewOnly"))
        {
            _viewOnly[id] = true;
            if (request.Data is { } open)
            {
                ViewOnly.TameOpen(open);
            }
        }
        else
        {
            _viewOnly.TryRemove(id, out _);
        }

        if (_helper)
        {
            var data = HelperOpenData(request.Data, id);
            var viewer = new Viewer(id, send, data);
            _viewers[id] = viewer;
            try
            {
                var opened = await OpenInHelperAsync(viewer);
                return new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = opened };
            }
            catch
            {
                _viewers.TryRemove(id, out _);
                throw;
            }
        }

        // For the tests: a machine that says no as a Mac without its permission does (MATGATE_AGENT_SCREEN_TEST_FAIL
        // is the sentence it says).
        if (TestMode && Environment.GetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST_FAIL") is { Length: > 0 } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        var session = new ScreenSession(id, send, request, _config.Microphone, _config.Gamepads, Observe);
        ScreenSession? previous;
        lock (_gate)
        {
            previous = _session;
            _session = session;
        }

        previous?.Stop("taken");
        var monitor = await Task.Run(session.Start);
        return new AgentFrame
        {
            Id = request.Id,
            Kind = "res",
            Op = request.Op,
            Data = new JsonObject
            {
                ["session"] = id,
                ["monitor"] = monitor.Index,
                ["width"] = monitor.Width,
                ["height"] = monitor.Height,
                ["monitors"] = Monitors(),
                ["microphone"] = MicrophoneState,
                ["gamepad"] = GamepadState,
                // "blocked": the system drops mouse and keys (a Mac without "Accessibility") - the viewer says so.
                ["input"] = TestMode ? Environment.GetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST_INPUT") ?? "ok" : ScreenPlatform.Current.InputState,
            },
        };
    }

    // What the helper opens a session with. Watching is held here, in the service, which filters before it posts: the helper must not keep its own copy of the mode
    // (it would never hear of a grant, and a reopen in another session would open watching again).
    public static JsonObject HelperOpenData(JsonObject? open, string session)
    {
        var data = (JsonObject)(open?.DeepClone() ?? new JsonObject());
        data["session"] = session;
        data.Remove("viewOnly");
        return data;
    }

    public void Event(AgentFrame frame)
    {
        if (frame.Op == "screen.close" && frame.Text("session") is { } closing)
        {
            _names.TryRemove(closing, out _);
        }

        var watched = frame.Text("session") is { } watchedId && _viewOnly.ContainsKey(watchedId);
        if (frame.Op == ViewOnly.ModeEvent)
        {
            // The server changed the mode of a session (control granted).
            if (frame.Text("session") is { } changed)
            {
                if (frame.Bool("viewOnly"))
                {
                    if (!_viewOnly.ContainsKey(changed))
                    {
                        // Control was taken back: what the viewer holds down is let go before the session is held to watching (the same release the desk host does).
                        Event(new AgentFrame { Kind = "evt", Op = "screen.input", Data = new JsonObject { ["session"] = changed, ["t"] = "r" } });
                    }

                    _viewOnly[changed] = true;
                }
                else
                {
                    _viewOnly.TryRemove(changed, out _);
                }
            }

            return;
        }

        if (watched)
        {
            if (!ViewOnly.Allows(frame.Op))
            {
                return;
            }

            if (frame.Data is { } config)
            {
                ViewOnly.Tame(config);
            }

            if (frame.Op == "screen.close")
            {
                _viewOnly.TryRemove(frame.Text("session") ?? "", out _);
            }
        }

        if (_helper)
        {
            var id = frame.Text("session") ?? "";
            if (!_viewers.TryGetValue(id, out var viewer))
            {
                return;
            }

            switch (frame.Op)
            {
                case "screen.sas" when !TestMode && ScreenPlatform.Current.AttentionFromService:
                    // Ctrl+Alt+Del: Windows takes it from the service itself.
                    if (!ScreenPlatform.Current.SecureAttention(NoInput.Instance))
                    {
                        _ = viewer.Send(Status(id, "nocad"));
                    }

                    return;
                case "screen.close":
                    _viewers.TryRemove(id, out _);
                    if (EndReason(frame) is { } reason and not "closed")
                    {
                        // The helper's own screen.ended finds no viewer any more (removed above): a reason the viewer must hear (step 13: "time_limit") is told from here.
                        var ended = new AgentFrame { Kind = "evt", Op = "screen.ended", Data = new JsonObject { ["session"] = id, ["reason"] = reason } };
                        Observe(ended);
                        try
                        {
                            viewer.Send(ended).GetAwaiter().GetResult();
                        }
                        catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
                        {
                        }
                    }

                    break;
                case "screen.config":
                    // Kept for a new helper (another session): it opens with the latest wishes.
                    foreach (var (name, value) in frame.Data ?? [])
                    {
                        viewer.Open[name] = value?.DeepClone();
                    }

                    break;
            }

            _host!.Post(frame.Op, frame.Data ?? [], frame.Payload);
            return;
        }

        var session = Find(frame.Text("session"));
        if (session is null)
        {
            return;
        }

        switch (frame.Op)
        {
            case "screen.input":
                session.Input(frame);
                break;
            case "screen.ack":
                session.Ack(frame.Long("seq"));
                break;
            case "screen.key":
                session.RequestKeyFrame();
                break;
            case "screen.config":
                session.Configure(frame);
                break;
            case "screen.audio":
                session.Audio(frame.Bool("on"), frame.Text("codec") ?? "opus");
                break;
            case "screen.sas":
                session.SecureAttention();
                break;
            case "screen.windows":
                session.SendWindows();
                break;
            case "screen.window":
                session.Window(frame);
                break;
            case "screen.clip.set":
            case "screen.clip.begin":
            case "screen.clip.chunk":
            case "screen.clip.end":
                session.Clip(frame);
                break;
            case "screen.pad":
                session.Pad(frame);
                break;
            case "screen.mic":
                session.Microphone(frame);
                break;
            case "screen.close":
                Close(session, EndReason(frame) ?? "closed");
                break;
        }
    }

    // Why a screen.close ends the session, as screen.ended says it ("closed" when it does not say; step 13: "time_limit" from a desk host whose anonymous session ran out). A short word only.
    private static string? EndReason(AgentFrame frame) =>
        frame.Text("reason") is { Length: > 0 and <= 32 } reason && reason != "gone" && reason.All(character => char.IsAsciiLetterLower(character) || character == '_') ? reason : null;

    // A file the machine copied, read in pieces for a download in the browser.
    public async Task<AgentFrame> ReadClipAsync(AgentFrame request)
    {
        if (_helper)
        {
            var answer = await _host!.RequestAsync("screen.clip.read", request.Data ?? []);
            return new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = answer.Data, Payload = answer.Payload };
        }

        var session = Find(request.Text("session")) ?? throw new InvalidOperationException("This screen session has ended.");
        var (data, payload) = session.ReadClipFile(request.Text("token") ?? "", request.Int("index", -1), request.Long("offset"));
        return new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = data, Payload = payload };
    }

    // Matgate's connection went away: a screen nobody can see any more stops.
    // What a viewer is called on the person's screen: no control characters, no format characters (U+202E reverses text), no line breaks, 60 characters. Empty when nothing is left.
    private static string DeskViewerName(string text)
    {
        var clean = new string(text.Where(character => !char.IsControl(character) && char.GetUnicodeCategory(character) is not System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return clean.Length > 60 ? clean[..60].Trim() : clean;
    }

    // A connection went: its sessions stop. A session of another connection goes on (a desk host serves a relay leg next to its attach socket, step 13) - with its mode and its name.
    public void DetachAll(Func<AgentFrame, Task> send)
    {
        if (_helper)
        {
            foreach (var viewer in _viewers.Values.Where(viewer => Equals(viewer.Send, send)).ToList())
            {
                _viewers.TryRemove(viewer.Id, out _);
                _host!.Post("screen.close", new JsonObject { ["session"] = viewer.Id });
            }

            ForgetAllBut(_viewers.Keys);
            return;
        }

        ScreenSession? session;
        lock (_gate)
        {
            session = _session is not null && Equals(_session.Send, send) ? _session : null;
        }

        if (session is not null)
        {
            Close(session, "gone");
        }

        lock (_gate)
        {
            ForgetAllBut(_session is { } open ? [open.Id] : []);
        }
    }

    // The mode and the name of every session that is not open any more go (also those of an opening that failed).
    private void ForgetAllBut(ICollection<string> open)
    {
        foreach (var id in _viewOnly.Keys.Where(id => !open.Contains(id)).ToList())
        {
            _viewOnly.TryRemove(id, out _);
        }

        foreach (var id in _names.Keys.Where(id => !open.Contains(id)).ToList())
        {
            _names.TryRemove(id, out _);
        }
    }

    private void Close(ScreenSession session, string reason)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_session, session))
            {
                _session = null;
            }
        }

        session.Stop(reason);
    }

    private ScreenSession? Find(string? id)
    {
        lock (_gate)
        {
            return _session is not null && _session.Id == id ? _session : null;
        }
    }

    // ---- through the helper ------------------------------------------------------------------------------

    private static Process StartHelper(string arguments) => ScreenPlatform.Current.StartHelper(arguments);

#if AGENT_WINDOWS
    private async Task StartForLeftoversAsync()
    {
        try
        {
            AgentLog.Write("Screen: a resolution changed by an earlier helper is still set - a helper is started to put it back.");
            await _host!.EnsureStartedAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AgentLog.Write("Screen: the helper that puts the resolution back could not be started - " + exception.Message);
        }
    }
#endif

    private async Task<JsonObject> OpenInHelperAsync(Viewer viewer)
    {
        await _host!.EnsureStartedAsync();
        var answer = await _host.RequestAsync("screen.open", (JsonObject)viewer.Open.DeepClone(), timeout: TimeSpan.FromSeconds(20));
        return answer.Data ?? [];
    }

    private void OnHelperEvent(AgentFrame frame)
    {
        if (!_viewers.TryGetValue(frame.Text("session") ?? "", out var viewer))
        {
            return;
        }

        if (frame.Op == "screen.ended")
        {
            _viewers.TryRemove(viewer.Id, out _);
        }

        Observe(frame);

        // In order and at the browser's pace, as in this process.
        try
        {
            viewer.Send(frame).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    // The helper ended - usually because the monitor now shows another session (someone signed out, or the
    // sign-in screen gave way to a desktop). A new helper takes over there, and whoever watched sees it again.
    private void OnHelperExit()
    {
        foreach (var viewer in _viewers.Values)
        {
            _ = viewer.Send(Status(viewer.Id, "switching"));
        }

        if (!_viewers.IsEmpty)
        {
            _ = Task.Run(ReopenAsync);
        }
    }

    private int _reopening;

    private async Task ReopenAsync()
    {
        if (Interlocked.Exchange(ref _reopening, 1) == 1)
        {
            return;
        }

        try
        {
            for (var attempt = 0; attempt < 40 && !_viewers.IsEmpty; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 1 : 2));
                // The newest viewer only: the helper takes one at a time anyway.
                var viewer = _viewers.Values.LastOrDefault();
                if (viewer is null)
                {
                    return;
                }

                try
                {
                    var opened = await OpenInHelperAsync(viewer);
                    opened["session"] = viewer.Id;
                    await viewer.Send(new AgentFrame { Kind = "evt", Op = "screen.ready", Data = opened });
                    return;
                }
                catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                {
                    AgentLog.Write("Screen: waiting for the new session - " + exception.Message);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reopening, 0);
        }
    }

    private static AgentFrame Status(string session, string state) => new()
    {
        Kind = "evt",
        Op = "screen.status",
        Data = new JsonObject { ["session"] = session, ["state"] = state },
    };

    private sealed class Viewer(string id, Func<AgentFrame, Task> send, JsonObject open)
    {
        public string Id { get; } = id;

        public Func<AgentFrame, Task> Send { get; } = send;

        // What the screen was opened with, updated by every change of settings.
        public JsonObject Open { get; } = open;
    }
}

// For a question that needs no keyboard.
internal sealed class NoInput : IInputSink
{
    public static readonly NoInput Instance = new();

    public void MoveTo(int x, int y)
    {
    }

    public void Button(int button, bool down)
    {
    }

    public void Wheel(int vertical, int horizontal)
    {
    }

    public void Key(int scanCode, bool extended, bool down)
    {
    }

    public void Text(string text)
    {
    }

    public void Shortcut(char character)
    {
    }
}

// Input on a thread of its own: it can follow the monitor onto the sign-in screen and back (a thread that owns
// windows could not), and nothing overtakes anything else.
internal sealed class InputThread : IInputSink, IDisposable
{
    private readonly BlockingCollection<Action<IInputSink>> _queue = new();
    private readonly IInputSink _sink;
    private readonly Thread _thread;

    public InputThread(IInputSink sink)
    {
        _sink = sink;
        _thread = new Thread(Run) { IsBackground = true, Name = "Matgate input" };
        _thread.Start();
    }

    public void MoveTo(int x, int y) => Add(sink => sink.MoveTo(x, y));

    public void Button(int button, bool down) => Add(sink => sink.Button(button, down));

    public void Wheel(int vertical, int horizontal) => Add(sink => sink.Wheel(vertical, horizontal));

    public void Key(int scanCode, bool extended, bool down) => Add(sink => sink.Key(scanCode, extended, down));

    public void Text(string text) => Add(sink => sink.Text(text));

    public void Shortcut(char character) => Add(sink => sink.Shortcut(character));

    // Anything else that has to happen on the desktop the monitor shows (the list of windows, for one).
    public void Run(Action action) => Add(_ => action());

    private void Add(Action<IInputSink> action)
    {
        try
        {
            _queue.Add(action);
        }
        catch (InvalidOperationException)
        {
            // Ended.
        }
    }

    private void Run()
    {
        var followed = 0L;
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            if (Environment.TickCount64 - followed > 250)
            {
                ScreenPlatform.Current.FollowDesktop();
                followed = Environment.TickCount64;
            }

            try
            {
                action(_sink);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AgentLog.Write("Screen input: " + exception.Message);
            }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (_thread.Join(TimeSpan.FromSeconds(2)))
        {
            // A sink with a connection of its own (the X display) closes it.
            (_sink as IDisposable)?.Dispose();
        }
    }
}

internal sealed unsafe class ScreenSession
{
    private const int MaxInFlight = 3;
    private const int TileFramesPerSecond = 30;
    private const int ScanControl = 0x1D;
    private const int ScanV = 0x2F;

    private readonly AutoResetEvent _wake = new(false);
    private readonly TaskCompletionSource<MonitorInfo> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _inputGate = new();
    private readonly HashSet<(int Code, bool Extended)> _keysDown = [];
    private readonly HashSet<int> _buttonsDown = [];
    private readonly Dictionary<string, Upload> _uploads = [];
    private readonly ConcurrentDictionary<long, long> _sentAt = new();
    private readonly InputThread _input;
    private readonly IClipboardBridge _clipboard;
    private readonly IDisplayControl _display;
    private Thread? _thread;
    private volatile bool _running = true;
    private volatile bool _keyRequested = true;
    private volatile bool _reconfigure;
    private volatile bool _resolutionDirty = true;
    private int _monitor;
    private int _maxWidth;
    private string _quality;
    private int _fps;
    private bool _fpsGiven;
    private string _resolution;
    private int _fitWidth;
    private int _fitHeight;
    private MonitorInfo? _changedDisplay;
    // The guard of "auto" against the picture chasing itself, and why "auto" does not follow right now ("", "self", "loop", "hold").
    private readonly AutoResolutionGuard _guard = new();
    private string _resolutionHeld = "";
    private long _resolutionRetryAt;
    // Moves of the viewer's mouse are dropped from a change of resolution until the screen.monitor that tells the viewer of it (or a moment later at the latest).
    private long _inputHoldUntil;
    // The viewer sits at this PC (ScreenFrames.SelfMark): the mark, whether the window was ever found (then no automatic resolution for the rest of the session), whether it is now, and where.
    private volatile string? _selfMark;
    private volatile bool _selfSeen;
    private bool _selfNow;
    private int _selfMonitor = -1;
    private long _nextSelfCheck;
    private string? _monitorsFingerprint;
    private long _nextMonitorsCheck;
    private (int Width, int Height) _lastVideo;
    private readonly Action<AgentFrame>? _observe;
    private long _sent;
    private long _acked;
    private DateTime _lastAck = DateTime.UtcNow;
    private MonitorInfo _current = new(0, "", 0, 0, 0, 0, true);
    private IDisposable? _audio;
    private readonly string _microphoneSetting;
    private readonly bool _gamepadsAllowed;
    private readonly object _deviceGate = new();
    private IGamepads? _pads;
    private bool _padsFailed;
    private IMicrophone? _microphone;
    private string _clipToken = "";
    private IReadOnlyList<string> _clipFiles = [];

    // What the statistics count, per second.
    private long _statFrames;
    private long _statBytes;
    private long _statRttTicks;
    private long _statRttCount;
    private double _statAgentMs;
    private string _encoderName = "";
    private bool _followWarned;

    // The picture as tiles (Desk-API v1, "picture": "tiles") instead of H.264: no encoder, no scaling, no NV12. A viewer of the desk mode
    // (it asked for "tiles" or "h264") takes either, so it gets tiles where the machine has no H.264 encoder, and may change its mind while
    // the session runs (screen.config { picture }); the browser asks for no picture and only takes video.
    private volatile bool _tiles;
    private readonly bool _picturesChoosable;

    // Every change of tiles is a rectangle of pixels, not a few kilobytes of video: fewer pictures a second.
    private int Fps => _tiles ? Math.Min(_fps, TileFramesPerSecond) : _fps;

    public ScreenSession(string id, Func<AgentFrame, Task> send, AgentFrame request, string microphone = "", bool gamepads = true, Action<AgentFrame>? observe = null)
    {
        Id = id;
        Send = send;
        _observe = observe;
        _microphoneSetting = microphone;
        _gamepadsAllowed = gamepads;
        // Without a monitor asked for (or a negative one): the primary one - not the first a graphics card lists.
        _monitor = request.Data?["monitor"] is null || request.Int("monitor", 0) < 0 ? PrimaryMonitor() : request.Int("monitor", 0);
        _selfMark = Mat.Remote.Contracts.Desk.ScreenFrames.IsMark(request.Text(Mat.Remote.Contracts.Desk.ScreenFrames.SelfMark)) ? request.Text(Mat.Remote.Contracts.Desk.ScreenFrames.SelfMark) : null;
        _maxWidth = Math.Clamp(request.Int("maxWidth", 2560), 640, 7680);
        _quality = request.Text("quality") ?? "auto";
        _fpsGiven = request.Data?["fps"] is not null;
        _fps = _fpsGiven ? Math.Clamp(request.Int("fps", 30), 5, 60) : FramesFor(_quality);
        var asked = request.Text("picture");
        _tiles = asked == Mat.Remote.Contracts.Desk.DeskApi.PictureTiles;
        _picturesChoosable = asked is Mat.Remote.Contracts.Desk.DeskApi.PictureTiles or Mat.Remote.Contracts.Desk.DeskApi.PictureH264;
        _resolution = request.Text("resolution") ?? "native";
        _fitWidth = request.Int("fitWidth", 0);
        _fitHeight = request.Int("fitHeight", 0);
        if (ScreenPlugin.TestMode)
        {
            _input = new InputThread(new RecordingInput(Debug));
            _clipboard = new RecordingClipboard(Debug);
            _display = new TestDisplay(Debug);
            _windows = new TestWindowList(Debug);
        }
        else
        {
            _input = new InputThread(ScreenPlatform.Current.Input());
            _clipboard = ScreenPlatform.Current.Clipboard();
            _display = ScreenPlatform.Current.Display();
            _windows = ScreenPlatform.Current.Windows();
        }

        _clipboard.Changed += OnClipboardChanged;
    }

    public string Id { get; }

    public Func<AgentFrame, Task> Send { get; }

    public MonitorInfo Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Matgate screen" };
        _thread.Start();
        if (!((IAsyncResult)_opened.Task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
        {
            Stop("error");
            throw new InvalidOperationException("The screen could not be captured.");
        }

        // The capture's own exception, not one wrapped around it: its sentence is what the viewer sees (a Mac's
        // missing permission, nobody signed in).
        return _opened.Task.GetAwaiter().GetResult();
    }

    public void Stop(string reason)
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        _wake.Set();
        ReleaseAll();
        // The monitor gets its own resolution back before anyone else changes it (a viewer taking over).
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(3));
        }

        // Also when the thread did not end in time: put back here (only once - whoever comes second finds nothing to put back).
        RestoreDisplay("the viewer left (" + reason + ")");

        _input.Dispose();
        _audio?.Dispose();
        _audio = null;
        lock (_deviceGate)
        {
            // The controllers are unplugged and the microphone falls silent with the viewer.
            _pads?.Dispose();
            _pads = null;
            _microphone?.Dispose();
            _microphone = null;
        }

        _clipboard.Changed -= OnClipboardChanged;
        _clipboard.Dispose();
        lock (_uploads)
        {
            foreach (var upload in _uploads.Values)
            {
                upload.Dispose();
            }

            _uploads.Clear();
        }

        if (reason != "gone")
        {
            Emit("screen.ended", new JsonObject { ["reason"] = reason });
        }
    }

    // ---- picture -------------------------------------------------------------------------------------

    private void Loop()
    {
        IScreenSource? source = null;
        IVideoEncoder? encoder = null;
        byte[] picture = [];
        var scale = 1;
        var hasPicture = false;
        var refine = 0;
        var lastEncode = DateTime.MinValue;
        var pointer = new PointerState();
        var unavailable = false;
        var opened = false;
        var statClock = Stopwatch.StartNew();
        // The picture format the encoder and the buffer of this round were made for (_tiles may change at any time).
        var tiles = false;
        try
        {
            while (_running)
            {
                // The source of pictures: made (again) at the start, after the monitor switched desktops or
                // resolution, and when another monitor was chosen.
                if (source is null)
                {
                    try
                    {
                        if (!ScreenPlatform.Current.FollowDesktop() && ScreenPlatform.Current.IsSystem && !_followWarned)
                        {
                            // As SYSTEM this should always work; if not, the sign-in and lock screen stay dark.
                            _followWarned = true;
                            AgentLog.Write("Screen: could not move to the desktop the monitor shows (sign-in, lock screen, UAC).");
                        }

                        source = CreateSource(_monitor);
                    }
                    catch (Exception exception) when (IsCaptureFailure(exception))
                    {
                        if (!opened)
                        {
                            _opened.TrySetException(exception);
                            return;
                        }

                        // The lock screen or a UAC prompt, for a process that may not see them.
                        if (!unavailable)
                        {
                            unavailable = true;
                            Emit("screen.status", new JsonObject { ["state"] = "unavailable" });
                        }

                        _wake.WaitOne(500);
                        continue;
                    }

                    if (!opened)
                    {
                        opened = true;
                        _current = source.Monitor;
                        _opened.TrySetResult(source.Monitor);
                    }
                    else if (encoder is not null && source.Monitor != _current && source.Monitor.Width == _current.Width && source.Monitor.Height == _current.Height)
                    {
                        // The same size, but another place (Windows moved the monitor when another one changed) or another monitor: the input follows at once.
                        _current = source.Monitor;
                        EmitMonitor(encoder.Width, encoder.Height);
                    }
                }

                var tick = Environment.TickCount64;
                if (_selfMark is not null && tick >= _nextSelfCheck)
                {
                    // Is the viewer's window on this desktop? At once, then every few seconds; on the input thread, which is on the desktop the monitor shows. The first time
                    // before any resolution is applied - a viewer at this PC must not see its monitor change even once.
                    var first = _nextSelfCheck == 0;
                    _nextSelfCheck = tick + 3000;
                    if (first)
                    {
                        var checkedOnce = new ManualResetEventSlim();
                        _input.Run(() =>
                        {
                            try
                            {
                                CheckSelf();
                            }
                            finally
                            {
                                checkedOnce.Set();
                            }
                        });
                        checkedOnce.Wait(1000);
                    }
                    else
                    {
                        _input.Run(CheckSelf);
                    }
                }

                if (tick >= _nextMonitorsCheck)
                {
                    _nextMonitorsCheck = tick + 2000;
                    CheckMonitors();
                }

                if (_reconfigure)
                {
                    _reconfigure = false;
                    encoder?.Dispose();
                    encoder = null;
                    if (source.Monitor.Index != _monitor)
                    {
                        RestoreDisplay("another monitor is shown");
                        source.Dispose();
                        source = null;
                        _resolutionDirty = true;
                        continue;
                    }
                }

                if (_resolutionDirty || (_resolutionRetryAt > 0 && Environment.TickCount64 >= _resolutionRetryAt))
                {
                    _resolutionDirty = false;
                    _resolutionRetryAt = 0;
                    if (ApplyResolution(source.Monitor))
                    {
                        // The monitor has its new mode now: capture afresh.
                        source.Dispose();
                        source = null;
                        continue;
                    }
                }

                if (UpdateCrop(source.Monitor))
                {
                    // One window only, another one, or the whole screen again: a picture of another size.
                    encoder?.Dispose();
                    encoder = null;
                }

                if (encoder is not null && (source.Monitor.Width != _current.Width || source.Monitor.Height != _current.Height))
                {
                    // The resolution changed under way.
                    encoder.Dispose();
                    encoder = null;
                }

                if (encoder is null)
                {
                    _current = source.Monitor;
                    // A resolution chosen for the viewer (fitted or picked) is shown as it is; the machine's own one is
                    // halved where it is far larger than the viewer's screen.
                    // One window is shown pixel for pixel.
                    var shown = _crop;
                    int width;
                    int height;
                    while (true)
                    {
                        tiles = _tiles;
                        scale = !tiles && shown is null && _current.Width > (_resolution == "native" ? _maxWidth : Math.Max(_maxWidth, 3840)) ? 2 : 1;
                        (width, height) = tiles
                            ? (shown?.Width ?? _current.Width, shown?.Height ?? _current.Height)
                            : shown is null ? Nv12.Scaled(_current.Width, _current.Height, scale) : (shown.Width, shown.Height);
                        if (tiles)
                        {
                            encoder = new TileVideoEncoder(width, height, SendTile);
                            break;
                        }

                        try
                        {
                            if (ScreenPlugin.TestMode && Environment.GetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST_NO_H264") == "1")
                            {
                                throw new InvalidOperationException("Test: this machine has no H.264 encoder.");
                            }

                            var (videoWidth, videoHeight) = (width, height);
                            encoder = ScreenPlatform.Current.Encoder(width, height, Fps, Bitrate(width, height), (bytes, key) => SendVideo(bytes, key, videoWidth, videoHeight));
                            break;
                        }
                        catch (Exception exception) when (_picturesChoosable && exception is not OutOfMemoryException)
                        {
                            // No H.264 encoder on this machine (OpenH264 not installed, no media feature): the viewer of the desk mode
                            // takes tiles instead, and the screen.monitor below says so.
                            AgentLog.Write("Screen: no H.264 encoder, sending tiles - " + exception.Message);
                            _tiles = true;
                        }
                    }

                    _encoderName = encoder.Name;
                    picture = new byte[tiles ? width * height * 4 : Nv12.Size(width, height)];
                    hasPicture = false;
                    _keyRequested = true;
                    EmitMonitor(width, height);
                }

                if (statClock.ElapsedMilliseconds >= 1000)
                {
                    EmitStats(statClock.Elapsed.TotalSeconds);
                    statClock.Restart();
                }

                // The browser is behind: wait for it instead of piling up pictures it would show late.
                if (Interlocked.Read(ref _sent) - Interlocked.Read(ref _acked) >= MaxInFlight)
                {
                    if (DateTime.UtcNow - _lastAck > TimeSpan.FromSeconds(3))
                    {
                        // No answer for long: start afresh with a key frame rather than stall for ever.
                        Interlocked.Exchange(ref _acked, Interlocked.Read(ref _sent));
                        _keyRequested = true;
                    }

                    _wake.WaitOne(50);
                    continue;
                }

                // At most Fps pictures a second; the desktop keeps collecting changes meanwhile.
                var slot = lastEncode + TimeSpan.FromMilliseconds(1000.0 / Fps) - DateTime.UtcNow;
                if (slot > TimeSpan.Zero)
                {
                    Thread.Sleep(slot);
                }

                var started = Stopwatch.GetTimestamp();
                Grab grab;
                try
                {
                    var target = picture;
                    var factor = scale;
                    var (width, height) = (encoder.Width, encoder.Height);
                    var area = _crop;
                    var (monitorWidth, monitorHeight) = (source.Monitor.Width, source.Monitor.Height);
                    grab = source.Next(refine > 0 || _keyRequested ? 100 : 250, pointer, (pixels, pitch) =>
                    {
                        var start = (byte*)pixels;
                        if (area is not null)
                        {
                            // Never beyond the picture that was captured, whatever happened to the window meanwhile.
                            if (area.Width != width || area.Height != height || area.Left + width > monitorWidth || area.Top + height > monitorHeight)
                            {
                                return;
                            }

                            start += (nint)area.Top * pitch + (nint)area.Left * 4;
                        }

                        if (tiles)
                        {
                            CopyBgra(start, pitch, target, width, height);
                        }
                        else
                        {
                            Nv12.FromBgra(start, pitch, factor, target, width, height);
                        }
                    });
                }
                catch (Exception exception) when (IsCaptureFailure(exception))
                {
                    source.Dispose();
                    source = null;
                    continue;
                }

                if (grab == Grab.Lost)
                {
                    // The desktop switched (lock screen, sign-in, UAC) or the mode changed: capture afresh.
                    source.Dispose();
                    source = null;
                    continue;
                }

                if (unavailable)
                {
                    unavailable = false;
                    Emit("screen.status", new JsonObject { ["state"] = "ok" });
                }

                SendPointer(pointer);
                if (grab == Grab.Image)
                {
                    hasPicture = true;
                    refine = 2;
                }
                else if (!hasPicture || !(_keyRequested || (refine > 0 && DateTime.UtcNow - lastEncode > TimeSpan.FromMilliseconds(300))))
                {
                    continue;
                }
                else
                {
                    // Nothing new on the screen: the same picture once more, so it gets sharp where the last
                    // ones had to be quick - or as the key frame the browser asked for.
                    refine--;
                }

                var key = _keyRequested;
                _keyRequested = false;
                try
                {
                    if (!encoder.Encode(picture, key))
                    {
                        // The graphics card is still busy: this picture is skipped, the next one comes soon.
                        _keyRequested |= key;
                        continue;
                    }
                }
                catch (Exception exception) when (ScreenPlatform.Current.EncoderFailed(encoder, exception))
                {
                    encoder.Dispose();
                    encoder = null;
                    continue;
                }

                _statAgentMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                lastEncode = DateTime.UtcNow;
            }
        }
        catch (Exception exception) when (_running)
        {
            AgentLog.Write("Screen: " + exception.Message);
            Emit("screen.status", new JsonObject { ["state"] = "error", ["message"] = "The screen could not be captured." });
        }
        finally
        {
            encoder?.Dispose();
            source?.Dispose();
            RestoreDisplay("the session ended");
            _opened.TrySetException(new InvalidOperationException("The screen could not be captured."));
        }
    }

    private static bool IsCaptureFailure(Exception exception) => ScreenPlatform.Current.IsCaptureFailure(exception);

    private static IScreenSource CreateSource(int monitor) => ScreenPlugin.TestMode ? new TestPattern(monitor) : ScreenPlatform.Current.Source(monitor);

    // Fast enough for a mouse that feels like one's own; fewer pictures where data is scarce.
    private static int FramesFor(string quality) => quality switch
    {
        "low" => 20,
        "medium" => 30,
        _ => 60,
    };

    // Enough for sharp text at full speed; "low" for a phone on the road.
    private int Bitrate(int width, int height)
    {
        var perFullHd = _quality switch
        {
            "low" => 1_500_000,
            "medium" => 4_000_000,
            _ => 8_000_000,
        };
        // More pictures need more data, but not twice as much: most of a screen stays as it was.
        var bitrate = (long)perFullHd * width * height / (1920 * 1080) * (15 + _fps / 2) / 30;
        return (int)Math.Clamp(bitrate, 500_000, 40_000_000);
    }

    private void SendVideo(byte[] bytes, bool key, int width, int height)
    {
        var sequence = Interlocked.Increment(ref _sent);
        _sentAt[sequence] = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _statFrames);
        Interlocked.Add(ref _statBytes, bytes.Length);
        Emit("screen.video", new JsonObject
        {
            ["seq"] = sequence,
            ["key"] = key,
            ["width"] = width,
            ["height"] = height,
        }, bytes);
    }

    // A tile of the screen (see _tiles), counted and paced like a video frame: the viewer acknowledges it with "screen.ack".
    private void SendTile(TileFrame tile, int width, int height)
    {
        var sequence = Interlocked.Increment(ref _sent);
        _sentAt[sequence] = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _statFrames);
        Interlocked.Add(ref _statBytes, tile.Packed.Length);
        Emit(Mat.Remote.Contracts.Desk.ScreenTiles.Op, new JsonObject
        {
            ["seq"] = sequence,
            ["key"] = tile.Whole,
            ["format"] = Mat.Remote.Contracts.Desk.ScreenTiles.Format,
            ["x"] = tile.X,
            ["y"] = tile.Y,
            ["width"] = tile.Width,
            ["height"] = tile.Height,
            ["screenWidth"] = width,
            ["screenHeight"] = height,
        }, tile.Packed);
    }

    // The captured picture (BGRA, rows `pitch` bytes apart) as rows without gaps.
    private static void CopyBgra(byte* source, int pitch, byte[] target, int width, int height)
    {
        var row = width * 4;
        for (var line = 0; line < height; line++)
        {
            new ReadOnlySpan<byte>(source + (nint)line * pitch, row).CopyTo(target.AsSpan(line * row, row));
        }
    }

    private void EmitMonitor(int videoWidth, int videoHeight)
    {
        var modes = new JsonArray();
        try
        {
            foreach (var mode in _display.Modes(_current))
            {
                modes.Add(Resolution.Text(mode));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }

        string saved;
        try
        {
            saved = Resolution.Text(_display.Saved(_current));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            saved = Resolution.Text((_current.Width, _current.Height));
        }

        // With one window as the picture, the picture's size is what the viewer's mouse moves in.
        var area = _crop;
        var shown = _current;
        _lastVideo = (videoWidth, videoHeight);
        IReadOnlyList<MonitorInfo> monitors;
        try
        {
            monitors = ScreenPlugin.MonitorList();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            monitors = [shown];
        }

        var data = new JsonObject
        {
            ["monitor"] = shown.Index,
            ["width"] = area?.Width ?? shown.Width,
            ["height"] = area?.Height ?? shown.Height,
            ["monitorWidth"] = shown.Width,
            ["monitorHeight"] = shown.Height,
            ["monitorName"] = shown.Name,
            ["monitorLeft"] = shown.Left,
            ["monitorTop"] = shown.Top,
            ["primary"] = shown.Primary,
            ["monitors"] = ScreenPlugin.Monitors(monitors),
            ["window"] = area is null ? "" : Interlocked.Read(ref _window).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["videoWidth"] = videoWidth,
            ["videoHeight"] = videoHeight,
            ["picture"] = _tiles ? Mat.Remote.Contracts.Desk.DeskApi.PictureTiles : Mat.Remote.Contracts.Desk.DeskApi.PictureH264,
            ["modes"] = modes,
            ["saved"] = saved,
            ["resolution"] = _resolution,
            [Mat.Remote.Contracts.Desk.ScreenFrames.ResolutionHeld] = _resolutionHeld,
            [Mat.Remote.Contracts.Desk.ScreenFrames.SelfView] = _selfNow,
        };
        if (!ScreenPlugin.TestMode && ScreenPlatform.Current.ShownSession is { } session)
        {
            data[Mat.Remote.Contracts.Desk.ScreenFrames.SessionId] = session.Id;
            data[Mat.Remote.Contracts.Desk.ScreenFrames.SessionKind] = session.Kind;
        }

        Emit("screen.monitor", data);
        // The viewer knows the new size now: its moves count again.
        Interlocked.Exchange(ref _inputHoldUntil, 0);
    }

    // The monitors of the machine changed (one came, went, or got another resolution or place): the viewer gets the new list.
    private void CheckMonitors()
    {
        IReadOnlyList<MonitorInfo> monitors;
        try
        {
            monitors = ScreenPlugin.MonitorList();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return;
        }

        var fingerprint = SelfView.Fingerprint(monitors);
        if (_monitorsFingerprint is not null && fingerprint != _monitorsFingerprint)
        {
            Emit(Mat.Remote.Contracts.Desk.ScreenFrames.MonitorsEvent, new JsonObject { ["monitors"] = ScreenPlugin.Monitors(monitors), ["monitor"] = _current.Index });
        }

        _monitorsFingerprint = fingerprint;
    }

    private static int PrimaryMonitor()
    {
        try
        {
            return SelfView.Primary(ScreenPlugin.MonitorList());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return 0;
        }
    }

    // ---- the viewer sits at this PC ------------------------------------------------------------------------

    // On the input thread (on the desktop the monitor shows): is there a window whose title carries the viewer's mark?
    private void CheckSelf()
    {
        if (_selfMark is not { } mark || !_running)
        {
            return;
        }

        SelfView.Found? found;
        try
        {
            found = SelfView.Find(_windows, mark, ScreenPlugin.MonitorList());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return;
        }

        var self = found is not null;
        var monitor = found?.Monitor ?? -1;
        if (self && !_selfSeen)
        {
            // From now on nothing changes the resolution by itself in this session; what "auto" changed is put back.
            _selfSeen = true;
            AgentLog.Write($"Screen: the viewer's own window is on this desktop (monitor {monitor + 1}) - no automatic resolution in this session.");
            _resolutionDirty = true;
            _wake.Set();
        }

        if (self != _selfNow || (self && monitor != _selfMonitor))
        {
            _selfNow = self;
            _selfMonitor = monitor;
            Emit(Mat.Remote.Contracts.Desk.ScreenFrames.SelfEvent, new JsonObject
            {
                [Mat.Remote.Contracts.Desk.ScreenFrames.SelfView] = self,
                [Mat.Remote.Contracts.Desk.ScreenFrames.ViewerMonitor] = monitor,
                ["monitor"] = _current.Index,
            });
        }
    }

    // A change of why "auto" waits is told at once (the viewer says it), not only with the next picture size.
    private void SetHeld(string held)
    {
        if (held == _resolutionHeld)
        {
            return;
        }

        _resolutionHeld = held;
        if (_lastVideo.Width > 0)
        {
            EmitMonitor(_lastVideo.Width, _lastVideo.Height);
        }
    }

    // Once a second: how many pictures, how much data, how long the way to the browser and back takes.
    private void EmitStats(double seconds)
    {
        var frames = Interlocked.Exchange(ref _statFrames, 0);
        var bytes = Interlocked.Exchange(ref _statBytes, 0);
        var rttTicks = Interlocked.Exchange(ref _statRttTicks, 0);
        var rttCount = Interlocked.Exchange(ref _statRttCount, 0);
        var agentMs = _statAgentMs;
        _statAgentMs = 0;
        Emit("screen.stats", new JsonObject
        {
            ["fps"] = Math.Round(frames / seconds, 1),
            ["kbps"] = (long)(bytes * 8 / 1000 / seconds),
            ["rtt"] = rttCount > 0 ? Math.Round(rttTicks * 1000.0 / Stopwatch.Frequency / rttCount, 1) : null,
            ["agentMs"] = frames > 0 ? Math.Round(agentMs / frames, 1) : null,
            ["encoder"] = _encoderName,
            ["fpsLimit"] = Fps,
        });
    }

    // ---- resolution ----------------------------------------------------------------------------------

    // Sets the monitor to what the viewer wants; true when its mode changed. Every change and every putting back is written to the agent's log (monitor, before, after, why).
    private bool ApplyResolution(MonitorInfo monitor)
    {
        var now = Environment.TickCount64;
        var resolution = _resolution;
        var automatic = resolution == "auto";
        // The viewer sits at this PC: "auto" would chase itself - it counts as "native" for the rest of the session. A mode chosen by hand still applies.
        var held = automatic && _selfSeen ? "self" : "";
        (int Width, int Height)? target;
        try
        {
            target = held.Length > 0 ? null : resolution switch
            {
                "auto" => Resolution.Pick(_display.Modes(monitor), _fitWidth, _fitHeight),
                "native" => null,
                _ => Resolution.Parse(resolution) is { } size && _display.Modes(monitor).Contains(size) ? size : null,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            target = null;
        }

        var current = (monitor.Width, monitor.Height);
        if (automatic && held.Length == 0 && target is { } wanted)
        {
            // "auto" only follows what the guard lets through - also back to the size Windows has saved.
            switch (_guard.Decide(current, wanted, now))
            {
                case AutoResolutionGuard.Verdict.Same:
                    SetHeld("");
                    return false;
                case AutoResolutionGuard.Verdict.Hold:
                    // Too soon after the last change: looked at again when the hold-off is over.
                    _resolutionRetryAt = Math.Max(_guard.HoldsUntil, now + 100);
                    SetHeld("hold");
                    return false;
                case AutoResolutionGuard.Verdict.Loop:
                    AgentLog.WriteLimited("screen-loop", $"Screen: {monitor.Name} stays {Resolution.Text(current)} - a further automatic change to {Resolution.Text(wanted)} was refused (the picture area shrank without the viewer resizing it).");
                    SetHeld("loop");
                    return false;
            }
        }

        if (target is null || (_changedDisplay is not null && target == _display.Saved(monitor)))
        {
            // As Windows has it saved.
            SetHeld(held);
            if (_changedDisplay is null)
            {
                return false;
            }

            RestoreDisplay(held == "self" ? "the viewer sits at this PC" : $"the viewer chose {resolution}");
            _guard.Restored(now);
            return true;
        }

        if (!automatic && target == current)
        {
            SetHeld("");
            return false;
        }

        if (!_display.Apply(monitor, target.Value.Width, target.Value.Height))
        {
            AgentLog.Write($"Screen: the monitor does not take {Resolution.Text(target.Value)}.");
            return false;
        }

        AgentLog.Write($"Screen: {monitor.Name} {Resolution.Text(current)} -> {Resolution.Text(target.Value)} ({(automatic ? $"fitted to the viewer's {_fitWidth}x{_fitHeight}" : "chosen by the viewer")}).");
        if (automatic)
        {
            _guard.Applied(current, target.Value, now);
        }

        _changedDisplay ??= monitor;
        // Said before the moves are held: SetHeld may tell the viewer at once, and that screen.monitor still has the old size.
        SetHeld("");
        Interlocked.Exchange(ref _inputHoldUntil, now + 3000);
        return true;
    }

    // Puts the monitor back as it was; once, whoever asks first (the screen's thread at its end, or Stop when that thread does not end in time).
    private void RestoreDisplay(string reason)
    {
        if (Interlocked.Exchange(ref _changedDisplay, null) is { } monitor)
        {
            try
            {
                _display.Restore(monitor);
                AgentLog.Write($"Screen: {monitor.Name} put back to {Resolution.Text(_display.Saved(monitor))} ({reason}).");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AgentLog.Write("Screen: the resolution could not be put back - " + exception.Message);
            }

            Interlocked.Exchange(ref _inputHoldUntil, Environment.TickCount64 + 3000);
        }
    }

    private int _lastPointerX = int.MinValue;
    private int _lastPointerY = int.MinValue;
    private bool _lastPointerVisible;

    private void SendPointer(PointerState pointer)
    {
        if (pointer.Shape is { } shape)
        {
            pointer.Shape = null;
            Emit("screen.cursor", new JsonObject { ["x"] = pointer.HotX, ["y"] = pointer.HotY }, shape);
        }

        if (pointer.Moved)
        {
            pointer.Moved = false;
            // With one window as the picture, the pointer is where it is in that window - or not in the picture.
            var area = _crop;
            var x = pointer.X - (area?.Left ?? 0);
            var y = pointer.Y - (area?.Top ?? 0);
            var visible = pointer.Visible && (area is null || (x >= 0 && y >= 0 && x < area.Width && y < area.Height));
            if (x != _lastPointerX || y != _lastPointerY || visible != _lastPointerVisible)
            {
                (_lastPointerX, _lastPointerY, _lastPointerVisible) = (x, y, visible);
                Emit("screen.pointer", new JsonObject { ["x"] = x, ["y"] = y, ["visible"] = visible });
            }
        }
    }

    public void Ack(long sequence)
    {
        if (sequence > Interlocked.Read(ref _sent))
        {
            // Not one of this session's pictures (a browser still counting those of a helper before).
            return;
        }

        if (_sentAt.TryRemove(sequence, out var sentAt))
        {
            Interlocked.Add(ref _statRttTicks, Stopwatch.GetTimestamp() - sentAt);
            Interlocked.Increment(ref _statRttCount);
        }

        if (_sentAt.Count > 32)
        {
            foreach (var old in _sentAt.Keys.Where(old => old < sequence))
            {
                _sentAt.TryRemove(old, out _);
            }
        }

        long current;
        do
        {
            current = Interlocked.Read(ref _acked);
            if (sequence <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _acked, sequence, current) != current);
        _lastAck = DateTime.UtcNow;
        _wake.Set();
    }

    public void RequestKeyFrame()
    {
        _keyRequested = true;
        _wake.Set();
    }

    public void Configure(AgentFrame frame)
    {
        var monitor = frame.Int("monitor", _monitor);
        _monitor = monitor < 0 ? PrimaryMonitor() : monitor;
        _maxWidth = Math.Clamp(frame.Int("maxWidth", _maxWidth), 640, 7680);
        if (frame.Text("quality") is { } quality && quality != _quality)
        {
            _quality = quality;
            if (!_fpsGiven)
            {
                _fps = FramesFor(quality);
            }
        }

        if (frame.Data?["fps"] is not null)
        {
            _fpsGiven = true;
            _fps = Math.Clamp(frame.Int("fps", _fps), 5, 60);
        }

        if (frame.Text("resolution") is { } resolution || frame.Data?["fitWidth"] is not null)
        {
            _resolution = frame.Text("resolution") ?? _resolution;
            _fitWidth = frame.Int("fitWidth", _fitWidth);
            _fitHeight = frame.Int("fitHeight", _fitHeight);
            // A size the person chose (not the picture area changing by itself) is followed at once (AutoResolutionGuard).
            _guard.Asked(frame.Bool(Mat.Remote.Contracts.Desk.ScreenFrames.FitUser));
            _resolutionDirty = true;
        }

        if (frame.Text(Mat.Remote.Contracts.Desk.ScreenFrames.SelfMark) is { } mark && Mat.Remote.Contracts.Desk.ScreenFrames.IsMark(mark) && mark != _selfMark)
        {
            _selfMark = mark;
            _nextSelfCheck = 0;
        }

        if (_picturesChoosable && frame.Text("picture") is { } wanted && wanted is Mat.Remote.Contracts.Desk.DeskApi.PictureTiles or Mat.Remote.Contracts.Desk.DeskApi.PictureH264)
        {
            // The viewer cannot (or can again) decode H.264: a new encoder, starting with a key picture.
            _tiles = wanted == Mat.Remote.Contracts.Desk.DeskApi.PictureTiles;
        }

        _reconfigure = true;
        _wake.Set();
    }

    // ---- windows --------------------------------------------------------------------------------------

    // The part of the monitor that is the whole picture while one window only is shown; in the monitor's
    // own pixels, from its top left corner.
    private sealed record CropArea(int Left, int Top, int Width, int Height);

    // An encoder is not made for a picture of any size, and a sliver of a window is no picture.
    private const int SmallestCropWidth = 192;
    private const int SmallestCropHeight = 144;

    private readonly IWindowList _windows;
    private long _window;
    private volatile CropArea? _crop;
    private CropArea? _cropWanted;
    private long _cropWantedAt;

    // The list of windows, for the viewer to pick from. On the input thread: that one is on the desktop the
    // monitor shows.
    public void SendWindows() => _input.Run(EmitWindows);

    // The viewer picked a window: it comes to the front, and - when asked for - becomes the whole picture
    // and stays it wherever it is moved. No window (0) is the whole screen again.
    public void Window(AgentFrame frame)
    {
        if (!long.TryParse(frame.Text("id"), out var id))
        {
            id = 0;
        }

        var only = id != 0 && frame.Bool("only");
        _input.Run(() =>
        {
            if (id != 0)
            {
                _windows.Activate(id);
            }

            if (only && _windows.Bounds(id) is { } bounds)
            {
                // On another monitor than the one shown: then that one is shown.
                var x = bounds.Left + bounds.Width / 2;
                var y = bounds.Top + bounds.Height / 2;
                var monitors = ScreenPlugin.TestMode ? TestPattern.Monitors() : ScreenPlatform.Current.Monitors();
                var home = monitors.FirstOrDefault(monitor => x >= monitor.Left && x < monitor.Left + monitor.Width && y >= monitor.Top && y < monitor.Top + monitor.Height);
                if (home is not null && home.Index != _monitor)
                {
                    _monitor = home.Index;
                    _reconfigure = true;
                }
            }

            Interlocked.Exchange(ref _window, only ? id : 0);
            _wake.Set();
            EmitWindows();
        });
    }

    private void EmitWindows()
    {
        var list = new JsonArray();
        foreach (var window in _windows.List())
        {
            list.Add(new JsonObject
            {
                ["id"] = window.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["title"] = window.Title.Length > 200 ? window.Title[..200] : window.Title,
                ["app"] = window.App,
                ["active"] = window.Active,
                ["minimized"] = window.Minimized,
            });
        }

        var only = Interlocked.Read(ref _window);
        Emit("screen.windows", new JsonObject
        {
            ["windows"] = list,
            ["only"] = only == 0 ? "" : only.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
    }

    // Where the window to show is on this monitor now. True when the picture gets another size (the encoder is
    // made again); a window that only moved is followed without that.
    private bool UpdateCrop(MonitorInfo monitor)
    {
        var id = Interlocked.Read(ref _window);
        CropArea? wanted = null;
        if (id != 0)
        {
            wanted = _windows.Bounds(id) is { } bounds ? Fit(bounds, monitor) : null;
            if (wanted is null)
            {
                // Closed, minimised or moved off this monitor: the whole screen again, and the viewer is told.
                Interlocked.CompareExchange(ref _window, 0, id);
                _input.Run(EmitWindows);
            }
        }

        var current = _crop;
        if (wanted == current)
        {
            _cropWanted = null;
            return false;
        }

        var fits = current is null || (current.Left + current.Width <= monitor.Width && current.Top + current.Height <= monitor.Height);
        if (fits && wanted is not null && current is not null && wanted.Width == current.Width && wanted.Height == current.Height)
        {
            _crop = wanted;
            _cropWanted = null;
            return false;
        }

        // Another size. A window that is being dragged larger has a new one with every picture - the encoder
        // is only made again once the size has stayed for a moment. Switching the mode on or off, and a
        // picture that no longer fits the monitor, do not wait.
        var now = Environment.TickCount64;
        if (wanted != _cropWanted)
        {
            _cropWanted = wanted;
            _cropWantedAt = now;
        }

        if (fits && wanted is not null && current is not null && now - _cropWantedAt < 300)
        {
            return false;
        }

        _crop = wanted;
        _cropWanted = null;
        return true;
    }

    // The window's part of the monitor: cut at its edges, with even sides, not smaller than an encoder takes.
    // Null when hardly anything of the window is on this monitor.
    private static CropArea? Fit(WindowBounds bounds, MonitorInfo monitor)
    {
        var left = Math.Max(bounds.Left, monitor.Left) - monitor.Left;
        var top = Math.Max(bounds.Top, monitor.Top) - monitor.Top;
        var right = Math.Min(bounds.Left + bounds.Width, monitor.Left + monitor.Width) - monitor.Left;
        var bottom = Math.Min(bounds.Top + bounds.Height, monitor.Top + monitor.Height) - monitor.Top;
        if (right - left < 48 || bottom - top < 48)
        {
            return null;
        }

        var width = Math.Min(monitor.Width & ~1, Math.Max(SmallestCropWidth, (right - left) & ~1));
        var height = Math.Min(monitor.Height & ~1, Math.Max(SmallestCropHeight, (bottom - top) & ~1));
        return new CropArea(Math.Clamp(left, 0, monitor.Width - width), Math.Clamp(top, 0, monitor.Height - height), width, height);
    }

    // ---- input ---------------------------------------------------------------------------------------

    public void Input(AgentFrame frame)
    {
        lock (_inputGate)
        {
            switch (frame.Text("t"))
            {
                case "m":
                    if (Environment.TickCount64 < Interlocked.Read(ref _inputHoldUntil))
                    {
                        // The resolution just changed and the viewer does not know it yet: where it points is not where it means.
                        break;
                    }

                    // The viewer's mouse moves in the picture: the monitor, or the one window that is shown - scaled from the picture size it was computed for (w/h).
                    var area = _crop;
                    var shown = _current;
                    var (left, top, width, height) = area is null ? (0, 0, shown.Width, shown.Height) : (area.Left, area.Top, area.Width, area.Height);
                    var (x, y) = SelfView.Scale(frame.Int("x"), frame.Int("y"), frame.Int(Mat.Remote.Contracts.Desk.ScreenFrames.MoveWidth), frame.Int(Mat.Remote.Contracts.Desk.ScreenFrames.MoveHeight), width, height);
                    _input.MoveTo(shown.Left + left + x, shown.Top + top + y);
                    break;
                case "b":
                    var button = frame.Int("b");
                    var down = frame.Bool("d");
                    if (down ? _buttonsDown.Add(button) : _buttonsDown.Remove(button))
                    {
                        _input.Button(button, down);
                    }

                    break;
                case "w":
                    _input.Wheel(Math.Clamp(frame.Int("dy"), -1200, 1200), Math.Clamp(frame.Int("dx"), -1200, 1200));
                    break;
                case "k":
                    var key = (frame.Int("s") & 0xFF, frame.Bool("e"));
                    var pressed = frame.Bool("d");
                    if (pressed)
                    {
                        _keysDown.Add(key);
                    }
                    else
                    {
                        _keysDown.Remove(key);
                    }

                    _input.Key(key.Item1, key.Item2, pressed);
                    break;
                case "u":
                    var text = frame.Text("text") ?? "";
                    if (text.Length is > 0 and <= 4096)
                    {
                        // With Ctrl, Alt or the Windows key held (the key bar of a phone), a letter is a shortcut:
                        // it has to arrive as the key it sits on - a character alone is none.
                        if (ShortcutHeldLocked())
                        {
                            foreach (var character in text)
                            {
                                _input.Shortcut(character);
                            }
                        }
                        else
                        {
                            _input.Text(text);
                        }
                    }

                    break;
                case "r":
                    ReleaseAllLocked();
                    break;
            }
        }
    }

    // Ctrl on either side, the left Alt (the right one is AltGr and types characters), a Windows key.
    private bool ShortcutHeldLocked() =>
        _keysDown.Contains((0x1D, false)) || _keysDown.Contains((0x1D, true)) || _keysDown.Contains((0x38, false))
        || _keysDown.Contains((0x5B, true)) || _keysDown.Contains((0x5C, true));

    // Ctrl+Alt+Del: only Windows itself may send it, and only for a LocalSystem service.
    public void SecureAttention()
    {
        if (ScreenPlugin.TestMode)
        {
            Debug("sas");
        }
        else if (!ScreenPlatform.Current.SecureAttention(_input))
        {
            Emit("screen.status", new JsonObject { ["state"] = "nocad" });
        }
    }

    // Nothing stays pressed when the viewer leaves or looks away (a held Ctrl would make every later click a Ctrl+click).
    private void ReleaseAll()
    {
        lock (_inputGate)
        {
            ReleaseAllLocked();
        }
    }

    private void ReleaseAllLocked()
    {
        foreach (var (code, extended) in _keysDown)
        {
            _input.Key(code, extended, false);
        }

        foreach (var button in _buttonsDown)
        {
            _input.Button(button, false);
        }

        _keysDown.Clear();
        _buttonsDown.Clear();
    }

    // Ctrl+V on the machine, after the clipboard got what the browser pasted.
    private void PressPaste()
    {
        lock (_inputGate)
        {
            var control = _keysDown.Contains((ScanControl, false)) || _keysDown.Contains((ScanControl, true));
            if (ScreenPlugin.TestMode)
            {
                // The tests read the keys: always the PC's.
                if (!control)
                {
                    _input.Key(ScanControl, false, true);
                }

                _input.Key(ScanV, false, true);
                _input.Key(ScanV, false, false);
                if (!control)
                {
                    _input.Key(ScanControl, false, false);
                }
            }
            else
            {
                ScreenPlatform.Current.Paste(_input, control);
            }
        }
    }

    // ---- controllers -----------------------------------------------------------------------------------

    // The state of one of the browser's controllers, or that it is gone. The first state plugs a
    // controller in here; the viewer leaving unplugs them all.
    public void Pad(AgentFrame frame)
    {
        if (!_running || !_gamepadsAllowed)
        {
            return;
        }

        var index = frame.Int("i");
        if (index is < 0 or >= ScreenPlatform.MaxPads)
        {
            return;
        }

        lock (_deviceGate)
        {
            if (_pads is null && !_padsFailed)
            {
                try
                {
                    void Rumble(int pad, byte large, byte small) => Emit("screen.pad.rumble", new JsonObject { ["i"] = pad, ["large"] = large, ["small"] = small });
                    _pads = ScreenPlugin.TestMode ? new RecordingGamepads(Debug, Rumble) : ScreenPlatform.Current.Gamepads(Rumble);
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException)
                {
                    // Said once; the page shows why its controllers do nothing here.
                    _padsFailed = true;
                    AgentLog.Write("Controllers: " + exception.Message);
                    Emit("screen.status", new JsonObject { ["state"] = "nopads" });
                }
            }

            if (_pads is null)
            {
                return;
            }

            if (frame.Bool("gone"))
            {
                _pads.Remove(index);
                return;
            }

            static short Axis(int value) => (short)Math.Clamp(value, short.MinValue, short.MaxValue);
            _pads.Update(
                index,
                (ushort)(frame.Int("b") & 0xFFFF),
                (byte)Math.Clamp(frame.Int("lt"), 0, 255),
                (byte)Math.Clamp(frame.Int("rt"), 0, 255),
                Axis(frame.Int("lx")),
                Axis(frame.Int("ly")),
                Axis(frame.Int("rx")),
                Axis(frame.Int("ry")));
        }
    }

    // ---- the microphone --------------------------------------------------------------------------------

    // The viewer's voice: switched on or off (no payload), or 20 ms of it (the payload).
    public void Microphone(AgentFrame frame)
    {
        if (!_running)
        {
            return;
        }

        lock (_deviceGate)
        {
            var state = frame.Text("state");
            if (state == "off")
            {
                _microphone?.Dispose();
                _microphone = null;
                return;
            }

            if (_microphone is null)
            {
                if (state != "on")
                {
                    // Packets of a microphone that was never opened (or could not be).
                    return;
                }

                try
                {
                    if (ScreenPlugin.TestMode)
                    {
                        _microphone = new RecordingMicrophone(Debug);
                        Emit("screen.mic", new JsonObject { ["state"] = "on", ["device"] = "test" });
                    }
                    else
                    {
                        _microphone = ScreenPlatform.Current.Microphone(_microphoneSetting, out var device);
                        AgentLog.Write("Microphone: playing into " + device);
                        Emit("screen.mic", new JsonObject { ["state"] = "on", ["device"] = device });
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException or NotSupportedException or ArgumentException)
                {
                    AgentLog.Write("Microphone: " + exception.Message);
                    Emit("screen.mic", new JsonObject { ["state"] = "failed", ["reason"] = exception.Message == "off" ? "off" : "nodevice" });
                }

                return;
            }

            if (frame.Payload.Length > 0)
            {
                _microphone.Packet(frame.Text("codec") ?? "pcm", frame.Payload);
            }
        }
    }

    // ---- sound ---------------------------------------------------------------------------------------

    public void Audio(bool on, string codec)
    {
        _audio?.Dispose();
        _audio = null;
        if (!on || !_running)
        {
            return;
        }

        var opus = codec == "opus";
        try
        {
            void Packet(byte[] packet) => Emit("screen.audio", new JsonObject { ["codec"] = opus ? "opus" : "pcm" }, packet);
            _audio = ScreenPlugin.TestMode ? new TestTone(opus, Packet) : ScreenPlatform.Current.Audio(opus, Packet);
        }
        catch (Exception exception)
        {
            AgentLog.Write("Screen sound: " + exception.Message);
            Emit("screen.status", new JsonObject { ["state"] = "nosound" });
        }
    }

    // ---- clipboard -----------------------------------------------------------------------------------

    private void OnClipboardChanged(ClipContent content)
    {
        switch (content.Kind)
        {
            case "text":
                Emit("screen.clip", new JsonObject { ["kind"] = "text" }, Encoding.UTF8.GetBytes(content.Text ?? ""));
                break;
            case "image" when content.Png is not null:
                Emit("screen.clip", new JsonObject { ["kind"] = "image" }, content.Png);
                break;
            case "files" when content.Files is { Count: > 0 } files:
                _clipToken = Guid.NewGuid().ToString("N");
                _clipFiles = files;
                var list = new JsonArray();
                foreach (var path in files)
                {
                    var file = new FileInfo(path);
                    list.Add(new JsonObject
                    {
                        ["name"] = file.Name,
                        ["size"] = file.Exists ? file.Length : 0,
                        ["folder"] = !file.Exists && Directory.Exists(path),
                    });
                }

                Emit("screen.clip", new JsonObject { ["kind"] = "files", ["token"] = _clipToken, ["files"] = list });
                break;
        }
    }

    public (JsonObject Data, byte[] Payload) ReadClipFile(string token, int index, long offset)
    {
        if (token.Length == 0 || token != _clipToken || index < 0 || index >= _clipFiles.Count)
        {
            throw new InvalidOperationException("This file is no longer on the machine's clipboard.");
        }

        using var stream = new FileStream(_clipFiles[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = Math.Clamp(offset, 0, stream.Length);
        var buffer = new byte[(int)Math.Min(AgentWire.ChunkSize, stream.Length - stream.Position)];
        stream.ReadExactly(buffer);
        return (new JsonObject { ["size"] = stream.Length, ["name"] = Path.GetFileName(_clipFiles[index]) }, buffer);
    }

    public void Clip(AgentFrame frame)
    {
        try
        {
            switch (frame.Op)
            {
                case "screen.clip.set":
                    // Text: small enough to come in one piece.
                    var text = AgentWire.Utf8(frame.Payload);
                    _clipboard.SetAsync(new ClipContent("text", Text: text)).ContinueWith(task => Pasted(task, frame.Bool("paste")));
                    break;
                case "screen.clip.begin":
                    BeginUpload(frame);
                    break;
                case "screen.clip.chunk":
                    Upload? target;
                    lock (_uploads)
                    {
                        _uploads.TryGetValue(frame.Text("id") ?? "", out target);
                    }

                    target?.Write(frame.Int("index"), frame.Long("offset"), frame.Payload.Span);
                    break;
                case "screen.clip.end":
                    EndUpload(frame.Text("id") ?? "");
                    break;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            AgentLog.Write("Screen clipboard: " + exception.Message);
            Emit("screen.status", new JsonObject { ["state"] = "clipfailed" });
        }
    }

    private void Pasted(Task set, bool paste)
    {
        if (set.IsFaulted)
        {
            AgentLog.Write("Screen clipboard: " + set.Exception?.InnerException?.Message);
            Emit("screen.status", new JsonObject { ["state"] = "clipfailed" });
            return;
        }

        if (paste && _running)
        {
            PressPaste();
        }

        Emit("screen.clip.done", new JsonObject { ["paste"] = paste });
    }

    private void BeginUpload(AgentFrame frame)
    {
        var id = frame.Text("id") ?? "";
        if (id.Length is 0 or > 64 || frame.Data?["files"] is not JsonArray files || files.Count is 0 or > 500)
        {
            throw new InvalidOperationException("Nothing to paste.");
        }

        var folder = Path.Combine(ClipboardFolder(), DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + id[..Math.Min(8, id.Length)]);
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in files.OfType<JsonObject>())
        {
            var name = SafeName(item["name"]?.GetValue<string>() ?? "Datei");
            var unique = name;
            for (var n = 2; !used.Add(unique); n++)
            {
                unique = Path.GetFileNameWithoutExtension(name) + $" ({n})" + Path.GetExtension(name);
            }

            paths.Add(Path.Combine(folder, unique));
        }

        lock (_uploads)
        {
            _uploads[id] = new Upload(frame.Text("kind") == "image" ? "image" : "files", paths, frame.Bool("paste"));
        }
    }

    private void EndUpload(string id)
    {
        Upload? upload;
        lock (_uploads)
        {
            _uploads.Remove(id, out upload);
        }

        if (upload is null)
        {
            return;
        }

        upload.Dispose();
        var content = upload.Kind == "image"
            ? new ClipContent("image", Png: File.ReadAllBytes(upload.Paths[0]))
            : new ClipContent("files", Files: upload.Paths);
        _clipboard.SetAsync(content).ContinueWith(task => Pasted(task, upload.Paste));
    }

    // Where pasted files land on the machine; older ones are tidied away. A helper running as SYSTEM puts them
    // into the signed-in person's temp folder - their Explorer has to read them.
    private static string ClipboardFolder()
    {
        var temp = ScreenPlugin.TestMode ? Path.GetTempPath() : ScreenPlatform.Current.ClipboardTemp();
        var root = Path.Combine(temp, "Matgate Agent", "Zwischenablage");
        Directory.CreateDirectory(root);
        foreach (var old in Directory.EnumerateDirectories(root).Where(folder => Directory.GetCreationTimeUtc(folder) < DateTime.UtcNow.AddDays(-1)))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return root;
    }

    private static string SafeName(string name)
    {
        name = Path.GetFileName(name.Replace('/', '\\'));
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "Datei" : name.Length > 120 ? name[..120] : name;
    }

    // ---- sending -------------------------------------------------------------------------------------

    private void Debug(string text) => Emit("screen.debug", new JsonObject { ["text"] = text });

    private void Emit(string op, JsonObject data, byte[]? payload = null)
    {
        data["session"] = Id;
        try
        {
            var frame = new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload ?? ReadOnlyMemory<byte>.Empty };
            _observe?.Invoke(frame);
            Send(frame).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or IOException)
        {
            // Matgate is gone; DetachAll ends the session.
        }
    }

    private sealed class Upload(string kind, IReadOnlyList<string> paths, bool paste) : IDisposable
    {
        private readonly Dictionary<int, FileStream> _open = [];

        public string Kind { get; } = kind;

        public IReadOnlyList<string> Paths { get; } = paths;

        public bool Paste { get; } = paste;

        public void Write(int index, long offset, ReadOnlySpan<byte> bytes)
        {
            if (index < 0 || index >= Paths.Count)
            {
                return;
            }

            lock (_open)
            {
                if (!_open.TryGetValue(index, out var stream))
                {
                    stream = new FileStream(Paths[index], FileMode.Create, FileAccess.Write, FileShare.Read);
                    _open[index] = stream;
                }

                stream.Position = offset;
                stream.Write(bytes);
            }
        }

        public void Dispose()
        {
            lock (_open)
            {
                foreach (var path in Paths.Where((_, index) => !_open.ContainsKey(index)))
                {
                    // An empty file sends no chunk at all.
                    if (!File.Exists(path))
                    {
                        File.WriteAllBytes(path, []);
                    }
                }

                foreach (var stream in _open.Values)
                {
                    stream.Dispose();
                }

                _open.Clear();
            }
        }
    }
}
