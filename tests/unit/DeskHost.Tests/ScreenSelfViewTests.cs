using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Screen;
using Xunit;

namespace Matgate.DeskHost.Tests;

// The monitors of the screen in test mode (TestDisplay) are shared by the whole process: these tests change their resolution, so they run alone.
[CollectionDefinition("test display", DisableParallelization = true)]
public sealed class TestDisplayCollection
{
}

// The agent's screen in test mode (a generated picture, TestDisplay instead of the real monitor, input reported instead of done): the viewer at its own PC, the guard of "auto",
// moves scaled from the picture size they were computed for, the monitor list told again when it changes, and the resolution put back when the viewer leaves.
[Collection("test display")]
public sealed class ScreenSelfViewTests
{
    private static AgentFrame Open(string session, JsonObject data)
    {
        data["session"] = session;
        data["picture"] = "tiles";
        data["quality"] = "auto";
        return new AgentFrame { Id = 1, Kind = "req", Op = "screen.open", Data = data };
    }

    private static AgentFrame Evt(string session, string op, JsonObject data)
    {
        data["session"] = session;
        return new AgentFrame { Kind = "evt", Op = op, Data = data };
    }

    // Everything the screen reported in screen.debug so far (and takes them out of the log).
    private static async Task<List<string>> DebugAsync(FrameLog log, int settle = 300)
    {
        await Task.Delay(settle);
        var reported = new List<string>();
        while (log.Count("screen.debug") > 0)
        {
            reported.Add((await log.NextAsync("screen.debug")).Text("text") ?? "");
        }

        return reported;
    }

    private static async Task<AgentFrame> MonitorWhereAsync(FrameLog log, Func<AgentFrame, bool> wanted)
    {
        var deadline = DateTime.UtcNow + FrameLog.Wait;
        while (DateTime.UtcNow < deadline)
        {
            var frame = await log.NextAsync("screen.monitor");
            if (wanted(frame))
            {
                return frame;
            }
        }

        throw new TimeoutException("No such screen.monitor.");
    }

    [Fact]
    public async Task A_viewer_at_its_own_PC_is_recognised_and_auto_changes_nothing()
    {
        const string session = "self-view-session-1";
        const string mark = "mgselftest01";
        TestWindowList.Extra[9001] = ("Sitzungen · MatDesk · " + mark + " - Brave", new WindowBounds(100, 80, 900, 560));
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        try
        {
            // "auto" with a picture area smaller than the monitor: without the mark this would be 800 x 600 at once.
            await screen.OpenAsync(Open(session, new JsonObject { ["resolution"] = "auto", ["fitWidth"] = 1000, ["fitHeight"] = 700, [ScreenFrames.SelfMark] = mark }), log.SendAsync);

            var self = await log.NextAsync(ScreenFrames.SelfEvent);
            Assert.True(self.Bool(ScreenFrames.SelfView));
            Assert.Equal(0, self.Int(ScreenFrames.ViewerMonitor, -9));
            Assert.Equal(0, self.Int("monitor", -9));

            var monitor = await MonitorWhereAsync(log, frame => frame.Bool(ScreenFrames.SelfView));
            Assert.Equal("self", monitor.Text(ScreenFrames.ResolutionHeld));
            Assert.Equal(1280, monitor.Int("width"));

            // Asked again (the viewer's window changed): still nothing.
            screen.Event(Evt(session, "screen.config", new JsonObject { ["resolution"] = "auto", ["fitWidth"] = 900, ["fitHeight"] = 600 }));
            var reported = await DebugAsync(log, 600);
            Assert.DoesNotContain(reported, line => line.StartsWith("display ", StringComparison.Ordinal));
            Assert.Equal((1280, 720), TestDisplay.Size(0));

            // A mode chosen by hand still applies.
            screen.Event(Evt(session, "screen.config", new JsonObject { ["resolution"] = "1024x768", [ScreenFrames.FitUser] = true }));
            await new FrameLog().WaitFor(() => TestDisplay.Size(0) == (1024, 768), "the chosen mode");
        }
        finally
        {
            screen.Event(Evt(session, "screen.close", new JsonObject()));
            TestWindowList.Extra.TryRemove(9001, out _);
        }

        await new FrameLog().WaitFor(() => TestDisplay.Size(0) == (1280, 720), "the resolution put back");
    }

    [Fact]
    public async Task Auto_does_not_chase_a_shrinking_picture_but_follows_the_person_and_puts_it_back_at_the_end()
    {
        const string session = "auto-guard-session-1";
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        try
        {
            // 1280 x 720, a picture area of 1000 x 700: 800 x 600 is the largest mode that fits - the one automatic shrink.
            await screen.OpenAsync(Open(session, new JsonObject { ["resolution"] = "auto", ["fitWidth"] = 1000, ["fitHeight"] = 700 }), log.SendAsync);
            await log.WaitFor(() => TestDisplay.Size(0) == (800, 600), "the first fit");
            await MonitorWhereAsync(log, frame => frame.Int("width") == 800);

            // The picture area changed right after, by itself (the viewer's own window on that monitor): not followed - it waits.
            screen.Event(Evt(session, "screen.config", new JsonObject { ["resolution"] = "auto", ["fitWidth"] = 1300, ["fitHeight"] = 1000 }));
            var held = await MonitorWhereAsync(log, frame => frame.Text(ScreenFrames.ResolutionHeld) == "hold");
            Assert.Equal(800, held.Int("width"));
            Assert.Equal((800, 600), TestDisplay.Size(0));

            // The monitor list changed with the resolution: told again.
            var monitors = await log.NextAsync(ScreenFrames.MonitorsEvent);
            var list = monitors.Data!["monitors"]!.AsArray();
            Assert.Equal(800, list[0]!["width"]!.GetValue<int>());
            Assert.Equal(800, list[1]!["left"]!.GetValue<int>());
            Assert.True(list[0]!["primary"]!.GetValue<bool>());

            // The person resized the window: followed at once.
            screen.Event(Evt(session, "screen.config", new JsonObject { ["resolution"] = "auto", ["fitWidth"] = 1300, ["fitHeight"] = 1100, [ScreenFrames.FitUser] = true }));
            await log.WaitFor(() => TestDisplay.Size(0) == (1280, 1024), "the person's fit");
        }
        finally
        {
            screen.Event(Evt(session, "screen.close", new JsonObject()));
        }

        await new FrameLog().WaitFor(() => TestDisplay.Size(0) == (1280, 720), "the resolution put back");
    }

