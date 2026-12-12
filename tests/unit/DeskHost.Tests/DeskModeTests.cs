using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Matgate.Agent.Screen;
using Xunit;

namespace Matgate.DeskHost.Tests;

// The mode of a session at the desk host (docs/thixdesk-plan.md, step 10): the question names it, "view" drops what would reach the machine (DeskGate), the viewer may ask for control and the
// person may take it back (DeskHandshake).
public sealed class DeskModeTests : IDisposable
{
    private const string Session = "viewer-session-1";

    private readonly string _downloads = Path.Combine(Path.GetTempPath(), "matgate-modes-" + Guid.NewGuid().ToString("N"));
    private readonly FrameLog _toViewer = new();
    private readonly RecordingScreen _screen = new();
    private readonly List<DeskRequest> _asked = [];
    private readonly List<DeskNotice> _notices = [];
    private TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    public DeskModeTests()
    {
        Handshake = new DeskHandshake(Ask, () => _now, () => "Abc234")
        {
            ControlRequestTimeout = TimeSpan.FromMilliseconds(400),
            ControlRefusedPause = TimeSpan.FromSeconds(10),
        };
        Gate = new DeskGate(_screen, Handshake, new DeskPolicy(), new DeskFiles(() => _downloads), notice => _notices.Add(notice));
    }

    private DeskHandshake Handshake { get; }

    private DeskGate Gate { get; }

    public void Dispose()
    {
        Gate.Detached(_toViewer.SendAsync);
        if (Directory.Exists(_downloads))
        {
            Directory.Delete(_downloads, recursive: true);
        }
    }

    private Task<bool> Ask(DeskRequest request)
    {
        lock (_asked)
        {
            _asked.Add(request);
        }

        _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _answer.Task;
    }

    private int Asked
    {
        get
        {
            lock (_asked)
            {
                return _asked.Count;
            }
        }
    }

    private DeskRequest LastAsked
    {
        get
        {
            lock (_asked)
            {
                return _asked[^1];
            }
        }
    }

    // What the machine's screen gets (the plugin behind the gate).
    private sealed class RecordingScreen : IAgentPlugin
    {
        public List<AgentFrame> Frames { get; } = [];

        public List<AgentFrame> Opens { get; } = [];

        public void Describe(JsonArray plugins, JsonObject hello) => plugins.Add(new JsonObject { ["id"] = "screen", ["kind"] = "screen" });

        public bool Answers(string op) => op is "screen.open";

        public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
        {
            Opens.Add(request);
            return Task.FromResult(new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = new JsonObject() });
        }

        public bool TakesEvent(string op) => op.StartsWith("screen.", StringComparison.Ordinal);

        public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
        {
            Frames.Add(frame);
            return Task.CompletedTask;
        }

        public void Detached(Func<AgentFrame, Task> send)
        {
        }

