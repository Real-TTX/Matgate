using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Xunit;

namespace Matgate.DeskHost.Tests;

// Step 11 B: while the person at the PC is asked about permanent access (and until the installation has ended) nothing of the viewer reaches the machine. A supporter in control mode could
// otherwise click "Erlauben" in the person's dialog - or the administrator question after it - himself.
public sealed class DeskGatePermanentInputTests : IDisposable
{
    private const string Session = "viewer-session-1";
    private const string Permit = DeskApi.PermitPrefix + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private readonly string _downloads = Path.Combine(Path.GetTempPath(), "matgate-permin-" + Guid.NewGuid().ToString("N"));
    private readonly FrameLog _toViewer = new();
    private readonly Screen _screen = new();
    private readonly DeskHandshake _handshake;
    private readonly DeskGate _gate;
    private readonly TaskCompletionSource<bool> _answerAccess = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<DeskPermanentResult> _install = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool> _answerPermanent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DeskGatePermanentInputTests()
    {
        _handshake = new DeskHandshake(_ => _answerAccess.Task, () => new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero), () => "Abc234");
        Permanent = new DeskPermanentHost(
            _ =>
            {
                _answerPermanent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _answerPermanent.Task;
            },
            (_, _) => _install.Task,
            _handshake.IsAccepted)
        {
            PermitWait = TimeSpan.FromMilliseconds(1500),
        };
        _gate = new DeskGate(_screen, _handshake, new DeskPolicy(), new DeskFiles(() => _downloads), null, Permanent);
    }

    private DeskPermanentHost Permanent { get; }

    public void Dispose()
    {
        _gate.Detached(_toViewer.SendAsync);
        if (Directory.Exists(_downloads))
        {
            Directory.Delete(_downloads, recursive: true);
        }
    }

    private sealed class Screen : IAgentPlugin
    {
        private readonly object _lock = new();
        private readonly List<AgentFrame> _frames = [];
        private readonly List<AgentFrame> _opens = [];

        public AgentFrame[] Opens
        {
            get
            {
                lock (_lock)
                {
                    return [.. _opens];
                }
            }
        }

        public string[] Ops
        {
            get
            {
                lock (_lock)
                {
                    return [.. _frames.Select(frame => frame.Op + (frame.Op == "screen.input" ? ":" + frame.Data?["t"] : ""))];
                }
            }
        }

        public void Describe(JsonArray plugins, JsonObject hello) => plugins.Add(new JsonObject { ["id"] = "screen", ["kind"] = "screen" });

        public bool Answers(string op) => op is "screen.open";

        public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _opens.Add(request);
            }

            return Task.FromResult(new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = new JsonObject() });
        }

        public bool TakesEvent(string op) => op.StartsWith("screen.", StringComparison.Ordinal);

        public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
        {
            lock (_lock)
            {
                _frames.Add(frame);
            }

            return Task.CompletedTask;
        }

        public void Detached(Func<AgentFrame, Task> send)
        {
        }
    }

    private static AgentFrame Frame(string op, JsonObject? data = null)
    {
        data ??= [];
        data["session"] = Session;
        return new AgentFrame { Kind = "evt", Op = op, Data = data };
    }

    private Task Send(AgentFrame frame) => _gate.EventAsync(frame, _toViewer.SendAsync);

    private Task Offer() => Send(Frame(DeskOps.OfferPermanent, new JsonObject { ["offer"] = "o1", ["supporter"] = "Anna Meier", ["server"] = "Matgate" }));

    private async Task AcceptControllingViewerAsync()
    {
        _answerAccess.SetResult(true);
        await Send(Frame(DeskOps.Hello, new JsonObject { ["viewer"] = "Anna Meier", ["server"] = "Matgate", ["inviteOwner"] = true, ["mode"] = "control" }));
        await _toViewer.NextAsync(DeskOps.Accepted);
        await _gate.AnswerAsync(new AgentFrame { Id = 1, Kind = "req", Op = "screen.open", Data = new JsonObject { ["session"] = Session, ["resolution"] = "auto", ["fitWidth"] = 1920, ["fitHeight"] = 1080 } },
            _toViewer.SendAsync, CancellationToken.None);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not come true.");
            await Task.Delay(10);
        }
    }

    private async Task SendEverythingAsync()
    {
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 640, ["y"] = 360 }));
        await Send(Frame("screen.input", new JsonObject { ["t"] = "b", ["b"] = 0, ["d"] = true }));
        await Send(Frame("screen.input", new JsonObject { ["t"] = "k", ["s"] = 28, ["d"] = true }));
        await Send(Frame("screen.sas"));
        await Send(Frame("screen.clip.set", new JsonObject { ["text"] = "x" }));
        await Send(Frame("screen.window", new JsonObject { ["id"] = "5" }));
        await Send(Frame("screen.pad", new JsonObject { ["slot"] = 0 }));
        await Send(Frame("screen.mic", new JsonObject { ["on"] = true }));
    }

    [Fact]
    public async Task While_the_question_is_open_the_viewers_input_does_not_reach_the_machine_and_afterwards_it_does_again()
    {
        await AcceptControllingViewerAsync();
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 1, ["y"] = 1 }));
        Assert.Equal(["screen.input:m"], _screen.Ops);

        await Offer();
        await Until(() => Permanent.Step == DeskPermanentStep.Asking);
        Assert.True(Permanent.InputPaused);

        // A key or button the viewer held down is let go the moment the question opens.
        await Until(() => _screen.Ops.Contains("screen.input:r"));
        var before = _screen.Ops.Length;

        // The supporter's click on "Erlauben", keys, Ctrl+Alt+Del, clipboard, windows: nothing arrives.
        await SendEverythingAsync();
        Assert.Equal(before, _screen.Ops.Length);

        // The picture is not cut off: what leaves the machine as it is still goes.
        await Send(Frame("screen.ack", new JsonObject { ["seq"] = 1 }));
        Assert.Equal("screen.ack", _screen.Ops[^1]);

        _answerPermanent.SetResult(false);
        await Until(() => !Permanent.InputPaused);
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 2, ["y"] = 2 }));
        Assert.Equal("screen.input:m", _screen.Ops[^1]);
    }

    [Fact]
    public async Task After_a_yes_the_input_stays_dropped_until_the_installation_has_ended()
    {
        await AcceptControllingViewerAsync();
        await Offer();
        await Until(() => Permanent.Step == DeskPermanentStep.Asking);
        _answerPermanent.SetResult(true);
        await Until(() => _toViewer.Count(DeskOps.PermanentReply) == 1);
        Assert.True(Permanent.InputPaused);

        await Send(Frame(DeskOps.Permit, new JsonObject { ["offer"] = "o1", ["permit"] = Permit, ["expiresIn"] = 600 }));
        await Until(() => Permanent.Step == DeskPermanentStep.Installing);
        var before = _screen.Ops.Length;
        await SendEverythingAsync();
        Assert.Equal(before, _screen.Ops.Length);
        Assert.True(Permanent.InputPaused);

        _install.SetResult(new DeskPermanentResult(true));
        await Until(() => Permanent.Step == DeskPermanentStep.Done);
        Assert.False(Permanent.InputPaused);
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 3, ["y"] = 3 }));
        Assert.Equal("screen.input:m", _screen.Ops[^1]);
    }

    [Fact]
    public async Task A_yes_whose_permit_never_comes_does_not_hold_the_input_for_good()
    {
        await AcceptControllingViewerAsync();
        await Offer();
        await Until(() => Permanent.Step == DeskPermanentStep.Asking);
        _answerPermanent.SetResult(true);
        await Until(() => Permanent.InputPaused && _toViewer.Count(DeskOps.PermanentReply) == 1);

        await Until(() => !Permanent.InputPaused);
        Assert.Equal(DeskPermanentStep.Idle, Permanent.Step);
        await Send(Frame("screen.input", new JsonObject { ["t"] = "m", ["x"] = 4, ["y"] = 4 }));
        Assert.Equal("screen.input:m", _screen.Ops[^1]);
    }

    [Fact]
    public async Task A_screen_that_is_opened_during_the_question_keeps_the_machines_resolution()
    {
        await AcceptControllingViewerAsync();
        await Offer();
        await Until(() => Permanent.InputPaused);

        await _gate.AnswerAsync(new AgentFrame { Id = 2, Kind = "req", Op = "screen.open", Data = new JsonObject { ["session"] = Session, ["resolution"] = "800x600", ["fitWidth"] = 800, ["fitHeight"] = 600 } },
            _toViewer.SendAsync, CancellationToken.None);
        var open = _screen.Opens[^1].Data!;
        Assert.Equal(("native", 0), (open["resolution"]!.GetValue<string>(), open["fitWidth"]!.GetValue<int>()));
    }
}
