using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mat.Desk.Server.Tests;

// Step 10 (docs/thixdesk-plan.md): the mode of a session - "view" (watching) and "control" - held by the server, asked for and taken back during the session.
public sealed partial class DeskServerTests
{
    private const string Session = "session-view-1";

    // A host that knows the modes, a viewer of Sue's that asks for "view", the handshake done up to and including screen.ready.
    private async Task<(ClientWebSocket Host, ClientWebSocket Viewer, string DeskId)> OpenWatchingAsync(string? mode = DeskModes.View, bool hostKnowsModes = true, string hostSays = DeskModes.View, string extraQuery = "")
    {
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        var registered = await RegisterAsync();
        var host = await ConnectHostAsync(registered.AttachToken, hostKnowsModes);
        await EventuallyAsync(() => SessionsAsync(boss), list => list.Count > 0);
        var viewer = await ConnectViewerAsync(sue, registered.DeskId, Session, extraQuery);
        await SendAsync(viewer, DeskOps.Hello, mode is null ? null : new JsonObject { ["mode"] = mode });
        await ExpectAsync(host, DeskOps.Hello);
        await SendAsync(host, DeskOps.Accepted, new JsonObject { ["session"] = Session, ["mode"] = hostSays });
        return (host, viewer, registered.DeskId);
    }

    private static async Task OpenScreenAsync(ClientWebSocket host, ClientWebSocket viewer)
    {
        var open = await ExpectAsync(host, "screen.open");
        await SendAsync(host, "screen.open", new JsonObject { ["width"] = 1280, ["height"] = 720 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");
    }

    private static JsonObject Input() => new() { ["session"] = Session, ["t"] = "m", ["x"] = 1, ["y"] = 2 };

    [Fact]
    public async Task The_mode_goes_to_the_host_with_the_greeting_and_the_server_drops_a_watching_viewers_input_before_it_reaches_the_host()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        var registered = await RegisterAsync();
        using var host = await ConnectHostAsync(registered.AttachToken, knowsModes: true);
        await EventuallyAsync(() => SessionsAsync(boss), list => list.Count > 0);
        using var viewer = await ConnectViewerAsync(sue, registered.DeskId, Session, "&resolution=auto&fitWidth=1920&fitHeight=1080");

        await SendAsync(viewer, DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.View });
        var hello = await ExpectAsync(host, DeskOps.Hello);
        Assert.Equal((DeskModes.View, "Sue Support"), (hello.Data!["mode"]!.GetValue<string>(), hello.Data["viewer"]!.GetValue<string>()));

        await SendAsync(host, DeskOps.Accepted, new JsonObject { ["session"] = Session, ["mode"] = DeskModes.View });
        // The viewer is told the mode that counts, and - because it named one - once more as desk.mode, where a page that only sees what follows the acceptance finds it.
        Assert.Equal(DeskModes.View, (await ExpectAsync(viewer, DeskOps.Accepted)).Data!["mode"]!.GetValue<string>());
        var start = (await ExpectAsync(viewer, DeskOps.Mode)).Data!;
        Assert.Equal((DeskModes.View, DeskModeReasons.Start), (start["mode"]!.GetValue<string>(), start["reason"]!.GetValue<string>()));

        // The screen opens as a watched one: the machine's resolution stays (whatever the address said), and the host is told it is only watched.
        var open = await ExpectAsync(host, "screen.open");
        Assert.True(open.Data!["viewOnly"]!.GetValue<bool>());
        Assert.Equal(("native", 0, 0), (open.Data["resolution"]!.GetValue<string>(), open.Data["fitWidth"]!.GetValue<int>(), open.Data["fitHeight"]!.GetValue<int>()));
        await SendAsync(host, "screen.open", new JsonObject { ["width"] = 1280 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");

        // What would act on the machine is dropped; what leaves it as it is goes through - in order, nothing in between.
        await SendAsync(viewer, "screen.input", Input());
        await SendAsync(viewer, "screen.sas", new JsonObject());
        await SendAsync(viewer, "screen.clip.set", new JsonObject { ["text"] = "x" });
        await SendAsync(viewer, "screen.clip.begin", new JsonObject { ["id"] = "f1", ["to"] = "downloads", ["files"] = new JsonArray(new JsonObject { ["name"] = "a.txt", ["size"] = 1 }) });
        await SendAsync(viewer, "screen.window", new JsonObject { ["id"] = "5" });
        await SendAsync(viewer, "screen.key", new JsonObject());
        await SendAsync(viewer, "screen.config", new JsonObject { ["quality"] = "low", ["resolution"] = "1920x1080", ["fitWidth"] = 800, ["fitHeight"] = 600 });
        await SendAsync(viewer, "screen.windows", new JsonObject());
        await SendAsync(viewer, "screen.audio", new JsonObject { ["on"] = true });
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 3 });

        await ExpectAsync(host, "screen.key");
        var config = (await ExpectAsync(host, "screen.config")).Data!;
        Assert.Equal("low", config["quality"]!.GetValue<string>());
        // Watching does not change the machine's resolution either.
        Assert.False(config.ContainsKey("resolution") || config.ContainsKey("fitWidth") || config.ContainsKey("fitHeight"));
        // The list of windows is one of the things a watching viewer may ask for (ViewOnly), at the server as at the host.
        await ExpectAsync(host, "screen.windows");
        await ExpectAsync(host, "screen.audio");
        Assert.Equal(3, (await ExpectAsync(host, "screen.ack")).Data!["seq"]!.GetValue<int>());

        // The pages of the host program see the session with its mode, and the journal keeps it.
        var running = Assert.Single(_app.Services.GetRequiredService<DeskService>().ActiveSessions());
        Assert.Equal((DeskModes.View, "Sue Support"), (running.Mode, running.Viewer));
        Assert.Equal(DeskModes.View, Assert.Single(await SessionsAsync(boss)).ActiveMode);

        await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        var log = await EventuallyAsync(() => Task.FromResult(_memory.Recent(5)), entries => entries.Any(item => item.Ended is not null));
        var entry = Assert.Single(log);
        Assert.Equal(("accepted", DeskModes.View, false), (entry.Outcome, entry.Mode, entry.ControlGranted));
    }

