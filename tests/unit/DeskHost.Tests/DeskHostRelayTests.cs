using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Matgate.DeskHost.Tests;

// Step 13 at the desk host: the server's desk.relay makes the host open a second socket - the session's relay leg - at a relay node, and the session runs there (the anonymous
// limit included); nothing of it goes out on the attach socket, the attach socket dropping does not end it, the leg closing ends only it, and a leg that cannot be opened is told
// to the server (desk.relayFailed). The server side is a fake here (the coordinator's /api/desk/quick and /api/desk/attach, a node's /r/{session}): the host does not need more.
public sealed class DeskHostRelayTests : IAsyncLifetime
{
    private const string Session = "relay-session-1";
    private const string AttachToken = "mdq_relay-test";
    private const string Ticket = "host-ticket.signature";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly List<CancellationTokenSource> _stops = [];
    private readonly Channel<Peer> _attaches = Channel.CreateUnbounded<Peer>();
    private readonly Channel<Peer> _legs = Channel.CreateUnbounded<Peer>();
    // A node that takes the connection and never answers (the host's RelayConnectTimeout runs out); told when the host knocks.
    private readonly Channel<string?> _hung = Channel.CreateUnbounded<string?>();
    private readonly CancellationTokenSource _unhang = new();
    private readonly List<(TimeSpan Length, TaskCompletionSource Done)> _delays = [];
    private WebApplication _app = null!;
    private Uri _base = null!;
    private DateTimeOffset _now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseWebSockets();
        // The coordinator: an id for the host, and its attach socket.
        _app.MapPost(DeskApi.QuickPath, () => Results.Json(new QuickResponse("908764520", AttachToken, 120), DeskApi.Json));
        _app.Map(DeskApi.AttachPath, context => ServeAsync(context, "Bearer " + AttachToken, null, _attaches));
        // The node: a session's socket, with the host's ticket.
        _app.Map("/r/{session}", context => ServeAsync(context, "Bearer " + Ticket, (string?)context.Request.RouteValues["session"], _legs));
        _app.Map("/hung/r/{session}", async context =>
        {
            await _hung.Writer.WriteAsync((string?)context.Request.RouteValues["session"]);
            using var gone = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _unhang.Token);
            try
            {
                await Task.Delay(Timeout.Infinite, gone.Token);
            }
            catch (OperationCanceledException)
            {
            }
        });
        await _app.StartAsync();
        _base = new Uri(_app.Urls.First());
    }

    public async Task DisposeAsync()
    {
        foreach (var stop in _stops)
        {
            stop.Cancel();
        }

        _unhang.Cancel();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static async Task ServeAsync(HttpContext context, string authorization, string? session, Channel<Peer> peers)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (context.Request.Headers.Authorization.ToString() != authorization)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var peer = new Peer(await context.WebSockets.AcceptWebSocketAsync(), session);
        await peers.Writer.WriteAsync(peer);
        await peer.RunAsync();
    }

    // One socket the host connected to, from the server's side: everything the host sent on it is kept (All).
    private sealed class Peer(WebSocket socket, string? session)
    {
        private readonly Channel<AgentFrame> _frames = Channel.CreateUnbounded<AgentFrame>();
        private readonly List<AgentFrame> _all = [];

        public string? Session { get; } = session;

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<AgentFrame> All
        {
            get
            {
                lock (_all)
                {
                    return [.. _all];
                }
            }
        }

        public async Task RunAsync()
        {
            try
            {
                while (await AgentWire.ReceiveAsync(socket, CancellationToken.None) is { } frame)
                {
                    lock (_all)
                    {
                        _all.Add(frame);
                    }

                    await _frames.Writer.WriteAsync(frame);
                }

                // The host closed it: the close is answered.
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
            finally
            {
                _frames.Writer.TryComplete();
                Closed.TrySetResult();
            }
        }

        public Task SendAsync(string op, JsonObject? data = null, string kind = "evt", long id = 0) =>
            AgentWire.SendAsync(socket, new AgentFrame { Id = id, Kind = kind, Op = op, Data = data }, CancellationToken.None);

        public Task SendMessageAsync<T>(string op, T message) => SendAsync(op, JsonSerializer.SerializeToNode(message, DeskApi.Json)!.AsObject());

        // The connection breaks (no close handshake).
        public void Drop() => socket.Abort();

        // The next frame with this op (whatever comes before is skipped; pictures are acknowledged on the way - the host waits for that).
        public async Task<AgentFrame> ExpectAsync(string op)
        {
            using var deadline = new CancellationTokenSource(Wait);
            while (true)
            {
                AgentFrame frame;
                try
                {
                    frame = await _frames.Reader.ReadAsync(deadline.Token);
                }
                catch (ChannelClosedException)
                {
                    throw new InvalidOperationException($"The socket closed while waiting for {op}.");
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"No {op} came; the host sent: {string.Join(", ", All.Select(sent => sent.Kind + " " + sent.Op + " " + sent.Error))}.");
                }

                if (frame.Op == op)
                {
                    return frame;
                }

                if (frame.Op == ScreenTiles.Op)
                {
                    await SendAsync("screen.ack", new JsonObject { ["session"] = Session, ["seq"] = frame.Long("seq") });
                }
            }
        }

        // Whether a frame with this op comes within the time.
        public async Task<bool> ComesAsync(string op, TimeSpan within)
        {
            using var deadline = new CancellationTokenSource(within);
            try
            {
                while (true)
                {
                    if ((await _frames.Reader.ReadAsync(deadline.Token)).Op == op)
                    {
                        return true;
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
            {
                return false;
            }
        }
    }

    private sealed class Questions
    {
        public List<DeskRequest> Asked { get; } = [];

        public TaskCompletionSource<bool> Answer { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> Ask(DeskRequest request)
        {
            lock (Asked)
            {
                Asked.Add(request);
            }

            Answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return Answer.Task;
        }

        public int Count
        {
            get
            {
                lock (Asked)
                {
                    return Asked.Count;
                }
            }
        }
    }

    private sealed record Running(Matgate.Agent.Desk.DeskHost Host, Questions Questions, Peer Attach);

    // anonymous: the program shows anonymous connections as such (DeskHostOptions.AllowAnonymous) - the sessions on relay legs are anonymous ones.
    private async Task<Running> StartHostAsync(TimeSpan? relayWait = null, bool anonymous = true, TimeSpan? relayConnectTimeout = null)
    {
        var questions = new Questions();
        var host = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions
        {
            Server = _base,
            Confirm = questions.Ask,
            Name = "KUNDE-PC",
            Version = "test",
            RetryDelay = TimeSpan.FromMilliseconds(100),
            Clock = () => _now,
            Delay = DelayAsync,
            NewPassword = () => "Abc234",
            UsePcKey = false,
            RelayConnectTimeout = relayConnectTimeout ?? TimeSpan.FromSeconds(5),
            RelayWait = relayWait ?? TimeSpan.FromSeconds(30),
            AllowAnonymous = anonymous,
        });
        var stop = new CancellationTokenSource();
        _stops.Add(stop);
        _ = host.RunAsync(stop.Token);
        var attach = await NextAsync(_attaches);
        var hello = await attach.ExpectAsync("hello");
        var features = hello.Data!["deskFeatures"]!.AsArray().Select(feature => feature!.GetValue<string>()).ToList();
        Assert.Contains(DeskApi.HostFeatureRelay, features);
        Assert.Equal(anonymous, features.Contains(DeskApi.HostFeatureAnonymous));
        await Until(() => host.State == DeskState.Online);
        return new Running(host, questions, attach);
    }

    private Task DelayAsync(TimeSpan length, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
        lock (_delays)
        {
            _delays.Add((length, done));
        }

        return done.Task;
    }

    private static async Task<Peer> NextAsync(Channel<Peer> peers)
    {
        using var deadline = new CancellationTokenSource(Wait);
        return await peers.Reader.ReadAsync(deadline.Token);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not come true.");
            }

            await Task.Delay(10);
        }
    }

    private string RelayUrl(string session) => new UriBuilder(_base) { Scheme = "ws", Path = DeskApi.RelayPath(session) }.Uri.ToString();

    // The server's order on the attach socket, and the leg the host opens for it (its agent hello first, as on the attach socket).
    private async Task<Peer> OrderRelayAsync(Running running, string session = Session)
    {
        await running.Attach.SendMessageAsync(DeskOps.Relay, new DeskRelayOrder(session, RelayUrl(session), Ticket, _now.AddSeconds(60)));
        var leg = await NextAsync(_legs);
        Assert.Equal(session, leg.Session);
        Assert.Contains(DeskApi.HostFeatureRelay, (await leg.ExpectAsync("hello")).Data!["deskFeatures"]!.AsArray().Select(feature => feature!.GetValue<string>()));
        return leg;
    }

    // What the node does for an anonymous viewer: desk.hello with what the ticket says, the viewer's password, the person's yes, then screen.open.
    private static async Task<AgentFrame> AcceptAnonymousAsync(Running running, Peer leg, string session = Session)
    {
        await leg.SendMessageAsync(DeskOps.Hello, new DeskHello(session, "Microsoft Support", "Desk", InviteOwner: true) { Anonymous = true, Limit = 900 });
        Assert.Equal(3, (await leg.ExpectAsync(DeskOps.Auth)).Int("attemptsLeft"));
        await leg.SendMessageAsync(DeskOps.Password, new DeskPassword(session, "Abc234"));
        await Until(() => running.Questions.Count == 1);
        running.Questions.Answer.SetResult(true);
        return await leg.ExpectAsync(DeskOps.Accepted);
    }

    private static async Task OpenScreenAsync(Peer leg, string session = Session)
    {
        await leg.SendAsync("screen.open", new JsonObject { ["session"] = session, ["picture"] = DeskApi.PictureTiles }, kind: "req", id: 41);
        // What the host allows comes with the opening (before its answer).
        await leg.ExpectAsync(DeskSessionOps.Features);
        var opened = await leg.ExpectAsync("screen.open");
        Assert.Equal(("res", (string?)null), (opened.Kind, opened.Error));
        await leg.ExpectAsync(ScreenTiles.Op);
    }

    // Nothing of the session went out on the attach socket: the host's hello, what it reported about relay legs, and refusals - only.
    private static void NothingOfTheSessionOn(Peer attach)
    {
        Assert.All(attach.All, frame => Assert.True(frame.Op is "hello" or DeskOps.RelayFailed || frame is { Kind: "res", Error: not null }, $"{frame.Kind} {frame.Op} went out on the attach socket."));
    }

    // ---- the tests

    [Fact]
    public async Task A_relay_order_opens_a_leg_that_serves_the_session_and_nothing_of_it_goes_out_on_the_attach_socket()
    {
        var running = await StartHostAsync();
        var host = running.Host;
        var leg = await OrderRelayAsync(running);

        // A node's frames for another session are not taken from this leg.
        await leg.SendMessageAsync(DeskOps.Hello, new DeskHello("another-session", "X", "Desk") { Anonymous = true, Limit = 900 });
        Assert.False(await leg.ComesAsync(DeskOps.Auth, TimeSpan.FromMilliseconds(300)));
        Assert.Null(host.Viewer);

        var start = _now;
        var accepted = await AcceptAnonymousAsync(running, leg);
        var question = running.Questions.Asked.Single();
        Assert.Equal((DeskApi.AnonymousViewer, false, true, DeskApi.AnonymousLimit), (question.Viewer, question.Invited, question.Anonymous, question.Limit!.Value));
        Assert.Equal(start + DeskApi.AnonymousLimit, accepted.Data!["until"]!.GetValue<DateTimeOffset>());
        Assert.True(host.ViewerAnonymous);
        Assert.Equal(start + DeskApi.AnonymousLimit, host.SessionUntil);

        // The screen opens on the leg; a screen.open for the session over the attach socket is refused.
        await OpenScreenAsync(leg);
        await running.Attach.SendAsync("screen.open", new JsonObject { ["session"] = Session, ["picture"] = DeskApi.PictureTiles }, kind: "req", id: 42);
        Assert.NotNull((await running.Attach.ExpectAsync("screen.open")).Error);

        // Taking control back is told on the leg.
        Assert.True(await host.RevokeControlAsync());
        Assert.Equal(DeskModeReasons.Revoked, (await leg.ExpectAsync(DeskOps.Mode)).Text("reason"));

        // The attach socket breaks: the session on the leg goes on (the pictures keep coming), and the host connects its attach socket again.
        running.Attach.Drop();
        var again = await NextAsync(_attaches);
        await again.ExpectAsync("hello");
        Assert.True(host.HasSession);
        await leg.ExpectAsync(ScreenTiles.Op);
        await leg.ExpectAsync(ScreenTiles.Op);

        // The person ends it: screen.ended on the leg, and the host closes the leg.
        await host.EndSessionAsync();
        Assert.Equal(DeskHandshake.EndClosed, (await leg.ExpectAsync(ScreenEnded.Op)).Text("reason"));
        await leg.Closed.Task.WaitAsync(Wait);
        Assert.Null(host.Viewer);
        Assert.Null(host.SessionUntil);
        Assert.False(host.ViewerAnonymous);

        NothingOfTheSessionOn(running.Attach);
        NothingOfTheSessionOn(again);
        Assert.Equal(DeskState.Online, host.State);
    }

    [Fact]
    public async Task The_host_ends_an_anonymous_session_on_the_leg_when_its_time_is_up_and_stays_online()
    {
        var running = await StartHostAsync();
        var host = running.Host;
        var leg = await OrderRelayAsync(running);
        var until = _now + DeskApi.AnonymousLimit;
        await AcceptAnonymousAsync(running, leg);
        await OpenScreenAsync(leg);
        await Until(() =>
        {
            lock (_delays)
            {
                return _delays.Count == 1;
            }
        });

        _now = until;
        lock (_delays)
        {
            _delays[^1].Done.SetResult();
        }

        // The viewer is told why, the leg closes, the host is free for the next one - and its attach socket was never touched.
        Assert.Equal(ScreenEnded.TimeLimit, (await leg.ExpectAsync(ScreenEnded.Op)).Text("reason"));
        await leg.Closed.Task.WaitAsync(Wait);
        Assert.False(host.HasSession);
        Assert.Equal(DeskState.Online, host.State);
        Assert.False(running.Attach.Closed.Task.IsCompleted);
        NothingOfTheSessionOn(running.Attach);
    }

    [Fact]
    public async Task The_leg_closing_ends_only_its_session_and_the_attach_socket_serves_the_next_one()
    {
        var running = await StartHostAsync();
        var host = running.Host;
        var leg = await OrderRelayAsync(running);
        await AcceptAnonymousAsync(running, leg);
        await OpenScreenAsync(leg);

        leg.Drop();
        await Until(() => !host.HasSession && host.Viewer is null);

        // The attach socket stayed (no new one), and a session over it works as before.
        Assert.False(running.Attach.Closed.Task.IsCompleted);
        Assert.Equal(DeskState.Online, host.State);
        await running.Attach.SendMessageAsync(DeskOps.Hello, new DeskHello("attach-session-1", "Anna Meier", "Matgate", InviteOwner: true));
        await Until(() => running.Questions.Count == 2);
        Assert.False(running.Questions.Asked[1].Anonymous);
        running.Questions.Answer.SetResult(true);
        var accepted = await running.Attach.ExpectAsync(DeskOps.Accepted);
        Assert.False(accepted.Data!.ContainsKey("until"));
        Assert.True(host.HasSession);
    }

    [Fact]
    public async Task A_leg_whose_session_never_begins_closes_again()
    {
        var running = await StartHostAsync(relayWait: TimeSpan.FromMilliseconds(500));
        var leg = await OrderRelayAsync(running);

        await leg.Closed.Task.WaitAsync(Wait);

        Assert.Null(running.Host.Viewer);
        Assert.Equal(DeskState.Online, running.Host.State);
    }

    [Fact]
    public async Task A_relay_that_cannot_be_opened_is_told_to_the_server_on_the_attach_socket()
    {
        var running = await StartHostAsync();
        var port = _base.Port;

        // Orders the host does not follow: no wss (ws only on this machine), user info, another session's address.
        foreach (var (session, url) in new[]
        {
            ("bad-order-001", $"http://127.0.0.1:{port}/r/bad-order-001"),
            ("bad-order-002", "ws://desk.example.com/r/bad-order-002"),
            ("bad-order-003", "wss://user:secret@desk.example.com/r/bad-order-003"),
            ("bad-order-004", $"ws://127.0.0.1:{port}/r/somebody-else"),
            ("bad-order-005", "not an address"),
        })
        {
            await running.Attach.SendMessageAsync(DeskOps.Relay, new DeskRelayOrder(session, url, Ticket, _now.AddSeconds(60)));
            var failed = await running.Attach.ExpectAsync(DeskOps.RelayFailed);
            Assert.Equal((session, Matgate.Agent.Desk.DeskHost.RelayBadOrder), (failed.Text("session"), failed.Text("reason")));
        }

        // A node nobody answers at.
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        await running.Attach.SendMessageAsync(DeskOps.Relay, new DeskRelayOrder("unreachable-01", $"ws://127.0.0.1:{closedPort}/r/unreachable-01", Ticket, _now.AddSeconds(60)));
        var unreachable = await running.Attach.ExpectAsync(DeskOps.RelayFailed);
        Assert.Equal(("unreachable-01", Matgate.Agent.Desk.DeskHost.RelayUnreachable), (unreachable.Text("session"), unreachable.Text("reason")));

        // A node that refuses the ticket.
        await running.Attach.SendMessageAsync(DeskOps.Relay, new DeskRelayOrder("refused-0001", RelayUrl("refused-0001"), "somebody-elses-ticket", _now.AddSeconds(60)));
        var refused = await running.Attach.ExpectAsync(DeskOps.RelayFailed);
        Assert.Equal(("refused-0001", Matgate.Agent.Desk.DeskHost.RelayRefused), (refused.Text("session"), refused.Text("reason")));

        Assert.Equal(0, _legs.Reader.Count);
        Assert.Equal(DeskState.Online, running.Host.State);
    }

    [Fact]
    public async Task A_relay_that_fails_after_the_attach_socket_connected_again_is_told_on_the_new_attach_socket()
    {
        var running = await StartHostAsync(relayConnectTimeout: TimeSpan.FromSeconds(2));
        var hung = new UriBuilder(_base) { Scheme = "ws", Path = "/hung" + DeskApi.RelayPath(Session) }.Uri.ToString();

        // The host tries a node that does not answer ...
        await running.Attach.SendMessageAsync(DeskOps.Relay, new DeskRelayOrder(Session, hung, Ticket, _now.AddSeconds(60)));
        using (var knock = new CancellationTokenSource(Wait))
        {
            Assert.Equal(Session, await _hung.Reader.ReadAsync(knock.Token));
        }

        // ... while its attach socket breaks and it connects again (the network flapped).
        running.Attach.Drop();
        var again = await NextAsync(_attaches);
        await again.ExpectAsync("hello");

        // The node's time runs out: the server hears it on the attach socket the host has now, not on the broken one.
        var failed = await again.ExpectAsync(DeskOps.RelayFailed);
        Assert.Equal((Session, Matgate.Agent.Desk.DeskHost.RelayUnreachable), (failed.Text("session"), failed.Text("reason")));
        Assert.DoesNotContain(running.Attach.All, frame => frame.Op == DeskOps.RelayFailed);
        Assert.Equal(DeskState.Online, running.Host.State);
    }

    [Fact]
    public async Task A_host_whose_program_does_not_show_anonymous_connections_does_not_say_it_can_and_refuses_one_that_comes_anyway()
    {
        // StartHostAsync checks the hello: "relay", but no "anonymous".
        var running = await StartHostAsync(anonymous: false);

        await running.Attach.SendMessageAsync(DeskOps.Hello, new DeskHello("anonymous-01", "Microsoft Support", "Desk", InviteOwner: true) { Anonymous = true, Limit = 900 });
        var denied = await running.Attach.ExpectAsync(DeskOps.Denied);
        Assert.Equal(("anonymous-01", DeskDeniedReasons.Declined), (denied.Text("session"), denied.Text("reason")));
        Assert.Equal(0, running.Questions.Count);
        Assert.Null(running.Host.Viewer);
        Assert.False(running.Host.ViewerAnonymous);

        // Nor on a relay leg.
        var leg = await OrderRelayAsync(running);
        await leg.SendMessageAsync(DeskOps.Hello, new DeskHello(Session, "Microsoft Support", "Desk") { Anonymous = true, Limit = 900 });
        Assert.Equal(DeskDeniedReasons.Declined, (await leg.ExpectAsync(DeskOps.Denied)).Text("reason"));
        await leg.Closed.Task.WaitAsync(Wait);
        Assert.Equal(0, running.Questions.Count);
        Assert.Equal(DeskState.Online, running.Host.State);
    }
}
