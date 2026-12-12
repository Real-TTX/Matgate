extern alias MatgateServer;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using ServerDesk = MatgateServer::Mat.Desk.Server;

namespace Matgate.DeskHost.Tests;

// Step 13 (docs/thixdesk-plan.md) with the real thing on every side: the desk host (DeskHost with the agent's screen in test mode), Matgate's coordinator (AddMatgateDesk on a real
// listener, anonymous connections switched on) and, where a test needs one, a real relay node (a second listener with AddDeskRelayNode/MapDeskRelayNode and a node key Matgate knows).
// The viewer is an app without an account: POST /api/desk/anonymous, then the socket it is told with its ticket in the query.
public sealed partial class DeskHostEndToEndTests
{
    private const string NodeKey = "node-key-of-server1";
    private const string NodeName = "server1";

    private ServerDesk.DeskServerOptions DeskOptions => _app.Services.GetRequiredService<ServerDesk.DeskServerOptions>();

    private ServerDesk.DeskNodes Nodes => _app.Services.GetRequiredService<ServerDesk.DeskNodes>();

    // The administrator allows anonymous connections ("Anonyme Verbindungen"); limit: how long a session may run (the test knob of the coordinator, read for every session).
    private void AllowAnonymous(TimeSpan? limit = null)
    {
        var settings = _settings.Current;
        settings.AnonymousConnections = true;
        _settings.Save(settings);
        if (limit is { } shorter)
        {
            DeskOptions.AnonymousLimit = shorter;
        }
    }

    // A relay node next to Matgate: Matgate knows its key, the node learns the ticket key from Matgate's heartbeat answer. Healthy once this returns. publicAddress: what the node says
    // its address is (by default its own listener).
    private async Task<Uri> StartNodeAsync(string? publicAddress = null)
    {
        DeskOptions.NodeKeys.Add(NodeName + "=" + NodeKey);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _folder, EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        ServerDesk.DeskRelayNodeEndpoints.AddDeskRelayNode(builder.Services, options =>
        {
            options.Name = NodeName;
            options.Coordinator = _base;
            options.NodeKey = NodeKey;
            options.Version = () => "test";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
            options.ReportPause = TimeSpan.FromMilliseconds(100);
        });
        var node = builder.Build();
        node.UseWebSockets();
        ServerDesk.DeskRelayNodeEndpoints.MapDeskRelayNode(node);
        await node.StartAsync();
        _cleanups.Add(async () =>
        {
            await node.StopAsync();
            await node.DisposeAsync();
        });
        var address = new Uri(node.Urls.First());
        // Its public address is known only now; the node reports nothing before it has one.
        node.Services.GetRequiredService<ServerDesk.DeskRelayNodeOptions>().PublicAddress = publicAddress ?? $"ws://127.0.0.1:{address.Port}";
        await Until(() => Nodes.AnyHealthy);
        return address;
    }

