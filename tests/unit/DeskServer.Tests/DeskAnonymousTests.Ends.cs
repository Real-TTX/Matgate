using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mat.Desk.Server.Tests;

// Step 13: what must not hold a host - a request on "/r/{session}" that cannot be served, a socket that took its ticket and got no relay, a viewer that stops reading, a session the
// coordinator gave up while one of its sockets waited at the node, a host whose attach socket was replaced - and what the tickets give away.
public sealed partial class DeskAnonymousTests
{
    // ---- the host's side as the real host plays it

    // The real host takes desk.bye from either socket and ends the session itself: its screen says "closed", and its leg closes. True once it did.
    private static async Task<bool> EndOnByeAsync(ClientWebSocket attach, ClientWebSocket leg, string session)
    {
        try
        {
            while (await AgentWire.ReceiveAsync(attach, CancellationToken.None) is { } frame)
            {
                if (frame.Op == DeskOps.Bye && frame.Text("session") == session)
                {
                    await SendAsync(leg, ScreenEnded.Op, new JsonObject { ["session"] = session, ["reason"] = "closed" });
                    await leg.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
        }

        return false;
    }

    // The host sends pictures the viewer never reads (about a megabyte each) - until its leg is closed (the session was ended).
    private static async Task FloodAsync(ClientWebSocket host, string session, int megabytes)
    {
        var blob = new string('x', 1_000_000);
        try
        {
            for (var count = 0; count < megabytes; count++)
            {
                await SendAsync(host, ScreenTiles.Op, new JsonObject { ["session"] = session, ["seq"] = count + 1, ["blob"] = blob });
            }
        }
        catch (WebSocketException)
        {
        }
    }

    private static DeskTicket ReadTicket(string text)
    {
        Assert.True(DeskTicketText.TrySplit(text, out var payload, out _));
        return DeskTicketText.Read(payload) ?? throw new InvalidOperationException("Not a ticket.");
    }

    // ---- the coordinator's own socket: a request that cannot be served uses up nothing

    [Fact]
    public async Task A_bad_query_on_the_coordinators_socket_does_not_use_up_the_ticket()
    {
        var (deskId, host) = await HostAsync();
        var session = await SessionAsync(deskId);

        Assert.Contains("400", await RefusedAsync(session.Relay + "?picture=bogus", session.Ticket));
        // The ticket still counts for the request it was meant for.
        using var viewer = await ViewerAsync(session);
        Assert.Equal(DeskApi.AnonymousViewer, (await HandshakeAsync(host, viewer, session.Session))["viewer"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_bad_query_on_the_coordinators_socket_does_not_hold_the_host_beyond_the_ticket()
    {
        _options.TicketLifetime = TimeSpan.FromSeconds(1);
        var (deskId, _) = await HostAsync();
        var session = await SessionAsync(deskId);

        Assert.Contains("400", await RefusedAsync(session.Relay + "?picture=bogus", session.Ticket));
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(deskId, "10.0.0.31")).StatusCode);
    }

    [Fact]
    public async Task A_request_on_the_coordinators_socket_that_is_no_WebSocket_is_refused_and_uses_up_nothing()
    {
        _options.TicketLifetime = TimeSpan.FromSeconds(2);
        var (deskId, host) = await HostAsync();
        var session = await SessionAsync(deskId);

        using var plain = new HttpRequestMessage(HttpMethod.Get, session.Relay.Replace("ws://", "http://"));
        plain.Headers.Add("Authorization", "Bearer " + session.Ticket);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(plain)).StatusCode);

        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session);
        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
    }

