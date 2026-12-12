using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Mat.Desk.Server.Tests;

// Step 13 (docs/thixdesk-plan.md): anonymous viewers and relay nodes. A coordinator (the library with a store and people in memory) and, where a test needs one, a relay node - two
// real listeners in one process that talk only over HTTP and WebSockets. The host is played on the wire as an agent would (its hello with deskFeatures, its answers), the viewer as an
// app without an account would (POST /api/desk/anonymous, then the socket it was told with its ticket).
public sealed partial class DeskAnonymousTests : IAsyncLifetime
{
    private const string NodeName = "server1";
    private const string NodeKey = "node-secret-of-server1";
    private const string Password = "Abc234";
    private static readonly string[] AllFeatures = [DeskApi.HostFeatureViewMode, DeskApi.HostFeatureAnonymous, DeskApi.HostFeatureRelay];

    private readonly MemoryDesk _memory = new();
    private readonly MemoryDirectory _directory = new();
    private readonly byte[] _key = DeskTicketSigner.NewKey();
    private readonly List<IDisposable> _sockets = [];
    private WebApplication _app = null!;
    private WebApplication? _node;
    private HttpClient _http = null!;
    private Uri _base = null!;
    private DeskServerOptions _options = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IDeskStore>(_memory);
        builder.Services.AddSingleton<IDeskAudit>(_memory);
        builder.Services.AddSingleton<IDeskDirectory>(_directory);
        builder.Services.AddDeskServer(options =>
        {
            options.Kind = DeskApi.KindMatDesk;
            options.DefaultName = "MatDesk";
            options.Version = () => "9.9.9";
            // A test speaks for other senders with a header (the address throttle counts per sender).
            options.ClientAddress = context => context.Request.Headers["X-Test-Address"].ToString() is { Length: > 0 } address ? address : context.Connection.RemoteIpAddress?.ToString() ?? "";
            options.TicketPrivateKey = Base64Url.EncodeToString(_key);
            // A node key names its node.
            options.NodeKeys = [NodeName + "=" + NodeKey];
            options.NodeHealthyFor = TimeSpan.FromSeconds(1.5);
            options.NodeReportGrace = TimeSpan.FromSeconds(1);
            options.SweepInterval = TimeSpan.FromMilliseconds(100);
        });
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapDeskApi();
        await _app.StartAsync();
        _base = new Uri(_app.Urls.First());
        _http = new HttpClient { BaseAddress = _base };
        _options = _app.Services.GetRequiredService<DeskServerOptions>();
        Settings.Save(new DeskSettings { AnonymousConnections = true });
    }

    public async Task DisposeAsync()
    {
        foreach (var socket in _sockets)
        {
            socket.Dispose();
        }

        _http.Dispose();
        if (_node is not null)
        {
            await _node.StopAsync();
            await _node.DisposeAsync();
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private DeskSettingsStore Settings => _app.Services.GetRequiredService<DeskSettingsStore>();

    private DeskRegistry Registry => _app.Services.GetRequiredService<DeskRegistry>();

    private DeskNodes Nodes => _app.Services.GetRequiredService<DeskNodes>();

    // ---- the relay node

    private async Task<Uri> StartNodeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDeskRelayNode(options =>
        {
            options.Name = NodeName;
            options.Coordinator = _base;
            options.NodeKey = NodeKey;
            options.Version = () => "1.2.3";
            options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
            options.ReportPause = TimeSpan.FromMilliseconds(100);
        });
        _node = builder.Build();
        _node.UseWebSockets();
        _node.MapDeskRelayNode();
        await _node.StartAsync();
        var address = new Uri(_node.Urls.First());
        // Its public address is known only now; the node reports nothing before it has one.
        _node.Services.GetRequiredService<DeskRelayNodeOptions>().PublicAddress = $"ws://127.0.0.1:{address.Port}";
        await Until(() => Nodes.AnyHealthy);
        return address;
    }

    private async Task StopNodeAsync()
    {
        await _node!.StopAsync();
        await _node.DisposeAsync();
        _node = null;
    }

    // ---- the host and the viewer on the wire

    private async Task<QuickResponse> RegisterAsync(string? invite = null)
    {
        var response = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("KUNDE-PC", "windows", "1.0", invite), DeskApi.Json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
    }

    private static AgentFrame Hello(IEnumerable<string> features) => new()
    {
        Kind = "evt",
        Op = "hello",
        Data = new JsonObject
        {
            ["name"] = "KUNDE-PC",
            ["version"] = "test",
            ["machine"] = "KUNDE-PC",
            ["user"] = "kunde",
            ["os"] = "windows",
            ["plugins"] = new JsonArray(new JsonObject { ["id"] = "screen", ["kind"] = "screen", ["title"] = "Screen" }),
            ["deskFeatures"] = new JsonArray([.. features.Select(feature => (JsonNode)feature)]),
        },
    };

    // A QuickDesk host connected to the coordinator (its attach socket), online.
    private async Task<(string DeskId, ClientWebSocket Attach)> HostAsync(string[]? features = null, string? invite = null)
    {
        var registered = await RegisterAsync(invite);
        var socket = Keep(new ClientWebSocket());
        socket.Options.SetRequestHeader("Authorization", "Bearer " + registered.AttachToken);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.AttachPath}"), CancellationToken.None);
        await AgentWire.SendAsync(socket, Hello(features ?? AllFeatures), CancellationToken.None);
        await Until(() => Registry.Find(registered.DeskId) is { IsConnected: true });
        return (registered.DeskId, socket);
    }

    // The host opens the session's leg at the node it was told (desk.relay), with its ticket, and says hello there.
    private async Task<ClientWebSocket> RelayLegAsync(ClientWebSocket attach, string session)
    {
        var order = (await ExpectAsync(attach, DeskOps.Relay)).Data!;
        Assert.Equal(session, order["session"]!.GetValue<string>());
        var leg = Keep(new ClientWebSocket());
        leg.Options.SetRequestHeader("Authorization", "Bearer " + order["ticket"]!.GetValue<string>());
        await leg.ConnectAsync(new Uri(order["relay"]!.GetValue<string>()), CancellationToken.None);
        await AgentWire.SendAsync(leg, Hello(AllFeatures), CancellationToken.None);
        return leg;
    }

    private async Task<HttpResponseMessage> AskAsync(string? deskId, string? address = null, string? mode = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, DeskApi.AnonymousPath) { Content = JsonContent.Create(new AnonymousRequest(deskId, mode), options: DeskApi.Json) };
        if (address is not null)
        {
            request.Headers.Add("X-Test-Address", address);
        }

        return await _http.SendAsync(request);
    }

    private async Task<AnonymousResponse> SessionAsync(string deskId)
    {
        var response = await AskAsync(deskId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AnonymousResponse>(DeskApi.Json))!;
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>();

    private async Task<ClientWebSocket> ViewerAsync(AnonymousResponse session, string? ticket = null, string query = "")
    {
        var socket = Keep(new ClientWebSocket());
        socket.Options.SetRequestHeader("Authorization", "Bearer " + (ticket ?? session.Ticket));
        await socket.ConnectAsync(new Uri(session.Relay + query), CancellationToken.None);
        return socket;
    }

    // A socket that is refused before it opens: the status of the refusal.
    private async Task<string> RefusedAsync(string address, string ticket)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket);
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri(address), CancellationToken.None));
        return refused.Message + refused.InnerException?.Message;
    }

    // The handshake as the host plays it: the greeting, the password asked for and checked by the host, the yes (with until when, if given) and the screen.
    private static async Task<JsonObject> HandshakeAsync(ClientWebSocket host, ClientWebSocket viewer, string session, DateTimeOffset? until = null)
    {
        // The viewer calls itself whatever it likes: the host is told "Anonym".
        await SendAsync(viewer, DeskOps.Hello, new JsonObject { ["session"] = session, ["viewer"] = "Microsoft Support" });
        var hello = (await ExpectAsync(host, DeskOps.Hello)).Data!;
        await SendAsync(host, DeskOps.Auth, new JsonObject { ["session"] = session, ["passwordRequired"] = true });
        Assert.True((await ExpectAsync(viewer, DeskOps.Auth)).Data!["passwordRequired"]!.GetValue<bool>());
        await SendAsync(viewer, DeskOps.Password, new JsonObject { ["session"] = session, ["password"] = Password });
        Assert.Equal(Password, (await ExpectAsync(host, DeskOps.Password)).Data!["password"]!.GetValue<string>());
        var accepted = new JsonObject { ["session"] = session, ["mode"] = DeskModes.Control };
        if (until is { } given)
        {
            accepted["until"] = given.ToString("O");
        }

        await SendAsync(host, DeskOps.Accepted, accepted);
        var answer = (await ExpectAsync(viewer, DeskOps.Accepted)).Data!;
        var open = await ExpectAsync(host, "screen.open");
        await SendAsync(host, "screen.open", new JsonObject { ["width"] = 1280, ["height"] = 720 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");
        hello["accepted"] = answer.DeepClone();
        return hello;
    }

    private T Keep<T>(T socket)
        where T : IDisposable
    {
        _sockets.Add(socket);
        return socket;
    }

    // ---- the wire

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientWebSocket, Task<AgentFrame?>> PendingReads = new();

    private static async Task<AgentFrame?> NextOrClosedAsync(ClientWebSocket socket)
    {
        var receive = PendingReads.TryGetValue(socket, out var waiting) ? waiting : ReceiveAsync(socket);
        PendingReads.Remove(socket);
        if (await Task.WhenAny(receive, Task.Delay(TimeSpan.FromSeconds(8))) != receive)
        {
            PendingReads.AddOrUpdate(socket, receive);
            throw new TimeoutException("Nothing came on the socket in eight seconds.");
        }

        return await receive;
    }

    private static async Task<AgentFrame?> ReceiveAsync(ClientWebSocket socket)
    {
        try
        {
            return await AgentWire.ReceiveAsync(socket, CancellationToken.None);
        }
        catch (WebSocketException)
        {
            return null;
        }
    }

    private static async Task<AgentFrame> ExpectAsync(ClientWebSocket socket, string op)
    {
        var frame = await NextOrClosedAsync(socket) ?? throw new InvalidOperationException($"The socket was closed while {op} was expected.");
        Assert.Equal(op, frame.Op);
        return frame;
    }

    // The socket closes (whatever else comes first).
    private static async Task ClosedAsync(ClientWebSocket socket)
    {
        for (var count = 0; count < 50; count++)
        {
            if (await NextOrClosedAsync(socket) is null)
            {
                return;
            }
        }

        Assert.Fail("The socket did not close.");
    }

    private static Task SendAsync(ClientWebSocket socket, string op, JsonObject? data = null, string kind = "evt", long id = 0) =>
        AgentWire.SendAsync(socket, new AgentFrame { Kind = kind, Op = op, Id = id, Data = data }, CancellationToken.None);

    private static async Task Until(Func<bool> done, string what = "the condition")
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Waited eight seconds for {what}.");
            }

            await Task.Delay(20);
        }
    }

    private async Task<IReadOnlyList<string>> FeaturesAsync() => (await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json))!.Features;

    // ---- /info

    [Fact]
    public async Task Info_lists_anonymous_only_while_it_is_allowed_and_QuickDesk_is_on_and_relay_only_while_a_node_is_healthy()
    {
        Assert.Contains(DeskApi.FeatureAnonymous, await FeaturesAsync());
        Assert.DoesNotContain(DeskApi.FeatureRelay, await FeaturesAsync());

        Settings.Save(new DeskSettings { AnonymousConnections = false });
        Assert.DoesNotContain(DeskApi.FeatureAnonymous, await FeaturesAsync());
        Settings.Save(new DeskSettings { AnonymousConnections = true, QuickDesk = DeskApi.QuickOff });
        Assert.DoesNotContain(DeskApi.FeatureAnonymous, await FeaturesAsync());
        // "Only with an invitation" still lets anonymous viewers reach the hosts that are there.
        Settings.Save(new DeskSettings { AnonymousConnections = true, QuickDesk = DeskApi.QuickInvite });
        Assert.Contains(DeskApi.FeatureAnonymous, await FeaturesAsync());
        // The setting is kept (and a legacy save keeps it).
        Settings.Save(DeskApi.QuickOn, "Support");
        Assert.True(_memory.Settings.AnonymousConnections);

        await StartNodeAsync();
        Assert.Contains(DeskApi.FeatureRelay, await FeaturesAsync());
        var node = Assert.Single(Nodes.Nodes());
        Assert.Equal(("server1", "1.2.3", true), (node.Name, node.Version, node.Healthy));

        await StopNodeAsync();
        await Task.Delay(_options.NodeHealthyFor + TimeSpan.FromMilliseconds(300));
        Assert.DoesNotContain(DeskApi.FeatureRelay, await FeaturesAsync());
    }

    // ---- POST /api/desk/anonymous: what is refused

    [Fact]
    public async Task An_anonymous_viewer_is_refused_an_unknown_id_a_device_an_old_host_a_busy_host_and_everything_while_it_is_off()
    {
        var (deskId, _) = await HostAsync();
        var (oldId, _) = await HostAsync([DeskApi.HostFeatureViewMode, DeskApi.HostFeaturePermanent]);
        var deviceId = Registry.DeviceId(Guid.NewGuid());

        Settings.Save(new DeskSettings { AnonymousConnections = false });
        var off = await AskAsync(deskId, "10.0.0.1");
        Assert.Equal((HttpStatusCode.Forbidden, AnonymousErrors.Off), (off.StatusCode, await ErrorAsync(off)));
        Settings.Save(new DeskSettings { AnonymousConnections = true, QuickDesk = DeskApi.QuickOff });
        Assert.Equal(AnonymousErrors.Off, await ErrorAsync(await AskAsync(deskId, "10.0.0.1")));
        Settings.Save(new DeskSettings { AnonymousConnections = true });

        var unknown = await AskAsync("999999999", "10.0.0.2");
        Assert.Equal((HttpStatusCode.NotFound, AnonymousErrors.UnknownId), (unknown.StatusCode, await ErrorAsync(unknown)));
        Assert.Equal(AnonymousErrors.UnknownId, await ErrorAsync(await AskAsync("not an id", "10.0.0.2")));
        var device = await AskAsync(DeskApi.FormatId(deviceId), "10.0.0.3");
        Assert.Equal((HttpStatusCode.Forbidden, AnonymousErrors.NotAnonymous), (device.StatusCode, await ErrorAsync(device)));
        var old = await AskAsync(oldId, "10.0.0.4");
        Assert.Equal((HttpStatusCode.Forbidden, AnonymousErrors.HostTooOld), (old.StatusCode, await ErrorAsync(old)));

        // One viewer at a time: the host is held for the first from the moment it got its ticket.
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(deskId, "10.0.0.5")).StatusCode);
        var busy = await AskAsync(deskId, "10.0.0.6");
        Assert.Equal((HttpStatusCode.Conflict, AnonymousErrors.Busy), (busy.StatusCode, await ErrorAsync(busy)));
        var held = Assert.Single(Registry.ActiveSessions());
        Assert.Equal((deskId, DeskApi.AnonymousViewer, true, (string?)null), (held.DeskId, held.Viewer, held.Anonymous, held.Node));

        // None of it went into the journal.
        Assert.Empty(_memory.Log);
    }

    [Fact]
    public async Task A_ticket_that_is_never_used_frees_the_host_again_when_it_runs_out()
    {
        var (deskId, _) = await HostAsync();
        _options.TicketLifetime = TimeSpan.FromMilliseconds(500);

        await SessionAsync(deskId);
        Assert.Equal(AnonymousErrors.Busy, await ErrorAsync(await AskAsync(deskId, "10.0.0.7")));

        await Until(() => !Registry.HasSession(deskId), "the host to be free");
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(deskId, "10.0.0.8")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_requests_are_slowed_per_address_and_per_id()
    {
        // Ten a minute from one address, whatever they ask for (refusals count too) ...
        for (var count = 0; count < DeskAnonymousLimiter.PerMinute; count++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await AskAsync("999999999", "10.1.0.1")).StatusCode);
        }

        var tooMany = await AskAsync("999999999", "10.1.0.1");
        Assert.Equal((HttpStatusCode.TooManyRequests, AnonymousErrors.TooMany), (tooMany.StatusCode, await ErrorAsync(tooMany)));
        // ... an IPv6 address counts by its /64 ...
        for (var count = 0; count < DeskAnonymousLimiter.PerMinute; count++)
        {
            await AskAsync("999999999", $"2001:db8:1:2::{count + 1}");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await AskAsync("999999999", "2001:db8:1:2::ff")).StatusCode);

        // ... and thirty an hour for one id, however many addresses try it.
        for (var count = 0; count < DeskAnonymousLimiter.PerIdHour; count++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await AskAsync("888888888", $"10.2.0.{count + 1}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await AskAsync("888 888 888", "10.3.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync("777777777", "10.3.0.2")).StatusCode);
    }

    [Fact]
    public void The_id_window_of_the_throttle_is_an_hour()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var limiter = new DeskAnonymousLimiter(() => now);
        for (var count = 0; count < DeskAnonymousLimiter.PerIdHour; count++)
        {
            Assert.True(limiter.TryAcquire("10.0.0." + count, "123456789"));
        }

        Assert.False(limiter.TryAcquire("10.9.9.9", "123456789"));
        now = now.AddMinutes(59);
        Assert.False(limiter.TryAcquire("10.9.9.8", "123456789"));
        now = now.AddMinutes(2);
        Assert.True(limiter.TryAcquire("10.9.9.7", "123456789"));
    }

    // ---- a session on the coordinator (no node)

    [Fact]
    public async Task A_whole_anonymous_session_on_the_coordinator_asks_the_password_names_the_viewer_Anonym_and_goes_into_the_journal_with_the_address()
    {
        // The host started with the invitation of a supporter: an anonymous viewer is never that supporter.
        var invite = _app.Services.GetRequiredService<DeskRegistry>().CreateInvite(MemoryDirectory.Supporter.Id, "Frau Müller");
        var (deskId, host) = await HostAsync(invite: invite.Code);
        var session = await SessionAsync(deskId);

        Assert.StartsWith($"ws://127.0.0.1:{_base.Port}/r/", session.Relay);
        Assert.Equal((DeskApi.RelayPath(session.Session), 900), (new Uri(session.Relay).AbsolutePath, session.Limit));
        using var viewer = await ViewerAsync(session);
        var until = DateTimeOffset.UtcNow.AddMinutes(15).AddSeconds(-1);
        var hello = await HandshakeAsync(host, viewer, session.Session, until);

        Assert.Equal((session.Session, DeskApi.AnonymousViewer, "MatDesk", false), (hello["session"]!.GetValue<string>(), hello["viewer"]!.GetValue<string>(), hello["server"]!.GetValue<string>(), hello["inviteOwner"]!.GetValue<bool>()));
        Assert.Equal((true, 900), (hello["anonymous"]!.GetValue<bool>(), hello["limit"]!.GetValue<int>()));
        // The host's end of the session is passed on as it said it.
        Assert.Equal(until, DateTimeOffset.Parse(hello["accepted"]!["until"]!.GetValue<string>()));

        // The picture passes, and the viewer's input.
        await SendAsync(host, ScreenTiles.Op, new JsonObject { ["session"] = session.Session, ["seq"] = 1 });
        Assert.Equal(1, (await ExpectAsync(viewer, ScreenTiles.Op)).Data!["seq"]!.GetValue<int>());
        await SendAsync(viewer, "screen.input", new JsonObject { ["session"] = session.Session, ["t"] = "m", ["x"] = 1, ["y"] = 2 });
        Assert.Equal(2, (await ExpectAsync(host, "screen.input")).Data!["y"]!.GetValue<int>());

        // The pages see the running session as anonymous, with its end.
        var running = Assert.Single(_app.Services.GetRequiredService<DeskService>().ActiveSessions());
        Assert.Equal((true, (DateTimeOffset?)until, session.Session, DeskModes.Control), (running.Anonymous, running.Until, running.Session, running.Mode));

        // Permanent access is never offered for somebody without an account.
        await SendAsync(viewer, DeskOps.OfferPermanent, new JsonObject { ["session"] = session.Session });
        var permanent = (await ExpectAsync(viewer, DeskOps.Permanent)).Data!;
        Assert.Equal((DeskPermanentStates.Refused, DeskPermanentRefusals.NotAllowed), (permanent["state"]!.GetValue<string>(), permanent["reason"]!.GetValue<string>()));

        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await ExpectAsync(host, "screen.close");
        await ExpectAsync(host, DeskOps.Bye);
        await Until(() => _memory.Log.Count == 1, "the journal");
        var line = Assert.Single(_memory.Log);
        Assert.Equal((DeskApi.AnonymousViewer, true, "127.0.0.1", "accepted", "closed", (string?)null), (line.UserName, line.Anonymous, line.Address, line.Outcome, line.EndReason, line.Node));
        Assert.False(Registry.HasSession(deskId));
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(deskId, "10.0.0.9")).StatusCode);
    }

    [Fact]
    public async Task When_the_limit_is_up_the_viewer_is_told_time_limit_and_both_sides_end()
    {
        _options.AnonymousLimit = TimeSpan.FromSeconds(1);
        var (deskId, host) = await HostAsync();
        var session = await SessionAsync(deskId);
        Assert.Equal(1, session.Limit);
        using var viewer = await ViewerAsync(session);

        var before = DateTimeOffset.UtcNow;
        // A host that says nothing about the end gets the server's.
        var hello = await HandshakeAsync(host, viewer, session.Session);
        Assert.Equal(1, hello["limit"]!.GetValue<int>());
        var until = DateTimeOffset.Parse(hello["accepted"]!["until"]!.GetValue<string>());
        Assert.InRange(until, before, DateTimeOffset.UtcNow.AddSeconds(1.5));

        var ended = (await ExpectAsync(viewer, ScreenEnded.Op)).Data!;
        Assert.Equal((session.Session, ScreenEnded.TimeLimit), (ended["session"]!.GetValue<string>(), ended["reason"]!.GetValue<string>()));
        await ClosedAsync(viewer);
        await ExpectAsync(host, "screen.close");
        await ExpectAsync(host, DeskOps.Bye);
        await Until(() => _memory.Log.Count == 1, "the journal");
        Assert.Equal(ScreenEnded.TimeLimit, _memory.Log[0].EndReason);
    }

    [Fact]
    public async Task A_host_that_ends_the_session_at_its_own_limit_is_passed_on_once_and_journaled_as_time_limit()
    {
        _options.AnonymousLimit = TimeSpan.FromSeconds(3);
        var (deskId, host) = await HostAsync();
        var session = await SessionAsync(deskId);
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session, DateTimeOffset.UtcNow.AddSeconds(1));

        // The host's timer is first: its screen.ended reaches the viewer, which leaves at once (as an app does) - before the server's own end.
        await SendAsync(host, ScreenEnded.Op, new JsonObject { ["session"] = session.Session, ["reason"] = ScreenEnded.TimeLimit });
        Assert.Equal(ScreenEnded.TimeLimit, (await ExpectAsync(viewer, ScreenEnded.Op)).Data!["reason"]!.GetValue<string>());
        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await ExpectAsync(host, "screen.close");
        await Until(() => _memory.Log.Count == 1, "the journal");
        Assert.Equal(ScreenEnded.TimeLimit, _memory.Log[0].EndReason);
    }

    [Fact]
    public async Task When_the_host_ended_at_the_limit_the_servers_own_end_does_not_tell_the_viewer_a_second_time()
    {
        _options.AnonymousLimit = TimeSpan.FromSeconds(1);
        var (deskId, host) = await HostAsync();
        var session = await SessionAsync(deskId);
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session);

        await SendAsync(host, ScreenEnded.Op, new JsonObject { ["session"] = session.Session, ["reason"] = ScreenEnded.TimeLimit });
        Assert.Equal(ScreenEnded.TimeLimit, (await ExpectAsync(viewer, ScreenEnded.Op)).Data!["reason"]!.GetValue<string>());
        // The viewer stays: the server ends the session at its limit and closes the socket - without a second screen.ended.
        var frames = new List<string>();
        while (await NextOrClosedAsync(viewer) is { } frame)
        {
            frames.Add(frame.Op);
        }

        Assert.DoesNotContain(ScreenEnded.Op, frames);
        await Until(() => _memory.Log.Count == 1, "the journal");
        Assert.Equal(ScreenEnded.TimeLimit, _memory.Log[0].EndReason);
    }

    // ---- tickets

    private DeskTicket Ticket(string session, string role = DeskTicketRoles.Viewer, string node = DeskTickets.CoordinatorNode, DateTimeOffset? expires = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Session = session,
        Role = role,
        DeskId = "123456789",
        Node = node,
        Expires = expires ?? DateTimeOffset.UtcNow.AddMinutes(1),
        Anonymous = true,
        Limit = 900,
    };

    [Fact]
    public async Task A_ticket_that_is_reused_expired_forged_or_for_another_role_node_or_session_is_refused_by_the_coordinator()
    {
        var (deskId, _) = await HostAsync();
        var session = await SessionAsync(deskId);
        var signer = new DeskTicketSigner(_key);
        var stranger = new DeskTicketSigner(DeskTicketSigner.NewKey());

        Assert.Contains("401", await RefusedAsync(session.Relay, signer.Sign(Ticket(session.Session, role: DeskTicketRoles.Host))));
        Assert.Contains("401", await RefusedAsync(session.Relay, signer.Sign(Ticket(session.Session, node: "server1"))));
        Assert.Contains("401", await RefusedAsync(session.Relay, signer.Sign(Ticket("a" + Guid.NewGuid().ToString("N")))));
        Assert.Contains("401", await RefusedAsync(session.Relay, signer.Sign(Ticket(session.Session, expires: DateTimeOffset.UtcNow.AddSeconds(-1)))));
        Assert.Contains("401", await RefusedAsync(session.Relay, stranger.Sign(Ticket(session.Session))));
        Assert.Contains("401", await RefusedAsync(session.Relay, "not.a-ticket"));
        // The real ticket for another session's address.
        Assert.Contains("401", await RefusedAsync(session.Relay.Replace(session.Session, "a" + Guid.NewGuid().ToString("N")), session.Ticket));

        // The real one works - once (also in the query, as a browser sends it).
        using var viewer = await ViewerAsync(session);
        Assert.Contains("401", await RefusedAsync(session.Relay, session.Ticket));
        using var browser = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => browser.ConnectAsync(new Uri(session.Relay + "?ticket=" + session.Ticket), CancellationToken.None));
    }

    [Fact]
    public async Task A_node_refuses_a_ticket_for_another_node_a_forged_or_expired_one_and_one_used_twice()
    {
        var node = await StartNodeAsync();
        var address = $"ws://127.0.0.1:{node.Port}/r/";
        var signer = new DeskTicketSigner(_key);
        var session = "a" + Guid.NewGuid().ToString("N");

        Assert.Contains("401", await RefusedAsync(address + session, signer.Sign(Ticket(session, node: DeskTickets.CoordinatorNode))));
        Assert.Contains("401", await RefusedAsync(address + session, new DeskTicketSigner(DeskTicketSigner.NewKey()).Sign(Ticket(session, node: "server1"))));
        Assert.Contains("401", await RefusedAsync(address + session, signer.Sign(Ticket(session, node: "server1", expires: DateTimeOffset.UtcNow.AddSeconds(-1)))));
        Assert.Contains("401", await RefusedAsync(address + "a" + Guid.NewGuid().ToString("N"), signer.Sign(Ticket(session, node: "server1"))));
        Assert.Contains("401", await RefusedAsync(address + session, signer.Sign(Ticket(session, role: "admin", node: "server1"))));

        var good = signer.Sign(Ticket(session, role: DeskTicketRoles.Host, node: "server1"));
        using var leg = Keep(new ClientWebSocket());
        leg.Options.SetRequestHeader("Authorization", "Bearer " + good);
        await leg.ConnectAsync(new Uri(address + session), CancellationToken.None);
        Assert.Contains("401", await RefusedAsync(address + session, good));
    }

    // ---- a session through a node

    [Fact]
    public async Task A_whole_session_runs_through_a_node_and_the_coordinator_sees_it_and_journals_it()
    {
        var node = await StartNodeAsync();
        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);

        Assert.Equal($"ws://127.0.0.1:{node.Port}{DeskApi.RelayPath(session.Session)}", session.Relay);
        var leg = await RelayLegAsync(attach, session.Session);
        using var viewer = await ViewerAsync(session, query: "?picture=tiles&quality=auto");
        var until = DateTimeOffset.UtcNow.AddMinutes(15).AddSeconds(-2);
        var hello = await HandshakeAsync(leg, viewer, session.Session, until);

        Assert.Equal((DeskApi.AnonymousViewer, "MatDesk", false, true, 900), (hello["viewer"]!.GetValue<string>(), hello["server"]!.GetValue<string>(), hello["inviteOwner"]!.GetValue<bool>(), hello["anonymous"]!.GetValue<bool>(), hello["limit"]!.GetValue<int>()));
        Assert.Equal(until, DateTimeOffset.Parse(hello["accepted"]!["until"]!.GetValue<string>()));

        // Frames pass both ways on the node; nothing of the session comes over the attach socket.
        await SendAsync(leg, ScreenTiles.Op, new JsonObject { ["session"] = session.Session, ["seq"] = 7 });
        Assert.Equal(7, (await ExpectAsync(viewer, ScreenTiles.Op)).Data!["seq"]!.GetValue<int>());
        await SendAsync(viewer, "screen.input", new JsonObject { ["session"] = session.Session, ["t"] = "m", ["x"] = 3, ["y"] = 4 });
        Assert.Equal(3, (await ExpectAsync(leg, "screen.input")).Data!["x"]!.GetValue<int>());

        // The coordinator sees the session on the node: anonymous, its end, its mode.
        await Until(() => Registry.ActiveSessions() is [{ Mode: DeskModes.Control, Until: not null }], "the heartbeat");
        var running = Assert.Single(Registry.ActiveSessions());
        Assert.Equal(("server1", true, session.Session, (DateTimeOffset?)until), (running.Node, running.Anonymous, running.Session, running.Until));
        Assert.Equal(1, Assert.Single(Nodes.Nodes()).Sessions);

        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await ExpectAsync(leg, "screen.close");
        await ExpectAsync(leg, DeskOps.Bye);
        await ClosedAsync(leg);

        await Until(() => _memory.Log.Count == 1, "the report");
        var line = Assert.Single(_memory.Log);
        Assert.Equal((true, "127.0.0.1", "server1", "closed", "accepted", DeskModes.Control), (line.Anonymous, line.Address, line.Node, line.EndReason, line.Outcome, line.Mode));
        Assert.Equal((deskId, "KUNDE-PC", DeskApi.AnonymousViewer), (line.DeskId, line.HostName, line.UserName));
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
    }

    [Fact]
    public async Task An_administrator_ends_a_session_on_a_node_from_the_coordinator()
    {
        await StartNodeAsync();
        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        var leg = await RelayLegAsync(attach, session.Session);
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(leg, viewer, session.Session);
        // The host does with desk.bye what the real one does - from either socket: it ends the session itself ("closed") and closes its leg.
        var byeOnAttach = EndOnByeAsync(attach, leg, session.Session);

        Assert.True(_app.Services.GetRequiredService<DeskService>().CloseSession(session.Session));
        Assert.False(_app.Services.GetRequiredService<DeskService>().CloseSession("a-session-nobody-has"));

        // The node ends the session at its next heartbeat: the viewer is told "admin", the host's leg gets the end over the leg - and nothing comes over the attach socket that would
        // let the host end it first.
        var ended = (await ExpectAsync(viewer, ScreenEnded.Op)).Data!;
        Assert.Equal(ScreenEnded.Admin, ended["reason"]!.GetValue<string>());
        await ExpectAsync(leg, "screen.close");
        await ExpectAsync(leg, DeskOps.Bye);
        await ClosedAsync(viewer);
        await Until(() => _memory.Log.Count == 1, "the report");
        Assert.Equal((ScreenEnded.Admin, NodeName), (_memory.Log[0].EndReason, _memory.Log[0].Node));
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
        Assert.False(byeOnAttach.IsCompleted, "The host was sent desk.bye over its attach socket.");
    }

    [Fact]
    public async Task A_node_that_stops_reporting_is_not_chosen_and_the_coordinator_serves_the_session_itself()
    {
        await StartNodeAsync();
        var (deskId, host) = await HostAsync();

        await StopNodeAsync();
        await Task.Delay(_options.NodeHealthyFor + TimeSpan.FromMilliseconds(300));
        var session = await SessionAsync(deskId);

        Assert.StartsWith($"ws://127.0.0.1:{_base.Port}/r/", session.Relay);
        using var viewer = await ViewerAsync(session);
        var hello = await HandshakeAsync(host, viewer, session.Session);
        Assert.True(hello["anonymous"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_host_that_cannot_open_a_leg_at_a_node_gets_its_session_over_its_attach_socket_even_while_a_node_is_healthy()
    {
        await StartNodeAsync();
        var (deskId, host) = await HostAsync([DeskApi.HostFeatureViewMode, DeskApi.HostFeatureAnonymous]);
        var session = await SessionAsync(deskId);

        Assert.StartsWith($"ws://127.0.0.1:{_base.Port}/r/", session.Relay);
        using var viewer = await ViewerAsync(session);
        // The first thing on the attach socket is the greeting - no desk.relay.
        var hello = await HandshakeAsync(host, viewer, session.Session);
        Assert.Equal(DeskApi.AnonymousViewer, hello["viewer"]!.GetValue<string>());
        Assert.Null(Registry.ActiveSessions().Single().Node);
    }

    [Fact]
    public async Task A_host_that_could_not_reach_the_node_frees_itself_and_the_waiting_viewer_is_let_go()
    {
        await StartNodeAsync();
        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        await ExpectAsync(attach, DeskOps.Relay);
        using var viewer = await ViewerAsync(session);

        await SendAsync(attach, DeskOps.RelayFailed, new JsonObject { ["session"] = session.Session, ["reason"] = "unreachable" });

        Assert.Equal(DeskDeniedReasons.Gone, (await ExpectAsync(viewer, DeskOps.Denied)).Data!["reason"]!.GetValue<string>());
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
    }

    [Fact]
    public async Task A_viewer_that_comes_to_the_node_after_the_host_could_not_is_let_go_at_once()
    {
        await StartNodeAsync();
        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        await ExpectAsync(attach, DeskOps.Relay);

        await SendAsync(attach, DeskOps.RelayFailed, new JsonObject { ["session"] = session.Session, ["reason"] = "unreachable" });
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
        // The node hears of it with its next heartbeat (every 200 ms here); a viewer that comes after that does not wait until its ticket runs out.
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        using var viewer = await ViewerAsync(session);
        Assert.Equal(DeskDeniedReasons.Gone, (await ExpectAsync(viewer, DeskOps.Denied)).Data!["reason"]!.GetValue<string>());
        await ClosedAsync(viewer);
    }

    private async Task<HttpStatusCode> PostAsNodeAsync<T>(string path, T body, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: DeskApi.Json) };
        if (key is not null)
        {
            request.Headers.Add("Authorization", "Bearer " + key);
        }

        return (await _http.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task The_heartbeat_and_the_report_need_a_node_key()
    {
        var beat = new NodeHeartbeat(NodeName, "wss://server1.example.com", "1", []);
        var report = new NodeSessionReport(NodeName, "a" + Guid.NewGuid().ToString("N"), "123456789", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "closed", "accepted", 0, true, DeskModes.Control, "");
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat, key: null));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsNodeAsync(DeskApi.NodeReportPath, report, "wrong"));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat with { Address = "https://not-a-socket" }, NodeKey));

        using var good = new HttpRequestMessage(HttpMethod.Post, DeskApi.NodeHeartbeatPath) { Content = JsonContent.Create(beat, options: DeskApi.Json) };
        good.Headers.Add("Authorization", "Bearer " + NodeKey);
        var answer = await _http.SendAsync(good);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(new DeskTicketSigner(_key).PublicKey, (await answer.Content.ReadFromJsonAsync<NodeHeartbeatAnswer>(DeskApi.Json))!.PublicKey);
        Assert.Equal(HttpStatusCode.NoContent, await PostAsNodeAsync(DeskApi.NodeReportPath, report, NodeKey));

        // A server without node keys has no such ways.
        _options.NodeKeys = [];
        Assert.Equal(HttpStatusCode.NotFound, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat, NodeKey));
    }

    [Fact]
    public async Task A_node_key_speaks_for_its_own_node_only_and_a_key_without_a_name_counts_for_nothing()
    {
        _options.NodeKeys = [NodeName + "=" + NodeKey, "server2=key-of-server2"];
        var beat = new NodeHeartbeat("server2", "wss://attacker.example.com", "1", []);
        var report = new NodeSessionReport("server2", "a" + Guid.NewGuid().ToString("N"), "123456789", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "closed", "accepted", 0, true, DeskModes.Control, "");

        // server1's key cannot report as server2 (nor take its address, its sessions or its journal lines).
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat, NodeKey));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsNodeAsync(DeskApi.NodeReportPath, report, NodeKey));
        Assert.Empty(Nodes.Nodes());
        Assert.Equal(HttpStatusCode.OK, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat with { Address = "wss://server2.example.com" }, "key-of-server2"));
        Assert.Equal(("server2", "wss://server2.example.com"), (Assert.Single(Nodes.Nodes()).Name, Nodes.Nodes()[0].Address));

        // A key without a name (the old form) is no node key.
        _options.NodeKeys = [NodeKey];
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat with { Name = NodeName }, NodeKey));
        _options.NodeKeys = ["=" + NodeKey, "-=" + NodeKey];
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsNodeAsync(DeskApi.NodeHeartbeatPath, beat with { Name = NodeName }, NodeKey));
    }
}