    [Fact]
    public async Task A_viewer_that_names_no_mode_is_a_viewer_from_before_the_modes_and_gets_exactly_what_it_always_got()
    {
        var (host, viewer, _) = await OpenWatchingAsync(mode: null, hostKnowsModes: false, hostSays: DeskModes.Control);
        using var _1 = host;
        using var _2 = viewer;

        // desk.accepted carries the mode (an extra field), but no desk.mode follows: the next frame is the screen.
        Assert.Equal(DeskModes.Control, (await ExpectAsync(viewer, DeskOps.Accepted)).Data!["mode"]!.GetValue<string>());
        var open = await ExpectAsync(host, "screen.open");
        Assert.False(open.Data!.ContainsKey("viewOnly"));
        await SendAsync(host, "screen.open", new JsonObject { ["width"] = 1 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");
        await SendAsync(viewer, "screen.input", Input());
        Assert.Equal("m", (await ExpectAsync(host, "screen.input")).Data!["t"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_host_that_does_not_know_the_modes_is_not_asked_for_view_but_for_control_it_works_as_before()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        var registered = await RegisterAsync();
        using var host = await ConnectHostAsync(registered.AttachToken, knowsModes: false);
        var seen = await EventuallyAsync(() => SessionsAsync(boss), list => list.Count > 0);
        Assert.False(Assert.Single(seen).ViewMode);

        using var viewer = await ConnectViewerAsync(sue, registered.DeskId, Session);
        await SendAsync(viewer, DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.View });

        // The host never hears of it (it would let a watcher steer): the viewer is told in words the program can show.
        var denied = (await ExpectAsync(viewer, DeskOps.Denied)).Data!;
        Assert.Equal(DeskDeniedReasons.ViewUnsupported, denied["reason"]!.GetValue<string>());
        var log = await EventuallyAsync(() => Task.FromResult(_memory.Recent(5)), entries => entries.Any(item => item.Ended is not null));
        Assert.Equal(("view_unsupported", DeskModes.View), (log[0].Outcome, log[0].Mode));
    }

    [Fact]
    public async Task The_server_goes_by_what_was_asked_for_even_when_the_host_says_control()
    {
        var (host, viewer, _) = await OpenWatchingAsync(hostSays: DeskModes.Control);
        using var _1 = host;
        using var _2 = viewer;

        Assert.Equal(DeskModes.View, (await ExpectAsync(viewer, DeskOps.Accepted)).Data!["mode"]!.GetValue<string>());
        await ExpectAsync(viewer, DeskOps.Mode);
        await OpenScreenAsync(host, viewer);
        await SendAsync(viewer, "screen.input", Input());
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 1 });
        await ExpectAsync(host, "screen.ack");
    }

    [Fact]
    public async Task A_host_that_lets_the_viewer_in_with_less_than_it_asked_for_makes_the_session_a_watched_one()
    {
        var (host, viewer, _) = await OpenWatchingAsync(mode: DeskModes.Control, hostSays: DeskModes.View);
        using var _1 = host;
        using var _2 = viewer;

        Assert.Equal(DeskModes.View, (await ExpectAsync(viewer, DeskOps.Accepted)).Data!["mode"]!.GetValue<string>());
        Assert.Equal(DeskModes.View, (await ExpectAsync(viewer, DeskOps.Mode)).Data!["mode"]!.GetValue<string>());
        var open = await ExpectAsync(host, "screen.open");
        Assert.True(open.Data!["viewOnly"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_request_for_control_goes_to_the_host_a_yes_lets_the_input_through_and_taking_it_back_stops_it_again()
    {
        var (host, viewer, deskId) = await OpenWatchingAsync();
        using var _1 = host;
        using var _2 = viewer;
        await ExpectAsync(viewer, DeskOps.Accepted);
        await ExpectAsync(viewer, DeskOps.Mode);
        await OpenScreenAsync(host, viewer);

        await SendAsync(viewer, DeskOps.RequestControl);
        Assert.Equal(Session, (await ExpectAsync(host, DeskOps.RequestControl)).Data!["session"]!.GetValue<string>());

        // The person at the host said yes.
        await SendAsync(host, DeskOps.Mode, new JsonObject { ["session"] = Session, ["mode"] = DeskModes.Control, ["reason"] = DeskModeReasons.Granted });
        var granted = (await ExpectAsync(viewer, DeskOps.Mode)).Data!;
        Assert.Equal((DeskModes.Control, DeskModeReasons.Granted), (granted["mode"]!.GetValue<string>(), granted["reason"]!.GetValue<string>()));
        Assert.Equal(DeskModes.Control, Assert.Single(await SessionsAsync(Token(MemoryDirectory.Boss))).ActiveMode);
        await SendAsync(viewer, "screen.input", Input());
        Assert.Equal("m", (await ExpectAsync(host, "screen.input")).Data!["t"]!.GetValue<string>());

        // The person takes control back: the session stays, the input stops.
        await SendAsync(host, DeskOps.Mode, new JsonObject { ["session"] = Session, ["mode"] = DeskModes.View, ["reason"] = DeskModeReasons.Revoked });
        var revoked = (await ExpectAsync(viewer, DeskOps.Mode)).Data!;
        Assert.Equal((DeskModes.View, DeskModeReasons.Revoked), (revoked["mode"]!.GetValue<string>(), revoked["reason"]!.GetValue<string>()));
        await SendAsync(viewer, "screen.input", Input());
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 9 });
        Assert.Equal(9, (await ExpectAsync(host, "screen.ack")).Data!["seq"]!.GetValue<int>());

        await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        var log = await EventuallyAsync(() => Task.FromResult(_memory.Recent(5)), entries => entries.Any(item => item.Ended is not null));
        var entry = Assert.Single(log);
        Assert.Equal((deskId, DeskModes.View, true), (entry.DeskId, entry.Mode, entry.ControlGranted));
    }

    [Theory]
    [InlineData(DeskModeReasons.Declined)]
    [InlineData(DeskModeReasons.Timeout)]
    public async Task A_request_the_person_declined_or_did_not_answer_leaves_the_session_watching_and_says_so(string reason)
    {
        var (host, viewer, _) = await OpenWatchingAsync();
        using var _1 = host;
        using var _2 = viewer;
        await ExpectAsync(viewer, DeskOps.Accepted);
        await ExpectAsync(viewer, DeskOps.Mode);
        await OpenScreenAsync(host, viewer);

        await SendAsync(viewer, DeskOps.RequestControl);
        await ExpectAsync(host, DeskOps.RequestControl);
        await SendAsync(host, DeskOps.Mode, new JsonObject { ["session"] = Session, ["mode"] = DeskModes.View, ["reason"] = reason });

        var answer = (await ExpectAsync(viewer, DeskOps.Mode)).Data!;
        Assert.Equal((DeskModes.View, reason), (answer["mode"]!.GetValue<string>(), answer["reason"]!.GetValue<string>()));
        await SendAsync(viewer, "screen.input", Input());
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 2 });
        await ExpectAsync(host, "screen.ack");
    }