    [Fact]
    public async Task An_administrator_frees_a_host_whose_ticket_was_taken_by_a_socket_that_got_no_relay()
    {
        var (deskId, _) = await HostAsync();
        var session = await SessionAsync(deskId);
        // A socket took the ticket and never got its relay (its upgrade failed, it went away in between).
        Assert.NotNull(Nodes.Use(session.Session));

        Assert.True(Nodes.Close(session.Session));
        Assert.False(Registry.HasSession(deskId));
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(deskId, "10.0.0.32")).StatusCode);
    }

    [Fact]
    public async Task A_ticket_taken_by_a_socket_that_got_no_relay_frees_the_host_when_it_runs_out()
    {
        _options.TicketLifetime = TimeSpan.FromMilliseconds(500);
        var (deskId, _) = await HostAsync();
        var session = await SessionAsync(deskId);
        Assert.NotNull(Nodes.Use(session.Session));

        await Until(() => !Registry.HasSession(deskId), "the host to be free");
    }

    // ---- a viewer that stops reading

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_viewer_that_stops_reading_is_ended_by_the_limit_and_the_host_is_free_again(bool throughNode)
    {
        _options.AnonymousLimit = TimeSpan.FromSeconds(2);
        if (throughNode)
        {
            await StartNodeAsync();
        }

        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        var host = throughNode ? await RelayLegAsync(attach, session.Session) : attach;
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session);

        // More than the sockets take in, less than the viewer may fall behind: it is the end of the session that has to cut it off.
        await FloodAsync(host, session.Session, megabytes: 24);
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
        await Until(() => _memory.Log.Count == 1, "the journal");
        Assert.Equal((ScreenEnded.TimeLimit, throughNode ? NodeName : null), (_memory.Log[0].EndReason, _memory.Log[0].Node));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_viewer_that_stops_reading_is_ended_by_an_administrator_and_the_host_is_free_again(bool throughNode)
    {
        if (throughNode)
        {
            await StartNodeAsync();
        }

        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        var host = throughNode ? await RelayLegAsync(attach, session.Session) : attach;
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session);
        await FloodAsync(host, session.Session, megabytes: 24);

        Assert.True(Nodes.Close(session.Session));
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
        await Until(() => _memory.Log.Count == 1, "the journal");
        Assert.Equal((ScreenEnded.Admin, throughNode ? NodeName : null), (_memory.Log[0].EndReason, _memory.Log[0].Node));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_viewer_that_falls_too_far_behind_is_cut_off_and_the_host_is_free_again(bool throughNode)
    {
        if (throughNode)
        {
            await StartNodeAsync();
        }

        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        var host = throughNode ? await RelayLegAsync(attach, session.Session) : attach;
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session);

        // No limit, nobody ends it: what waits for the viewer may not grow without end.
        await FloodAsync(host, session.Session, megabytes: 48);
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
    }

    // ---- what the tickets say

    [Fact]
    public async Task The_viewers_ticket_does_not_name_the_PC_and_the_hosts_ticket_does_not_carry_the_viewers_address()
    {
        await StartNodeAsync();
        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        var order = (await ExpectAsync(attach, DeskOps.Relay)).Data!;

        var viewerTicket = ReadTicket(session.Ticket);
        var hostTicket = ReadTicket(order["ticket"]!.GetValue<string>());
        Assert.Equal((DeskTicketRoles.Viewer, "", "127.0.0.1"), (viewerTicket.Role, viewerTicket.HostName, viewerTicket.Address));
        Assert.Equal((DeskTicketRoles.Host, "KUNDE-PC", ""), (hostTicket.Role, hostTicket.HostName, hostTicket.Address));

        // The session runs with each side's ticket, and the node's report goes into the journal with both (the coordinator kept them).
        using var leg = Keep(new ClientWebSocket());
        leg.Options.SetRequestHeader("Authorization", "Bearer " + order["ticket"]!.GetValue<string>());
        await leg.ConnectAsync(new Uri(order["relay"]!.GetValue<string>()), CancellationToken.None);
        await AgentWire.SendAsync(leg, Hello(AllFeatures), CancellationToken.None);
        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(leg, viewer, session.Session);
        await Until(() => Registry.ActiveSessions() is [{ Mode: DeskModes.Control }], "the heartbeat");
        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => _memory.Log.Count == 1, "the report");
        Assert.Equal(("KUNDE-PC", "127.0.0.1", NodeName), (_memory.Log[0].HostName, _memory.Log[0].Address, _memory.Log[0].Node));
    }

    [Fact]
    public async Task The_viewers_ticket_of_a_session_on_the_coordinator_does_not_name_the_PC_either()
    {
        var (deskId, host) = await HostAsync([DeskApi.HostFeatureViewMode, DeskApi.HostFeatureAnonymous]);
        var session = await SessionAsync(deskId);
        Assert.Equal(("", DeskTickets.CoordinatorNode), (ReadTicket(session.Ticket).HostName, ReadTicket(session.Ticket).Node));

        using var viewer = await ViewerAsync(session);
        await HandshakeAsync(host, viewer, session.Session);
        await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => _memory.Log.Count == 1, "the journal");
        Assert.Equal(("KUNDE-PC", "127.0.0.1"), (_memory.Log[0].HostName, _memory.Log[0].Address));
    }

    // ---- the node: a session the coordinator gave up while one side waited

    [Fact]
    public async Task A_viewer_that_comes_to_the_node_after_the_coordinator_ended_the_session_while_the_host_waited_is_let_go_at_once()
    {
        await StartNodeAsync();
        _options.TicketLifetime = TimeSpan.FromSeconds(6);
        var (deskId, attach) = await HostAsync();
        var session = await SessionAsync(deskId);
        using var leg = await RelayLegAsync(attach, session.Session);
        await Until(() => Registry.ActiveSessions() is [{ Node: NodeName }], "the session on the node");

        Assert.True(Nodes.Close(session.Session));
        // The node lets the waiting host's leg go with its next heartbeat ...
        await ClosedAsync(leg);

        // ... and the viewer that comes after that is not kept waiting until its ticket runs out.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var viewer = await ViewerAsync(session);
        Assert.Equal(DeskDeniedReasons.Gone, (await ExpectAsync(viewer, DeskOps.Denied)).Data!["reason"]!.GetValue<string>());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"The viewer waited {watch.Elapsed.TotalSeconds:0.0} s.");
        await Until(() => !Registry.HasSession(deskId), "the host to be free");
    }

    // ---- desk.relayFailed on a replaced attach socket

    [Fact]
    public async Task A_host_whose_attach_socket_was_replaced_is_still_heard_when_it_could_not_reach_the_node()
    {
        await StartNodeAsync();
        var registered = await RegisterAsync();
        var first = await AttachAsync(registered);
        var session = await SessionAsync(registered.DeskId);
        await ExpectAsync(first, DeskOps.Relay);

        // The network flaps while the host tries the node: its attach socket is replaced by a new one, and the failure comes over that.
        var before = Registry.Find(registered.DeskId)!.Link;
        var second = await AttachAsync(registered);
        await Until(() => Registry.Find(registered.DeskId) is { IsConnected: true, Link: { } now } && !ReferenceEquals(now, before), "the new attach socket");
        await SendAsync(second, DeskOps.RelayFailed, new JsonObject { ["session"] = session.Session, ["reason"] = "unreachable" });

        // The host is free at once (not only when the held session runs out, a minute later).
        await Until(() => !Registry.HasSession(registered.DeskId), "the host to be free");
    }

    private async Task<ClientWebSocket> AttachAsync(QuickResponse registered)
    {
        var socket = Keep(new ClientWebSocket());
        socket.Options.SetRequestHeader("Authorization", "Bearer " + registered.AttachToken);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.AttachPath}"), CancellationToken.None);
        await AgentWire.SendAsync(socket, Hello(AllFeatures), CancellationToken.None);
        await Until(() => Registry.Find(registered.DeskId) is { IsConnected: true });
        return socket;
    }

    // ---- the throttle keeps its keys bounded and looks for quiet ones only now and then

    [Fact]
    public void The_throttle_does_not_scan_all_its_keys_for_every_request()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var limiter = new DeskQuickLimiter(() => now, 30, TimeSpan.FromHours(1));
        for (var count = 0; count < 5000; count++)
        {
            Assert.True(limiter.TryAcquire("id" + count));
        }

        // Far fewer looks than requests: once each time the keys doubled past a thousand.
        Assert.InRange(limiter.Prunes, 1, 3);
        Assert.Equal(5000, limiter.Keys);
        for (var count = 0; count < 500; count++)
        {
            limiter.TryAcquire("id" + count);
        }

        Assert.InRange(limiter.Prunes, 1, 3);

        // Some time on, the keys that went quiet are dropped - once, not for every request.
        now = now.AddHours(1).AddSeconds(1);
        var before = limiter.Prunes;
        for (var count = 0; count < 100; count++)
        {
            Assert.True(limiter.TryAcquire("new" + count));
        }

        Assert.Equal(before + 1, limiter.Prunes);
        Assert.Equal(100, limiter.Keys);
    }

    [Fact]
    public void The_throttle_keeps_at_most_its_number_of_keys_and_counts_a_key_it_has_until_it_went_quiet()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var limiter = new DeskQuickLimiter(() => now, 2, TimeSpan.FromMinutes(1), maxKeys: 1500);
        for (var count = 0; count < 1500; count++)
        {
            Assert.True(limiter.TryAcquire("k" + count));
        }

        // Full of keys that all still count: a new one is refused, a known one still counts as before.
        Assert.False(limiter.TryAcquire("one-more"));
        Assert.True(limiter.TryAcquire("k1"));
        Assert.False(limiter.TryAcquire("k1"));
        Assert.Equal(1500, limiter.Keys);

        // Once they went quiet, there is room again.
        now = now.AddMinutes(2);
        Assert.True(limiter.TryAcquire("one-more"));
        Assert.Equal(1, limiter.Keys);
    }
    [Fact]
    public void A_key_the_caller_vouches_for_finds_room_in_a_full_throttle_and_still_counts()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var limiter = new DeskQuickLimiter(() => now, 2, TimeSpan.FromHours(1), maxKeys: 1500);
        for (var count = 0; count < 1500; count++)
        {
            Assert.True(limiter.TryAcquire("made-up" + count));
        }

        Assert.False(limiter.TryAcquire("another-made-up"));
        Assert.True(limiter.TryAcquire("real", alwaysRoom: true));
        Assert.True(limiter.TryAcquire("real", alwaysRoom: true));
        Assert.False(limiter.TryAcquire("real", alwaysRoom: true));
    }

    [Fact]
    public async Task Made_up_ids_that_fill_the_id_throttle_do_not_lock_out_a_host_that_is_online()
    {
        var (deskId, _) = await HostAsync();
        // A stranger sends made-up ids from many addresses (ten a minute each) until the id throttle is full: its ids all still count for the hour.
        var limiter = _app.Services.GetRequiredService<DeskAnonymousLimiter>();
        for (var count = 0; count < DeskQuickLimiter.MaxKeys; count++)
        {
            Assert.True(limiter.TryAcquire("fill-" + (count / DeskAnonymousLimiter.PerMinute), (100_000_000 + count).ToString()));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await AskAsync("987654321", "10.7.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(deskId, "10.7.0.2")).StatusCode);
    }
}
