using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Xunit;

namespace Matgate.DeskHost.Tests;

// Step 10 (docs/thixdesk-plan.md) with the real thing on both sides: the desk host (DeskHost with the agent's real screen in test mode, which reports input instead of doing it) against Matgate's
// server side (DeskRelay and the endpoints on a real listener) and a fake viewer.
public sealed partial class DeskHostEndToEndTests
{
    private const string KeyOne = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string KeyTwo = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    // The texts the screen reports for what reached "the machine" (input in test mode is reported as screen.debug).
    private static async Task<List<string>> ReportedUntilAsync(Viewer viewer, string stopAfter)
    {
        var reports = new List<string>();
        using var deadline = new CancellationTokenSource(Wait);
        while (true)
        {
            var frame = await viewer.ExpectAnyAsync(deadline.Token, "screen.debug", "desk.mode");
            if (frame.Op == "screen.debug")
            {
                reports.Add(frame.Text("text") ?? "");
                if (reports[^1] == stopAfter)
                {
                    return reports;
                }
            }
        }
    }

    [Fact]
    public async Task A_viewer_that_watches_is_asked_about_looking_cannot_steer_may_ask_for_control_and_the_person_takes_it_back()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.View });
        await Until(() => running.Questions.Asked.Count == 1);

        // The person at the machine is asked about looking - the question says so.
        Assert.Equal((DeskModes.View, DeskRequestKind.Access), (running.Questions.Asked[0].Mode, running.Questions.Asked[0].Kind));
        running.Questions.Answer.SetResult(true);
        Assert.Equal(DeskModes.View, (await viewer.ExpectAsync(DeskOps.Accepted)).Text("mode"));
        var start = await viewer.ExpectAsync(DeskOps.Mode);
        Assert.Equal((DeskModes.View, DeskModeReasons.Start), (start.Text("mode"), start.Text("reason")));
        await viewer.ExpectAsync("screen.ready");
        Assert.Equal(DeskModes.View, running.Host.ViewerMode);

        // The screen was opened as a watched one; nothing of this reaches the machine - the server drops it, the host would too. (Both are held to it: the server is tested in DeskServer.Tests,
        // the host in DeskModeTests; what this test shows is that the two together do not let it through.)
        await viewer.SendAsync("screen.input", new JsonObject { ["t"] = "m", ["x"] = 1, ["y"] = 2 });

        // Asking for control: the person is asked again, this time about steering.
        await viewer.SendAsync(DeskOps.RequestControl);
        await Until(() => running.Questions.Asked.Count == 2);
        Assert.Equal((DeskModes.Control, DeskRequestKind.ControlRequest), (running.Questions.Asked[1].Mode, running.Questions.Asked[1].Kind));
        Assert.True(running.Host.ControlRequested);
        running.Questions.Answer.SetResult(true);
        var granted = await viewer.ExpectAnyAsync(DeskOps.Mode);
        Assert.Equal((DeskModes.Control, DeskModeReasons.Granted), (granted.Text("mode"), granted.Text("reason")));
        Assert.Equal(DeskModes.Control, running.Host.ViewerMode);

        await viewer.SendAsync("screen.input", new JsonObject { ["t"] = "m", ["x"] = 7, ["y"] = 8 });
        var reported = await ReportedUntilAsync(viewer, "move 7,8");
        // The move of the watching time never reached the machine.
        Assert.DoesNotContain("move 1,2", reported);

        // The person takes control back: the viewer is told, the session stays, input is dropped again.
        Assert.True(await running.Host.RevokeControlAsync());
        var revoked = await viewer.ExpectAnyAsync(DeskOps.Mode);
        Assert.Equal((DeskModes.View, DeskModeReasons.Revoked), (revoked.Text("mode"), revoked.Text("reason")));
        Assert.Equal(DeskModes.View, running.Host.ViewerMode);
        Assert.True(running.Host.HasSession);
        await viewer.SendAsync("screen.input", new JsonObject { ["t"] = "m", ["x"] = 9, ["y"] = 9 });
        // Dropped: events are handled in order, so the move is gone by the time the next request is answered - and a move after the yes shows what did reach the machine.
        await viewer.SendAsync(DeskOps.RequestControl);
        await Until(() => running.Questions.Asked.Count == 3);
        running.Questions.Answer.SetResult(true);
        Assert.Equal(DeskModeReasons.Granted, (await viewer.ExpectAnyAsync(DeskOps.Mode)).Text("reason"));
        await viewer.SendAsync("screen.input", new JsonObject { ["t"] = "m", ["x"] = 3, ["y"] = 3 });
        Assert.DoesNotContain("move 9,9", await ReportedUntilAsync(viewer, "move 3,3"));

        // The journal says how the session started and that control was given in it.
        await viewer.Socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => _journal.Recent(5).Any(entry => entry.Ended is not null));
        var entry = _journal.Recent(5).First();
        Assert.Equal(("accepted", DeskModes.View, true), (entry.Outcome, entry.Mode, entry.ControlGranted));
    }

    [Fact]
    public async Task A_viewer_that_asks_for_control_at_the_start_is_asked_about_steering_and_a_no_is_a_denial()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.Control });
        await Until(() => running.Questions.Asked.Count == 1);

        Assert.Equal(DeskModes.Control, running.Questions.Asked[0].Mode);
        running.Questions.Answer.SetResult(false);
        Assert.Equal(DeskDeniedReasons.Declined, (await viewer.ExpectAsync(DeskOps.Denied)).Text("reason"));
    }

    [Fact]
    public async Task A_viewer_from_before_the_modes_asks_for_control_without_saying_so_and_gets_no_extra_frame()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => running.Questions.Asked.Count == 1);

        Assert.Equal(DeskModes.Control, running.Questions.Asked[0].Mode);
        running.Questions.Answer.SetResult(true);
        Assert.Equal(DeskModes.Control, (await viewer.ExpectAsync(DeskOps.Accepted)).Text("mode"));
        // The next thing that comes is the screen, no desk.mode.
        await viewer.ExpectAsync("screen.ready");
    }

    // ---- the fixed id of a PC

    [Fact]
    public async Task A_host_with_the_key_of_its_PC_gets_the_same_id_every_time_it_starts_and_says_so()
    {
        var first = await StartHostAsync(pcKey: KeyOne);
        var id = first.Host.DeskId;
        Assert.True(first.Host.IdIsFixed);
        Assert.Equal(90, first.Host.IdKeptDays);

        // Closed (the way QuickDesk ends) and started again: the same id; another PC gets another one.
        _stops[^1].Cancel();
        await first.Task.WaitAsync(Wait);
        await Until(() => _registry.Find(id)?.IsConnected != true);
        var second = await StartHostAsync(pcKey: KeyOne);
        Assert.Equal(id, second.Host.DeskId);
        var other = await StartHostAsync(pcKey: KeyTwo);
        Assert.NotEqual(id, other.Host.DeskId);

        // Without a key (no machine id): a random id that is not the PC's.
        var anonymous = await StartHostAsync();
        Assert.False(anonymous.Host.IdIsFixed);
        Assert.Null(anonymous.Host.IdKeptDays);
    }

    [Fact]
    public async Task A_second_host_of_the_same_PC_is_told_the_id_is_in_use_and_takes_a_random_id_for_this_start()
    {
        var first = await StartHostAsync(pcKey: KeyOne);
        var firstStop = _stops[^1];

        // The server says 409 id_in_use; the host does not wait for the first one to go (another Windows user, a program that cannot be asked): it asks again without the key, is online
        // with an id of its own for this start and says that the fixed id is busy.
        var second = await StartHostAsync(pcKey: KeyOne);
        Assert.Equal(DeskState.Online, second.Host.State);
        Assert.NotEqual(first.Host.DeskId, second.Host.DeskId);
        Assert.False(second.Host.IdIsFixed);
        Assert.True(second.Host.FixedIdBusy);
        Assert.Null(second.Host.Problem);
        Assert.False(first.Host.FixedIdBusy);
        Assert.True(first.Host.State == DeskState.Online && _registry.Find(first.Host.DeskId)!.IsConnected);
        firstStop.Cancel();
        await first.Task.WaitAsync(Wait);
    }
}