        public List<string> Ops => [.. Frames.Select(frame => frame.Op + (frame.Op == "screen.input" ? ":" + frame.Data?["t"] : ""))];
    }

    private static AgentFrame Frame(string op, JsonObject? data = null, byte[]? payload = null)
    {
        data ??= [];
        data["session"] = Session;
        return new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload ?? [] };
    }

    private Task Send(AgentFrame frame) => Gate.EventAsync(frame, _toViewer.SendAsync);

    // A viewer from the supporter's own invitation (no password), who asked for this mode and was let in; the screen is open.
    private async Task AcceptAndOpenAsync(string? mode)
    {
        var hello = new JsonObject { ["viewer"] = "Anna Meier", ["server"] = "Support", ["inviteOwner"] = true };
        if (mode is not null)
        {
            hello["mode"] = mode;
        }

        await Send(Frame(DeskOps.Hello, hello));
        await _toViewer.WaitFor(() => Asked == 1);
        _answer.SetResult(true);
        await _toViewer.NextAsync(DeskOps.Accepted);
        await Gate.AnswerAsync(new AgentFrame
        {
            Id = 1,
            Kind = "req",
            Op = "screen.open",
            Data = new JsonObject { ["session"] = Session, ["resolution"] = "auto", ["fitWidth"] = 1920, ["fitHeight"] = 1080, ["viewOnly"] = true },
        }, _toViewer.SendAsync, CancellationToken.None);
    }

    // ---- the question and the answer name the mode

    [Theory]
    [InlineData("view", "view")]
    [InlineData("control", "control")]
    [InlineData(null, "control")]
    [InlineData("whatever", "control")]
    public async Task The_question_to_the_person_names_what_the_viewer_wants_and_the_answer_says_what_the_session_is(string? asked, string expected)
    {
        await AcceptAndOpenAsync(asked);

        Assert.Equal((expected, DeskRequestKind.Access), (LastAsked.Mode, LastAsked.Kind));
        Assert.Equal(expected, Handshake.ViewerMode);
        Assert.Equal(expected == DeskModes.View, Handshake.IsViewOnly(Session));
    }

    [Fact]
    public async Task Desk_accepted_carries_the_mode_and_the_host_says_it_knows_the_modes_in_its_hello()
    {
        await Send(Frame(DeskOps.Hello, new JsonObject { ["viewer"] = "Anna", ["server"] = "S", ["inviteOwner"] = true, ["mode"] = "view" }));
        await _toViewer.WaitFor(() => Asked == 1);
        _answer.SetResult(true);
        var accepted = await _toViewer.NextAsync(DeskOps.Accepted);
        Assert.Equal((Session, DeskModes.View), (accepted.Text("session"), accepted.Text("mode")));

        var plugins = new JsonArray();
        var hello = new JsonObject();
        Gate.Describe(plugins, hello);
        // "anonymous" only from a program that opted in (DeskHandshake.AllowAnonymous), which this one did not.
        Assert.Equal([DeskApi.HostFeatureViewMode], hello["deskFeatures"]!.AsArray().Select(feature => feature!.GetValue<string>()));
    }

    // ---- what the host holds a watching viewer to

    [Fact]
    public async Task A_watching_viewer_gets_picture_and_sound_and_nothing_that_would_reach_the_machine()
    {
        await AcceptAndOpenAsync(DeskModes.View);

        // The machine's resolution stays, and the host does not leave the screen with a flag that would hold it to "view" for good.
        var open = Assert.Single(_screen.Opens).Data!;
        Assert.Equal(("native", 0, 0), (open["resolution"]!.GetValue<string>(), open["fitWidth"]!.GetValue<int>(), open["fitHeight"]!.GetValue<int>()));
        Assert.False(open.ContainsKey("viewOnly"));

        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 1, ["y"] = 2 }));
        await Send(Frame("screen.input", new JsonObject { ["t"] = "k", ["s"] = 30, ["d"] = true }));
        await Send(Frame("screen.sas"));
        await Send(Frame("screen.clip.set", new JsonObject { ["text"] = "x" }));
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "p1", ["kind"] = "image", ["files"] = new JsonArray(new JsonObject { ["name"] = "a.png", ["size"] = 3 }) }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "p1", ["index"] = 0, ["offset"] = 0 }, [1, 2, 3]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "p1" }));
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "f1", ["to"] = DeskSessionOps.ToDownloads, ["files"] = new JsonArray(new JsonObject { ["name"] = "a.txt", ["size"] = 2 }) }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "f1", ["index"] = 0, ["offset"] = 0 }, [65, 66]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "f1" }));
        await Send(Frame("screen.window", new JsonObject { ["id"] = "5" }));
        await Send(Frame("screen.pad", new JsonObject { ["slot"] = 0 }));
        await Send(Frame("screen.mic", new JsonObject { ["on"] = true }));
        Assert.Empty(_screen.Frames);
        Assert.False(Directory.Exists(_downloads) && Directory.EnumerateFileSystemEntries(_downloads).Any());
        Assert.Empty(_notices);

        // What leaves the machine as it is passes: the acknowledgement, the wish for a key picture, the sound, the list of windows - and the quality, without the machine's resolution.
        await Send(Frame("screen.ack", new JsonObject { ["seq"] = 3 }));
        await Send(Frame("screen.key"));
        await Send(Frame("screen.audio", new JsonObject { ["on"] = true }));
        await Send(Frame("screen.windows"));
        await Send(Frame("screen.config", new JsonObject { ["quality"] = "low", ["resolution"] = "1920x1080", ["fitWidth"] = 800, ["fitHeight"] = 600, ["maxWidth"] = 1280 }));
        Assert.Equal(["screen.ack", "screen.key", "screen.audio", "screen.windows", "screen.config"], _screen.Ops);
        var config = _screen.Frames[^1].Data!;
        Assert.Equal(("low", 1280), (config["quality"]!.GetValue<string>(), config["maxWidth"]!.GetValue<int>()));
        Assert.False(config.ContainsKey("resolution") || config.ContainsKey("fitWidth") || config.ContainsKey("fitHeight"));
    }

    [Fact]
    public async Task A_viewer_that_controls_is_not_held_back_and_keeps_the_resolution_it_asked_for()
    {
        await AcceptAndOpenAsync(DeskModes.Control);

        Assert.Equal(("auto", 1920), (_screen.Opens.Single().Data!["resolution"]!.GetValue<string>(), _screen.Opens.Single().Data!["fitWidth"]!.GetValue<int>()));
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 1, ["y"] = 2 }));
        await Send(Frame("screen.sas"));
        await Send(Frame("screen.config", new JsonObject { ["resolution"] = "1920x1080" }));
        Assert.Equal(["screen.input:m", "screen.sas", "screen.config"], _screen.Ops);
        Assert.Equal("1920x1080", _screen.Frames[^1].Data!["resolution"]!.GetValue<string>());
    }

    // ---- the request for control

    [Fact]
    public async Task A_request_for_control_asks_the_person_again_and_a_yes_gives_control()
    {
        await AcceptAndOpenAsync(DeskModes.View);
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m" }));
        Assert.Empty(_screen.Frames);

        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 2, "the second question");
        Assert.Equal((DeskModes.Control, DeskRequestKind.ControlRequest, "Anna Meier"), (LastAsked.Mode, LastAsked.Kind, LastAsked.Viewer));
        Assert.True(Handshake.ControlRequested);
        // Meanwhile it is still a watched session.
        Assert.Equal(DeskModes.View, Handshake.ViewerMode);

        _answer.SetResult(true);
        var mode = await _toViewer.NextAsync(DeskOps.Mode);
        Assert.Equal((Session, DeskModes.Control, DeskModeReasons.Granted), (mode.Text("session"), mode.Text("mode"), mode.Text("reason")));
        Assert.Equal(DeskModes.Control, Handshake.ViewerMode);
        Assert.False(Handshake.IsViewOnly(Session));
        Assert.False(Handshake.ControlRequested);

        await Send(Frame("screen.input", new JsonObject { ["t"] = "m" }));
        await Send(Frame("screen.sas"));
        Assert.Equal(["screen.input:m", "screen.sas"], _screen.Ops);
    }

    [Fact]
    public async Task A_no_is_declined_and_the_viewer_does_not_get_to_ask_again_at_once()
    {
        await AcceptAndOpenAsync(DeskModes.View);
        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 2);
        var question = LastAsked;

        _answer.SetResult(false);
        var declined = await _toViewer.NextAsync(DeskOps.Mode);
        Assert.Equal((DeskModes.View, DeskModeReasons.Declined), (declined.Text("mode"), declined.Text("reason")));
        Assert.True(Handshake.IsViewOnly(Session));
        // The question is closed for good.
        Assert.True(question.Cancelled.IsCancellationRequested);

        // Straight away again: the person is not bothered, the viewer is told no.
        await Send(Frame(DeskOps.RequestControl));
        Assert.Equal(DeskModeReasons.Declined, (await _toViewer.NextAsync(DeskOps.Mode)).Text("reason"));
        Assert.Equal(2, Asked);

        // After the pause the person is asked again.
        _now += TimeSpan.FromSeconds(11);
        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 3);
        _answer.SetResult(true);
        Assert.Equal(DeskModeReasons.Granted, (await _toViewer.NextAsync(DeskOps.Mode)).Text("reason"));
    }

    [Fact]
    public async Task Nobody_answering_is_a_timeout_the_question_closes_itself_and_the_session_stays_watching()
    {
        await AcceptAndOpenAsync(DeskModes.View);
        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 2);
        var question = LastAsked;

        var timeout = await _toViewer.NextAsync(DeskOps.Mode);
        Assert.Equal((DeskModes.View, DeskModeReasons.Timeout), (timeout.Text("mode"), timeout.Text("reason")));
        Assert.True(question.Cancelled.IsCancellationRequested);
        Assert.True(Handshake.IsViewOnly(Session));
        // A yes that comes too late counts for nothing.
        _answer.TrySetResult(true);
        await Task.Delay(100);
        Assert.True(Handshake.IsViewOnly(Session));
        Assert.Equal(0, _toViewer.Count(DeskOps.Denied));
    }

    [Fact]
    public async Task A_second_request_while_the_person_is_being_asked_is_not_asked_twice_and_a_request_in_control_says_control_again()
    {
        await AcceptAndOpenAsync(DeskModes.View);
        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 2);
        await Send(Frame(DeskOps.RequestControl));
        await Task.Delay(100);
        Assert.Equal(2, Asked);

        _answer.SetResult(true);
        await _toViewer.NextAsync(DeskOps.Mode);

        // Control already: the viewer is told so again, nobody is asked.
        await Send(Frame(DeskOps.RequestControl));
        Assert.Equal(DeskModes.Control, (await _toViewer.NextAsync(DeskOps.Mode)).Text("mode"));
        Assert.Equal(2, Asked);
    }

    [Fact]
    public async Task The_question_is_withdrawn_when_the_viewer_leaves_and_nothing_is_sent_to_it()
    {
        await AcceptAndOpenAsync(DeskModes.View);
        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 2);
        var question = LastAsked;

        await Send(Frame(DeskOps.Bye));
        Assert.True(question.Cancelled.IsCancellationRequested);
        await Task.Delay(100);
        Assert.Equal(0, _toViewer.Count(DeskOps.Mode));
        Assert.Null(Handshake.ViewerMode);
    }

    [Fact]
    public async Task A_request_in_a_session_that_was_not_let_in_or_for_another_session_does_nothing()
    {
        await Send(Frame(DeskOps.RequestControl));
        Assert.Equal(0, Asked);

        await AcceptAndOpenAsync(DeskModes.View);
        var other = Frame(DeskOps.RequestControl);
        other.Data!["session"] = "another-session";
        await Gate.EventAsync(other, _toViewer.SendAsync);
        await Task.Delay(50);
        Assert.Equal(1, Asked);
    }

    // ---- the person takes control back

    [Fact]
    public async Task The_person_takes_control_back_the_viewer_is_told_what_it_held_down_is_let_go_and_the_session_stays()
    {
        await AcceptAndOpenAsync(DeskModes.Control);
        await Send(Frame("screen.input", new JsonObject { ["t"] = "k", ["s"] = 29, ["d"] = true }));
        Assert.Equal(["screen.input:k"], _screen.Ops);
        // Files on their way are dropped too.
        await Send(Frame("screen.clip.begin", new JsonObject { ["id"] = "f1", ["to"] = DeskSessionOps.ToDownloads, ["files"] = new JsonArray(new JsonObject { ["name"] = "a.txt", ["size"] = 4 }) }));

        Assert.True(await Handshake.RevokeControlAsync());

        var revoked = await _toViewer.NextAsync(DeskOps.Mode);
        Assert.Equal((DeskModes.View, DeskModeReasons.Revoked), (revoked.Text("mode"), revoked.Text("reason")));
        Assert.Equal(DeskModes.View, Handshake.ViewerMode);
        Assert.True(Handshake.HasSession);
        // Nothing stays pressed: the screen is told to let go of everything (the input event "r").
        Assert.Equal("r", _screen.Frames.Last(frame => frame.Op == "screen.input").Data!["t"]!.GetValue<string>());

        // From now on the input is dropped, and so is the rest of what was on its way.
        _screen.Frames.Clear();
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m" }));
        await Send(Frame("screen.clip.chunk", new JsonObject { ["id"] = "f1", ["index"] = 0, ["offset"] = 0 }, [1, 2, 3, 4]));
        await Send(Frame("screen.clip.end", new JsonObject { ["id"] = "f1" }));
        Assert.Empty(_screen.Frames);
        Assert.False(Directory.Exists(_downloads) && Directory.EnumerateFiles(_downloads).Any());

        // It cannot be taken back twice, and the viewer may ask again (the person decides again).
        Assert.False(await Handshake.RevokeControlAsync());
        await Send(Frame(DeskOps.RequestControl));
        await _toViewer.WaitFor(() => Asked == 2);
        _answer.SetResult(true);
        Assert.Equal(DeskModeReasons.Granted, (await _toViewer.NextAsync(DeskOps.Mode)).Text("reason"));
    }

    [Fact]
    public async Task Taking_back_control_in_a_watched_session_changes_nothing()
    {
        await AcceptAndOpenAsync(DeskModes.View);

        Assert.False(await Handshake.RevokeControlAsync());
        Assert.Equal(0, _toViewer.Count(DeskOps.Mode));
    }

    [Fact]
    public void The_helper_of_a_service_is_not_told_the_mode_so_that_it_does_not_keep_watching_after_a_grant()
    {
        var open = new JsonObject { ["viewOnly"] = true, ["resolution"] = "native", ["fit"] = 0 };

        var data = ScreenPlugin.HelperOpenData(open, "s1");

        Assert.Equal("s1", data["session"]!.GetValue<string>());
        Assert.False(data.ContainsKey("viewOnly"));
        Assert.Equal("native", data["resolution"]!.GetValue<string>());
        // The frame itself is left as it was (the service still reads the mode from it).
        Assert.True(open["viewOnly"]!.GetValue<bool>());
    }
}