    private async Task<AnonymousResponse> AnonymousSessionAsync(string deskId)
    {
        using var http = new HttpClient { BaseAddress = _base };
        var response = await http.PostAsJsonAsync(DeskApi.AnonymousPath, new AnonymousRequest(deskId), DeskApi.Json);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AnonymousResponse>(DeskApi.Json))!;
    }

    // The viewer's socket as an app without an account opens it: the address of the answer, the ticket in the query (as a browser has to).
    private static async Task<Viewer> OpenAnonymousViewerAsync(AnonymousResponse session)
    {
        var socket = new ClientWebSocket();
        using var cancel = new CancellationTokenSource(Wait);
        await socket.ConnectAsync(new Uri($"{session.Relay}?ticket={Uri.EscapeDataString(session.Ticket)}&picture={DeskApi.PictureTiles}"), cancel.Token);
        return new Viewer(socket);
    }

    // Hello (naming somebody - it does not count), the password, the person's yes: the viewer is let in. Returns the until of desk.accepted.
    private static async Task<DateTimeOffset> LetInAsync(Viewer viewer, Running running)
    {
        await viewer.SendAsync(DeskOps.Hello, new JsonObject { ["viewer"] = "Der Chef" });
        var auth = await viewer.ExpectAsync(DeskOps.Auth);
        Assert.True(auth.Bool("passwordRequired"));
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "Abc234" });
        await Until(() => running.Questions.Asked.Count == 1);
        running.Questions.Answer.SetResult(true);
        var accepted = await viewer.ExpectAsync(DeskOps.Accepted);
        return DateTimeOffset.Parse(accepted.Text("until") ?? throw new InvalidOperationException("desk.accepted has no until."), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    // The question at the PC for an anonymous viewer: "Anonym" whatever the viewer called itself, never invited, with the whole limit.
    private static void AssertAnonymousQuestion(Running running, TimeSpan limit)
    {
        var question = running.Questions.Asked.Single();
        Assert.True(question.Anonymous);
        Assert.Equal((DeskApi.AnonymousViewer, "Matgate", false), (question.Viewer, question.Server, question.Invited));
        Assert.Equal(limit, question.Limit);
    }

    // Reads on (the pictures acknowledged) until screen.ended; its reason.
    private static async Task<string?> EndedAsync(Viewer viewer)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while (true)
        {
            var frame = await viewer.ExpectAnyAsync(deadline.Token, ScreenTiles.Op, "screen.video", ScreenEnded.Op);
            if (frame.Op == ScreenEnded.Op)
            {
                return frame.Text("reason");
            }

            await viewer.SendAsync("screen.ack", new JsonObject { ["seq"] = frame.Long("seq") });
        }
    }

    // Reads on until the socket closes; the frames that came are of no interest.
    private static async Task ClosedAsync(Viewer viewer)
    {
        while (await viewer.NextRawAsync() is not null)
        {
        }
    }

    private async Task WaitFreeAsync(Matgate.Agent.Desk.DeskHost host)
    {
        await Until(() => host.Viewer is null && !host.ViewerAnonymous && host.SessionUntil is null);
        await Until(() => !_registry.HasSession(host.DeskId!));
    }

    [Fact]
    public async Task An_anonymous_viewer_on_Matgate_itself_is_asked_the_password_named_Anonym_with_the_limit_and_gets_the_screen()
    {
        AllowAnonymous();
        var running = await StartHostAsync();
        var host = running.Host;

        var session = await AnonymousSessionAsync(host.DeskId!);
        // No node: Matgate serves the session's socket itself, under its own address.
        Assert.Equal($"ws://127.0.0.1:{_base.Port}{DeskApi.RelayPath(session.Session)}", session.Relay);
        Assert.Equal(900, session.Limit);

        var viewer = await OpenAnonymousViewerAsync(session);
        var before = DateTimeOffset.UtcNow;
        var until = await LetInAsync(viewer, running);
        AssertAnonymousQuestion(running, TimeSpan.FromSeconds(900));
        Assert.Equal(DeskApi.AnonymousViewer, host.Viewer);
        Assert.True(host.ViewerAnonymous);
        // The host sets until (its yes + the limit), Matgate passes it on unchanged.
        Assert.InRange(until, before + TimeSpan.FromSeconds(899), DateTimeOffset.UtcNow + TimeSpan.FromSeconds(901));
        Assert.Equal(host.SessionUntil, until);

        var ready = await viewer.ExpectAsync("screen.ready");
        Assert.True(ready.Int("width") > 0);
        var tiles = await viewer.ExpectAsync(ScreenTiles.Op);
        Assert.True(tiles.Bool("key"));
        var running13 = _registry.ActiveSessions().Single(active => active.DeskId == host.DeskId);
        Assert.Equal((true, (string?)null, DeskApi.AnonymousViewer), (running13.Anonymous, running13.Node, running13.Viewer));
        Assert.Equal(until, running13.Until);

        // The viewer leaves: the host is free again, and Matgate's journal has the anonymous session with the address it came from.
        await viewer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await WaitFreeAsync(host);
        await Until(() => _journal.Recent(5).Any(entry => entry.Anonymous));
        var line = _journal.Recent(5).Single(entry => entry.Anonymous);
        Assert.Equal(("accepted", "closed", (string?)null, DeskApi.AnonymousViewer), (line.Outcome, line.EndReason, line.Node, line.UserName));
        Assert.False(string.IsNullOrEmpty(line.Address));
    }

    [Fact]
    public async Task An_anonymous_session_through_a_relay_node_runs_on_the_hosts_leg_there_Matgate_sees_it_and_the_node_reports_its_end()
    {
        AllowAnonymous();
        var node = await StartNodeAsync();
        var running = await StartHostAsync();
        var host = running.Host;

        var session = await AnonymousSessionAsync(host.DeskId!);
        // A healthy node and a host that can open a leg there: the session's socket is the node's.
        Assert.Equal($"ws://127.0.0.1:{node.Port}{DeskApi.RelayPath(session.Session)}", session.Relay);

        var viewer = await OpenAnonymousViewerAsync(session);
        var until = await LetInAsync(viewer, running);
        AssertAnonymousQuestion(running, TimeSpan.FromSeconds(900));
        Assert.True(host.ViewerAnonymous);
        Assert.Equal(host.SessionUntil, until);
        await viewer.ExpectAsync("screen.ready");
        Assert.True((await viewer.ExpectAsync(ScreenTiles.Op)).Bool("key"));

        // Matgate sees the session on its node: in the node's heartbeat and among the running sessions (anonymous, the node, until).
        await Until(() => Nodes.Nodes().SingleOrDefault() is { Name: NodeName, Healthy: true, Sessions: 1 });
        await Until(() => _registry.ActiveSessions().Any(active => active.Session == session.Session && active.Node == NodeName && active.Anonymous && active.Until == until));

        await viewer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await WaitFreeAsync(host);
        // The node's report is Matgate's journal line of the session.
        await Until(() => _journal.Recent(5).Any(entry => entry.Node == NodeName));
        var line = _journal.Recent(5).Single(entry => entry.Node == NodeName);
        Assert.True(line.Anonymous);
        Assert.Equal(("accepted", "closed", host.DeskId), (line.Outcome, line.EndReason, line.DeskId));
        Assert.False(string.IsNullOrEmpty(line.Address));
        await Until(() => Nodes.Nodes().Single().Sessions == 0);

        // The host stayed online on its attach socket and takes the next anonymous viewer.
        Assert.Equal(DeskState.Online, host.State);
        var next = await AnonymousSessionAsync(host.DeskId!);
        Assert.NotEqual(session.Session, next.Session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_anonymous_session_ends_after_its_limit_with_time_limit_for_the_viewer_and_the_host_is_free_again(bool throughNode)
    {
        AllowAnonymous(TimeSpan.FromSeconds(2));
        if (throughNode)
        {
            await StartNodeAsync();
        }

        var running = await StartHostAsync();
        var host = running.Host;
        var session = await AnonymousSessionAsync(host.DeskId!);
        Assert.Equal(2, session.Limit);

        var viewer = await OpenAnonymousViewerAsync(session);
        var before = DateTimeOffset.UtcNow;
        var until = await LetInAsync(viewer, running);
        AssertAnonymousQuestion(running, TimeSpan.FromSeconds(2));
        Assert.InRange(until, before, DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3));
        Assert.Equal(host.SessionUntil, until);
        await viewer.ExpectAsync("screen.ready");

        // Nobody does anything: after two seconds the viewer is told why the screen ended, and its socket closes.
        Assert.Equal(ScreenEnded.TimeLimit, await EndedAsync(viewer));
        await ClosedAsync(viewer);
        await WaitFreeAsync(host);
        Assert.Equal(DeskState.Online, host.State);
        await Until(() => _journal.Recent(5).Any(entry => entry.Anonymous));
        var line = _journal.Recent(5).Single(entry => entry.Anonymous);
        Assert.Equal(("accepted", ScreenEnded.TimeLimit, throughNode ? NodeName : null), (line.Outcome, line.EndReason, line.Node));
    }

    [Fact]
    public async Task An_administrator_ends_an_anonymous_session_on_a_relay_node_and_the_viewer_and_the_journal_say_admin()
    {
        AllowAnonymous();
        await StartNodeAsync();
        var running = await StartHostAsync();
        var host = running.Host;
        var session = await AnonymousSessionAsync(host.DeskId!);
        var viewer = await OpenAnonymousViewerAsync(session);
        await LetInAsync(viewer, running);
        await viewer.ExpectAsync("screen.ready");
        await Until(() => _registry.ActiveSessions().Any(active => active.Session == session.Session && active.Node == NodeName && active.Mode is not null));

        // "Beenden" on Matgate's page: the node ends the session with its next heartbeat - the real host does not end it first as "closed".
        Assert.True(_app.Services.GetRequiredService<ServerDesk.DeskService>().CloseSession(session.Session));
        Assert.Equal(ScreenEnded.Admin, await EndedAsync(viewer));
        await ClosedAsync(viewer);
        await WaitFreeAsync(host);
        Assert.Equal(DeskState.Online, host.State);
        await Until(() => _journal.Recent(5).Any(entry => entry.Node == NodeName));
        var line = _journal.Recent(5).Single(entry => entry.Node == NodeName);
        Assert.Equal(("accepted", ScreenEnded.Admin, true), (line.Outcome, line.EndReason, line.Anonymous));
    }

    [Fact]
    public async Task A_host_whose_program_does_not_show_anonymous_connections_gets_no_anonymous_viewer()
    {
        AllowAnonymous();
        var running = await StartHostAsync(anonymous: false);

        // Its hello does not say "anonymous": Matgate answers that the program is too old for it, and the host stays free.
        using var http = new HttpClient { BaseAddress = _base };
        var response = await http.PostAsJsonAsync(DeskApi.AnonymousPath, new AnonymousRequest(running.Host.DeskId!), DeskApi.Json);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(AnonymousErrors.HostTooOld, (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        Assert.False(_registry.HasSession(running.Host.DeskId!));
        Assert.Empty(running.Questions.Asked);
    }

    [Fact]
    public async Task A_host_that_cannot_reach_the_node_after_its_attach_socket_connected_again_is_free_at_once()
    {
        AllowAnonymous();
        // A node whose address answers nothing: the host's connection there hangs until its RelayConnectTimeout.
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var knocked = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                knocked.TrySetResult(await silent.AcceptTcpClientAsync());
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
            }
        });
        _cleanups.Add(() =>
        {
            silent.Stop();
            return Task.CompletedTask;
        });
        await StartNodeAsync($"ws://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}");
        var running = await StartHostAsync(relayConnectTimeout: TimeSpan.FromSeconds(3));
        var host = running.Host;
        var deskId = host.DeskId!;

        var session = await AnonymousSessionAsync(deskId);
        Assert.StartsWith($"ws://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/", session.Relay);
        using var waiting = await knocked.Task.WaitAsync(Wait);
        Assert.True(_registry.HasSession(deskId));

        // While the host tries the node, its attach socket breaks (the network flapped) and it connects again.
        var before = _registry.Find(deskId)!.Link!;
        before.Dispose();
        await Until(() => _registry.Find(deskId) is { IsConnected: true, Link: { } now } && !ReferenceEquals(now, before));

        // The node's time runs out: Matgate hears desk.relayFailed on the new attach socket, and the host is free at once (not when the held session runs out, a minute later).
        await Until(() => !_registry.HasSession(deskId));
        Assert.Null(host.Viewer);
        Assert.Equal(DeskState.Online, host.State);
        var next = await AnonymousSessionAsync(deskId);
        Assert.NotEqual(session.Session, next.Session);
    }

    [Fact]
    public async Task A_host_started_with_an_invitation_still_asks_an_anonymous_viewer_for_the_password()
    {
        AllowAnonymous();
        var running = await StartHostAsync(invite: InviteCode());
        var session = await AnonymousSessionAsync(running.Host.DeskId!);
        var viewer = await OpenAnonymousViewerAsync(session);

        await viewer.SendAsync(DeskOps.Hello);
        // The invitation is Anna's, not this viewer's: the password, three tries, as for anybody.
        var auth = await viewer.ExpectAsync(DeskOps.Auth);
        Assert.Equal((true, 3), (auth.Bool("passwordRequired"), auth.Int("attemptsLeft")));
        Assert.Empty(running.Questions.Asked);
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "wrong1" });
        Assert.Equal(2, (await viewer.ExpectAsync(DeskOps.Auth)).Int("attemptsLeft"));
        Assert.Empty(running.Questions.Asked);

        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "Abc234" });
        await Until(() => running.Questions.Asked.Count == 1);
        AssertAnonymousQuestion(running, TimeSpan.FromSeconds(900));
        running.Questions.Answer.SetResult(true);
        Assert.NotNull((await viewer.ExpectAsync(DeskOps.Accepted)).Text("until"));
        await viewer.ExpectAsync("screen.ready");
    }
}