    [Fact]
    public async Task A_host_cannot_make_up_a_reason_and_a_request_in_a_session_that_already_controls_is_not_passed_on()
    {
        var (host, viewer, _) = await OpenWatchingAsync(mode: DeskModes.Control, hostSays: DeskModes.Control);
        using var _1 = host;
        using var _2 = viewer;
        await ExpectAsync(viewer, DeskOps.Accepted);
        await ExpectAsync(viewer, DeskOps.Mode);
        await OpenScreenAsync(host, viewer);

        // Control already: the request goes nowhere (the host would ask the person for nothing).
        await SendAsync(viewer, DeskOps.RequestControl);
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 4 });
        Assert.Equal(4, (await ExpectAsync(host, "screen.ack")).Data!["seq"]!.GetValue<int>());

        // A reason that is none of the known ones becomes the one that fits the mode.
        await SendAsync(host, DeskOps.Mode, new JsonObject { ["session"] = Session, ["mode"] = DeskModes.View, ["reason"] = "<script>" });
        Assert.Equal(DeskModeReasons.Revoked, (await ExpectAsync(viewer, DeskOps.Mode)).Data!["reason"]!.GetValue<string>());
    }

    // ---- an installed device (nobody sits there: the person's rights decide)

    [Fact]
    public async Task A_device_in_view_mode_holds_the_viewer_to_watching_grants_control_on_request_and_tells_the_agent()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        using var device = await ConnectHostAsync(DeviceToken);
        var entry = Assert.Single(await EventuallyAsync(() => SessionsAsync(sue), list => list.Count > 0));
        Assert.True(entry.ViewMode);

        using var viewer = await ConnectViewerAsync(sue, entry.DeskId, Session);
        await SendAsync(viewer, DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.View });
        Assert.Equal(DeskModes.View, (await ExpectAsync(viewer, DeskOps.Accepted)).Data!["mode"]!.GetValue<string>());
        await ExpectAsync(viewer, DeskOps.Mode);
        var open = await ExpectAsync(device, "screen.open");
        Assert.True(open.Data!["viewOnly"]!.GetValue<bool>());
        await SendAsync(device, "screen.open", new JsonObject { ["width"] = 800 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");

        await SendAsync(viewer, "screen.input", Input());
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 5 });
        await ExpectAsync(device, "screen.ack");

        // Nobody to ask: Sue may use the device, so she gets control at once - and the agent is told, so that a new agent holds itself to it too.
        await SendAsync(viewer, DeskOps.RequestControl);
        var granted = (await ExpectAsync(viewer, DeskOps.Mode)).Data!;
        Assert.Equal((DeskModes.Control, DeskModeReasons.Granted), (granted["mode"]!.GetValue<string>(), granted["reason"]!.GetValue<string>()));
        var told = (await ExpectAsync(device, ViewOnly.ModeEvent)).Data!;
        Assert.False(told["viewOnly"]!.GetValue<bool>());
        await SendAsync(viewer, "screen.input", Input());
        Assert.Equal("m", (await ExpectAsync(device, "screen.input")).Data!["t"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_person_who_may_only_watch_a_device_gets_view_whatever_they_ask_for_and_is_told_no_when_they_ask_for_control()
    {
        var pat = Token(MemoryDirectory.Pat);
        using var device = await ConnectHostAsync(DeviceToken);
        var entry = Assert.Single(await EventuallyAsync(() => SessionsAsync(pat), list => list.Count > 0));

        using var viewer = await ConnectViewerAsync(pat, entry.DeskId, Session);
        await SendAsync(viewer, DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.Control });
        Assert.Equal(DeskModes.View, (await ExpectAsync(viewer, DeskOps.Accepted)).Data!["mode"]!.GetValue<string>());
        await ExpectAsync(viewer, DeskOps.Mode);
        var open = await ExpectAsync(device, "screen.open");
        Assert.True(open.Data!["viewOnly"]!.GetValue<bool>());
        await SendAsync(device, "screen.open", new JsonObject { ["width"] = 800 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");

        await SendAsync(viewer, DeskOps.RequestControl);
        var answer = (await ExpectAsync(viewer, DeskOps.Mode)).Data!;
        Assert.Equal((DeskModes.View, DeskModeReasons.NotAllowed), (answer["mode"]!.GetValue<string>(), answer["reason"]!.GetValue<string>()));
        await SendAsync(viewer, "screen.input", Input());
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 6 });
        await ExpectAsync(device, "screen.ack");
    }

    [Fact]
    public async Task The_mode_can_be_named_in_the_address_as_well_and_the_greeting_counts_first()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        var registered = await RegisterAsync();
        using var host = await ConnectHostAsync(registered.AttachToken, knowsModes: true);
        await EventuallyAsync(() => SessionsAsync(boss), list => list.Count > 0);

        using var viewer = await ConnectViewerAsync(sue, registered.DeskId, Session, "&mode=view");
        await SendAsync(viewer, DeskOps.Hello);
        Assert.Equal(DeskModes.View, (await ExpectAsync(host, DeskOps.Hello)).Data!["mode"]!.GetValue<string>());
        await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await EventuallyAsync(() => Task.FromResult(_memory.Recent(5)), entries => entries.Any(item => item.Ended is not null));

        // The greeting names control: that counts, not the address.
        using var second = await ConnectViewerAsync(sue, registered.DeskId, "session-two-2", "&mode=view");
        await SendAsync(second, DeskOps.Hello, new JsonObject { ["mode"] = DeskModes.Control });
        var hello = await NextAsync(host);
        while (hello.Op != DeskOps.Hello)
        {
            hello = await NextAsync(host);
        }

        Assert.Equal(DeskModes.Control, hello.Data!["mode"]!.GetValue<string>());
    }

    [Fact]
    public void The_features_name_the_modes_and_the_fixed_ids_and_the_kind_is_only_matgate_or_matdesk()
    {
        Assert.Contains(DeskApi.FeatureViewMode, DeskApi.Features);
        Assert.Contains(DeskApi.FeaturePcId, DeskApi.Features);
        Assert.Equal(["matgate", "matdesk"], new[] { DeskApi.KindMatgate, DeskApi.KindMatDesk });
        Assert.Equal(DeskModes.Control, DeskModes.Normalize(null));
        Assert.Equal(DeskModes.Control, DeskModes.Normalize("anything"));
        Assert.Equal(DeskModes.View, DeskModes.Normalize("view"));
    }

    [Theory]
    [InlineData("screen.ack")]
    [InlineData("screen.key")]
    [InlineData("screen.config")]
    [InlineData("screen.audio")]
    [InlineData("screen.windows")]
    public void The_server_lets_through_to_a_watching_viewer_what_the_list_of_the_host_does(string op)
    {
        Assert.True(ViewOnly.Allows(op));
        Assert.True(ScreenOps.Allowed(op, watchOnly: true));
    }

    [Theory]
    [InlineData("screen.input")]
    [InlineData("screen.sas")]
    [InlineData("screen.window")]
    [InlineData("screen.clip.set")]
    [InlineData("screen.pad")]
    public void Nothing_that_acts_on_the_machine_goes_through_to_a_watching_viewer(string op)
    {
        Assert.False(ViewOnly.Allows(op));
        Assert.False(ScreenOps.Allowed(op, watchOnly: true));
    }

    [Fact]
    public async Task A_frame_that_grows_over_the_limit_on_its_way_to_the_host_ends_that_viewers_session_and_never_reaches_the_host()
    {
        var (host, viewer, _) = await OpenWatchingAsync(DeskModes.Control, hostSays: DeskModes.Control);
        using var _1 = host;
        using var _2 = viewer;
        await ExpectAsync(viewer, DeskOps.Accepted);
        await ExpectAsync(viewer, DeskOps.Mode);
        await OpenScreenAsync(host, viewer);

        // 1.3 million "<" fit in the viewer's frame (and in what the server takes) but go out as six bytes each: the host, which drops its whole connection over 4 MB, never gets it.
        // (Sent by hand, with the "<" as it is: the library's own encoder would escape it on the way out and break the limit on the first hop.)
        var header = System.Text.Encoding.UTF8.GetBytes("{\"kind\":\"evt\",\"op\":\"screen.clip.set\",\"data\":{\"text\":\"" + new string('<', 1_300_000) + "\"}}");
        var message = new byte[4 + header.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(message, header.Length);
        header.CopyTo(message, 4);
        await viewer.SendAsync(message, WebSocketMessageType.Binary, true, CancellationToken.None);

        // The viewer's session ends with a word; the host is told the session is over - and the first thing it hears is that, not the frame.
        Assert.Equal("screen.error", (await ExpectAsync(viewer, "screen.error")).Op);
        Assert.Equal("screen.close", (await NextAsync(host)).Op);
        Assert.Equal(WebSocketState.Open, host.State);
    }

    [Fact]
    public async Task A_frame_of_an_op_that_has_no_use_for_much_is_dropped_above_64_KB_and_the_session_goes_on()
    {
        var (host, viewer, _) = await OpenWatchingAsync();
        using var _1 = host;
        using var _2 = viewer;
        await ExpectAsync(viewer, DeskOps.Accepted);
        await ExpectAsync(viewer, DeskOps.Mode);
        await OpenScreenAsync(host, viewer);

        await SendAsync(viewer, "screen.config", new JsonObject { ["note"] = new string('x', 100_000) });
        await SendAsync(viewer, "screen.ack", new JsonObject { ["seq"] = 5 });

        Assert.Equal(5, (await ExpectAsync(host, "screen.ack")).Data!["seq"]!.GetValue<int>());
    }

    [Fact]
    public void Only_the_clipboard_and_the_microphone_may_carry_a_big_frame()
    {
        Assert.True(ScreenOps.SizeAllowed(new AgentFrame { Kind = "evt", Op = "screen.clip.chunk", Payload = new byte[1_000_000] }));
        Assert.True(ScreenOps.SizeAllowed(new AgentFrame { Kind = "evt", Op = "screen.config", Data = new JsonObject { ["quality"] = "low" } }));
        Assert.False(ScreenOps.SizeAllowed(new AgentFrame { Kind = "evt", Op = "screen.config", Payload = new byte[ScreenOps.SmallFrameBytes + 1] }));
        Assert.False(ScreenOps.SizeAllowed(new AgentFrame { Kind = "evt", Op = "screen.ack", Data = new JsonObject { ["x"] = new string('<', 20_000) } }));
    }

    [Fact]
    public void A_field_of_the_wrong_type_reads_as_if_it_were_not_there_and_never_throws()
    {
        var frame = new AgentFrame { Kind = "evt", Op = "screen.ack", Data = new JsonObject { ["seq"] = "abc", ["id"] = 1, ["on"] = "yes", ["n"] = 1.5, ["nested"] = new JsonObject() } };

        Assert.Equal(7, frame.Long("seq", 7));
        Assert.Null(frame.Text("id"));
        Assert.False(frame.Bool("on"));
        Assert.Equal(3, frame.Int("n", 3));
        Assert.Null(frame.Text("nested"));
        Assert.Equal(1, frame.Int("id", 9));
    }
}
