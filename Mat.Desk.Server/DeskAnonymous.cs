using System.Net.WebSockets;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// Anonymous viewers (step 13, docs/thixdesk-plan.md): "wie bei TeamViewer die Software auch anonym nutzen" - a viewer without an account reaches a QuickDesk host (QuickDesk, "Diesen PC
// freigeben") with the Desk-ID and the session password, at most DeskApi.AnonymousLimit per connection, and the host shows "ANONYME VERBINDUNG". Never a device of the unattended
// access, always the password (no invitation counts) and always the question at the PC; the host must be a program that knows all this (host feature "anonymous").
//
// POST /api/desk/anonymous hands out the session: its id, its socket (a healthy relay node's "/r/{session}", or the coordinator's own) and the viewer's ticket. The host is held for it
// from then on (one viewer at a time), and a host that can is told to open the session's screen leg at the node (desk.relay with its own ticket).
public sealed class DeskAnonymous(
    DeskRegistry registry,
    DeskSettingsStore settings,
    DeskAnonymousLimiter limiter,
    DeskNodes nodes,
    DeskTickets tickets,
    DeskRelay relay,
    DeskServerOptions options,
    ILogger<DeskAnonymous> logger)
{
    private readonly Lazy<DeskTicketGate> _gate = new(() => new DeskTicketGate(DeskTickets.CoordinatorNode, () => tickets.Signer.PublicKeyBytes, options.Clock));

    public enum Outcome
    {
        Ok,
        TooMany,
        Off,
        UnknownId,
        NotAnonymous,
        HostTooOld,
        Busy,
    }

    public sealed record Result(Outcome Outcome, AnonymousResponse? Response = null);

    // Whether anonymous viewers are let in at all (feature "anonymous"): the administrator's setting, and QuickDesk is not off.
    public bool Allowed
    {
        get
        {
            var current = settings.Current;
            return current.AnonymousConnections && current.QuickDesk != DeskApi.QuickOff;
        }
    }

    // POST /api/desk/anonymous. In this order: the throttle (every try counts), the setting, the id (a connected QuickDesk host; a device is refused as such, anything else is unknown),
    // the host's program, the host being free. Nothing of it is journaled (a stranger could fill the journal); the session itself is.
    // publicAddress: this server's address as the viewer reaches it (the coordinator's own "/r/{session}" is under it).
    public async Task<Result> RequestAsync(AnonymousRequest? request, string address, Uri publicAddress)
    {
        var id = DeskApi.ParseId(request?.DeskId);
        // The id of a host that is online always finds room in the id throttle (made-up ids can fill it, but must not lock out the real ones); it counts all the same.
        if (!limiter.TryAcquire(DeskRegistry.AddressGroup(address), id, online: known => registry.Find(known) is { IsConnected: true }))
        {
            return new Result(Outcome.TooMany);
        }

        if (!Allowed)
        {
            return new Result(Outcome.Off);
        }

        if (id is null)
        {
            return new Result(Outcome.UnknownId);
        }

        if (registry.Find(id) is not { IsConnected: true, Link: { } link } host)
        {
            return new Result(registry.DeviceOf(id) is null ? Outcome.UnknownId : Outcome.NotAnonymous);
        }

        if (!link.Hello.DeskFeatures.Contains(DeskApi.HostFeatureAnonymous))
        {
            return new Result(Outcome.HostTooOld);
        }

        if (registry.HasSession(id))
        {
            return new Result(Outcome.Busy);
        }

        var now = options.Clock();
        var session = "a" + Guid.NewGuid().ToString("N");
        var mode = DeskModes.Normalize(request!.Mode);
        var limit = Math.Max(1, (int)Math.Ceiling(options.AnonymousLimit.TotalSeconds));
        var expires = now + options.TicketLifetime;
        // A host that cannot open a leg at a node gets its session over its attach socket, as before - from the coordinator, whatever nodes there are.
        var node = link.Hello.DeskFeatures.Contains(DeskApi.HostFeatureRelay) ? nodes.Choose() : null;
        var ticket = new DeskTicket
        {
            Id = "",
            Session = session,
            Role = DeskTicketRoles.Viewer,
            DeskId = id,
            Node = node?.Name ?? DeskTickets.CoordinatorNode,
            Expires = expires,
            HostKind = "quick",
            HostViewMode = host.SupportsViewMode,
            Viewer = DeskApi.AnonymousViewer,
            Server = ServerName(),
            Anonymous = true,
            Limit = limit,
            Mode = mode,
        };
        // The tickets can be read by whoever holds them (signed, not encrypted): the viewer's carries the viewer's address (for the node's report) but not the PC's name - an anonymous
        // viewer learns nothing of the PC before its password - and the host's the PC's name but not the viewer's address. The coordinator keeps both for its journal.
        var viewerTicket = tickets.Issue(ticket with { Address = address });
        var hostTicket = node is null ? null : tickets.Issue(ticket with { Role = DeskTicketRoles.Host, HostName = host.Name });
        var active = registry.BeginSession(id, host.Name, DeskApi.AnonymousViewer, Guid.Empty, session, anonymous: true, node: node?.Name);
        if (active is null)
        {
            return new Result(Outcome.Busy);
        }

        var socketAddress = node is { } chosen ? chosen.Address.TrimEnd('/') + DeskApi.RelayPath(session) : SocketBase(publicAddress) + DeskApi.RelayPath(session);
        var reservation = nodes.Hold(session, id, host.Name, node?.Name, expires, active, host, address);
        if (node is not null)
        {
            // desk.relayFailed is heard on whatever attach socket the host has when it comes (it may have reconnected while it tried the node).
            reservation.Listener = new RelayOrderListener(nodes, session);
            host.ListenAttach(session, reservation.Listener);
            try
            {
                await link.SendEventAsync(DeskOps.Relay, DeskJson.ToData(new DeskRelayOrder(session, socketAddress, hostTicket!, expires)));
            }
            catch (InvalidOperationException)
            {
                // The host went away just now.
                nodes.Release(session);
                return new Result(Outcome.UnknownId);
            }
        }

        logger.LogInformation("Anonymous desk session {Session} for {DeskId} ({Host}) from {Address} handed out {Where}.", session, id, host.Name, address, node is null ? "on this server" : "on node " + node.Value.Name);
        return new Result(Outcome.Ok, new AnonymousResponse(session, socketAddress, viewerTicket, expires, limit));
    }

    // GET /r/{session} on the coordinator (no healthy node, or a host without "relay"): the anonymous viewer comes with its ticket; the session runs over the host's attach socket with
    // the coordinator's own relay. Null: the ticket does not count (or not for a session handed out here) - the caller refuses it without saying why.
    internal DeskNodes.Reservation? TakeViewer(string session, string? ticketText, out DeskTicket? ticket)
    {
        ticket = _gate.Value.Take(ticketText, session, DeskTicketRoles.Viewer);
        return ticket is null ? null : nodes.Use(session);
    }

    // The socket of a taken ticket is done (or never became one): the host is free again unless its relay still runs (that gives it back at its end).
    internal void Abandon(DeskNodes.Reservation reservation)
    {
        if (!reservation.Serving)
        {
            nodes.Release(reservation.Session);
        }
    }

    internal async Task ServeViewerAsync(WebSocket socket, DeskNodes.Reservation reservation, DeskScreenRequest request, CancellationToken cancellationToken)
    {
        if (registry.Find(reservation.DeskId) is not { IsConnected: true, Link: { } link } host)
        {
            // The host went away between the ticket and the socket.
            nodes.Release(reservation.Session);
            await DeskSockets.DenyAsync(socket, reservation.Session, DeskDeniedReasons.Gone);
            return;
        }

        var target = new DeskTarget(host.DeskId, host.Name, "quick", link, host.InviteOwnerId, WatchOnly: false, SupportsViewMode: host.SupportsViewMode);
        var viewer = new DeskViewer(Guid.Empty, DeskApi.AnonymousViewer, DeskApi.AnonymousViewer, reservation.Address);
        reservation.Serving = true;
        try
        {
            await relay.ServeViewerAsync(socket, viewer, target, request, new DeskSessionTerms
            {
                Anonymous = true,
                Limit = options.AnonymousLimit,
                Reservation = reservation.Active,
                Stop = reservation.Stop,
                Clock = options.Clock,
                Finished = _ => nodes.Release(reservation.Session),
            }, cancellationToken);
        }
        finally
        {
            // The relay's end gave the host back (Finished); should it not have come so far, nothing holds it either.
            reservation.Serving = false;
            nodes.Release(reservation.Session);
        }
    }

    // The coordinator's own socket address: https -> wss, http -> ws (the path base stays).
    internal static string SocketBase(Uri publicAddress)
    {
        var builder = new UriBuilder(publicAddress) { Scheme = publicAddress.Scheme == Uri.UriSchemeHttps ? "wss" : "ws", Query = "", Fragment = "" };
        if (builder.Uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri.ToString().TrimEnd('/');
    }

    private string ServerName() => settings.Current.DisplayName is { Length: > 0 } name ? name : options.DefaultName;
}

// Small things said on a viewer's socket outside a running relay.
internal static class DeskSockets
{
    public static async Task DenyAsync(WebSocket socket, string session, string reason)
    {
        try
        {
            await AgentWire.SendAsync(socket, new AgentFrame { Kind = "evt", Op = DeskOps.Denied, Data = DeskJson.ToData(new DeskDenied(session, reason)) }, CancellationToken.None);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }
}