    [Fact]
    public async Task A_move_lands_where_it_was_meant_on_the_picture_it_was_computed_for()
    {
        const string session = "move-session-1";
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        try
        {
            await screen.OpenAsync(Open(session, new JsonObject { ["resolution"] = "native" }), log.SendAsync);
            await log.NextAsync("screen.monitor");

            // Computed for a picture twice the size: the middle stays the middle.
            screen.Event(Evt(session, "screen.input", new JsonObject { ["t"] = "m", ["x"] = 1280, ["y"] = 720, ["w"] = 2560, ["h"] = 1440 }));
            // Without w/h (an older viewer): as it is.
            screen.Event(Evt(session, "screen.input", new JsonObject { ["t"] = "m", ["x"] = 10, ["y"] = 20 }));
            var deadline = DateTime.UtcNow + FrameLog.Wait;
            var moves = new List<string>();
            while (moves.Count < 2 && DateTime.UtcNow < deadline)
            {
                moves.AddRange((await DebugAsync(log, 100)).Where(line => line.StartsWith("move ", StringComparison.Ordinal)));
            }

            Assert.Equal(new[] { "move 640,360", "move 10,20" }, moves);
        }
        finally
        {
            screen.Event(Evt(session, "screen.close", new JsonObject()));
        }
    }

    [Fact]
    public async Task The_host_app_is_told_which_monitor_is_shown_and_when_that_changes()
    {
        const string session = "viewed-monitor-session-1";
        var screen = new ScreenPlugin(new AgentCoreConfig());
        // DeskHost passes it on (ThixDesk's and QuickDesk's notice goes around that monitor): its own Changed, its own ViewedMonitor.
        var host = new Matgate.Agent.Desk.DeskHost(new Matgate.Agent.Desk.DeskHostOptions { Server = new Uri("http://127.0.0.1:1"), Confirm = _ => Task.FromResult(false), Screen = screen });
        var changes = 0;
        host.Changed += () => Interlocked.Increment(ref changes);
        var log = new FrameLog();
        try
        {
            Assert.Null(host.ViewedMonitor);
            await screen.OpenAsync(Open(session, new JsonObject { ["resolution"] = "native" }), log.SendAsync);
            await log.WaitFor(() => host.ViewedMonitor is { Name: "TEST1" }, "the primary monitor shown");
            Assert.Equal((0, 0, 1280, 720), (host.ViewedMonitor!.Value.Left, host.ViewedMonitor.Value.Top, host.ViewedMonitor.Value.Width, host.ViewedMonitor.Value.Height));
            Assert.True(Volatile.Read(ref changes) >= 1);

            // The viewer switches to the other monitor: told, with its place.
            var before = Volatile.Read(ref changes);
            screen.Event(Evt(session, "screen.config", new JsonObject { ["monitor"] = 1 }));
            await log.WaitFor(() => host.ViewedMonitor is { Name: "TEST2" }, "the second monitor shown");
            Assert.Equal(1280, host.ViewedMonitor!.Value.Left);
            Assert.True(Volatile.Read(ref changes) > before);
        }
        finally
        {
            screen.Event(Evt(session, "screen.close", new JsonObject()));
        }

        // Nobody looks any more: nothing shown.
        await new FrameLog().WaitFor(() => host.ViewedMonitor is null, "nothing shown");
    }

    [Fact]
    public async Task Without_a_monitor_asked_for_the_primary_one_is_shown()
    {
        const string session = "primary-session-1";
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        try
        {
            var opened = await screen.OpenAsync(Open(session, new JsonObject { ["monitor"] = -1 }), log.SendAsync);
            Assert.Equal(0, opened.Int("monitor", -9));
            var monitors = opened.Data!["monitors"]!.AsArray();
            Assert.Equal(2, monitors.Count);
            Assert.True(monitors[0]!["primary"]!.GetValue<bool>());
            Assert.Equal(1280, monitors[1]!["left"]!.GetValue<int>());

            var monitor = await log.NextAsync("screen.monitor");
            Assert.Equal("TEST1", monitor.Text("monitorName"));
            Assert.True(monitor.Bool("primary"));
            Assert.Equal(2, monitor.Data!["monitors"]!.AsArray().Count);
        }
        finally
        {
            screen.Event(Evt(session, "screen.close", new JsonObject()));
        }
    }
}
