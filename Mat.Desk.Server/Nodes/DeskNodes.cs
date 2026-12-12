using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// A relay node as the coordinator knows it from its heartbeats (for the pages of the host program).
public sealed record DeskNodeState(string Name, string Address, string Version, DateTimeOffset LastSeen, bool Healthy, int Sessions);

// The coordinator's side of the relay nodes (step 13, docs/thixdesk-plan.md): which nodes are alive (their heartbeats, POST NodeHeartbeatPath with one of DeskServerOptions.NodeKeys),
// which one gets the next session (healthy, the fewest sessions), and the sessions it handed out and holds the host for - on a node or on the coordinator itself ("/r/{session}"
// over the host's attach socket) - until they end (the node's report, the coordinator's own relay) or their tickets ran out unused. Everything a node does is told here, so the
// coordinator sees every connection: the running sessions of the pages, the journal, "Beenden".
public sealed partial class DeskNodes(DeskRegistry registry, IDeskAudit audit, DeskTickets tickets, DeskServerOptions options, ILogger<DeskNodes> logger)
{
    // How long the end of a session is remembered after the host was given back, so that a node's report that comes after its heartbeat still goes into the journal.
    private static readonly TimeSpan ReleasedMemory = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Released> _released = new(StringComparer.Ordinal);

    public enum KeyCheck
    {
        Ok,

        // The server has no node keys: the ways of the nodes do not exist (404).
        NoNodes,

        // 401.
        Wrong,

        // 403: the key is right, but it is another node's (a node speaks for itself only).
        Forbidden,

        // 400: what the node sent is not a heartbeat or a report.
        BadRequest,
    }

    // Whether this server hands out sessions to nodes at all.
    public bool Enabled => options.NodeKeys.Count > 0;

    // The nodes this server knows: "name=key" (DeskServerOptions.NodeKeys). An entry without a name, or with a name that is not one, counts for nothing.
    private IEnumerable<(string Name, string Key)> NodeKeys() =>
        options.NodeKeys
            .Select(entry => (entry ?? "").Split('=', 2))
            .Where(parts => parts.Length == 2 && NodeName().IsMatch(parts[0].Trim()) && parts[0].Trim() != DeskTickets.CoordinatorNode && parts[1].Trim().Length > 0)
            .Select(parts => (parts[0].Trim(), parts[1].Trim()));

    // At least one node is healthy (feature "relay").
    public bool AnyHealthy
    {
        get
        {
            var now = options.Clock();
            lock (_gate)
            {
                return _nodes.Values.Any(node => IsHealthy(node, now));
            }
        }
    }

    public IReadOnlyList<DeskNodeState> Nodes()
    {
        var now = options.Clock();
        lock (_gate)
        {
            return [.. _nodes.Values.OrderBy(node => node.Name, StringComparer.Ordinal).Select(node => new DeskNodeState(node.Name, node.Address, node.Version, node.LastSeen, IsHealthy(node, now), Load(node)))];
        }
    }

    // ---- the heartbeat and the report of a node

    public KeyCheck Heartbeat(string? authorization, NodeHeartbeat? beat, out NodeHeartbeatAnswer? answer)
    {
        answer = null;
        var check = CheckKey(authorization, out var keyName);
        if (check != KeyCheck.Ok)
        {
            return check;
        }

        if (beat is null || !NodeName().IsMatch(beat.Name ?? "") || beat.Name == DeskTickets.CoordinatorNode || !IsSocketAddress(beat.Address) || (beat.Sessions?.Count ?? 0) > 10_000)
        {
            return KeyCheck.BadRequest;
        }

        // A node speaks for itself only: its key names it.
        if (beat.Name != keyName)
        {
            return KeyCheck.Forbidden;
        }

        var now = options.Clock();
        var gone = new List<string>();
        var close = new List<string>();
        lock (_gate)
        {
            if (!_nodes.TryGetValue(beat.Name!, out var node))
            {
                node = new Node(beat.Name!);
                _nodes[node.Name] = node;
                logger.LogInformation("Desk relay node {Name} at {Address} ({Version}) reported for the first time.", beat.Name, beat.Address, beat.Version);
            }

            node.Address = beat.Address.TrimEnd('/');
            node.Version = (beat.Version ?? "").Length > 40 ? beat.Version![..40] : beat.Version ?? "";
            node.LastSeen = now;
            var listed = (beat.Sessions ?? []).Where(session => session is not null).GroupBy(session => session.Session, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            node.Sessions = listed.Count;
            foreach (var reservation in _reservations.Values.Where(reservation => reservation.Node == node.Name))
            {
                if (listed.TryGetValue(reservation.Session, out var running))
                {
                    reservation.Seen = true;
                    reservation.Used |= running.State == "open";
                    var active = reservation.Active;
                    registry.UpdateSession(() =>
                    {
                        active.Until = running.Until;
                        if (running.Mode is { } mode && DeskModes.Normalize(mode) is var normalized && active.Mode != normalized)
                        {
                            active.StartMode ??= normalized;
                            active.ControlGranted |= normalized == DeskModes.Control && active.StartMode == DeskModes.View;
                            active.Mode = normalized;
                        }
                    });
                }
                else if (reservation.Seen)
                {
                    // It ran and is gone (its report may come after this).
                    gone.Add(reservation.Session);
                }
            }

            close.AddRange(node.PendingClose);
            node.PendingClose.Clear();
        }

        foreach (var session in gone)
        {
            Release(session);
        }

        answer = new NodeHeartbeatAnswer(close, tickets.PublicKey);
        return KeyCheck.Ok;
    }

    public KeyCheck Report(string? authorization, NodeSessionReport? report)
    {
        var check = CheckKey(authorization, out var keyName);
        if (check != KeyCheck.Ok)
        {
            return check;
        }

        if (report is null || report.Session is null || report.Name is null)
        {
            return KeyCheck.BadRequest;
        }

        if (report.Name != keyName)
        {
            return KeyCheck.Forbidden;
        }

        string deskId;
        string hostName;
        string? address;
        lock (_gate)
        {
            // Only a session the coordinator handed to this very node goes into the journal: a node cannot write lines about others (its key names it).
            if (_reservations.TryGetValue(report.Session, out var reservation) && reservation.Node == report.Name)
            {
                (deskId, hostName, address) = (reservation.DeskId, reservation.HostName, reservation.Address);
            }
            else if (_released.TryGetValue(report.Session, out var released) && released.Node == report.Name && !released.Journaled)
            {
                (deskId, hostName, address) = (released.DeskId, released.HostName, released.Address);
                released.Journaled = true;
            }
            else
            {
                return KeyCheck.Ok;
            }
        }

        var entry = new DeskLogEntry
        {
            Started = report.Started,
            Ended = report.Ended,
            UserId = Guid.Empty,
            UserName = report.Anonymous ? DeskApi.AnonymousViewer : "",
            DeskId = deskId,
            HostName = hostName,
            HostKind = "quick",
            Outcome = report.Outcome is "accepted" or "declined" or "password" or "busy" or "timeout" or "gone" or "view_unsupported" ? report.Outcome : "none",
            Mode = report.Mode is { Length: > 0 } ? DeskModes.Normalize(report.Mode) : null,
            Anonymous = report.Anonymous,
            Address = address is { Length: > 0 } ? address : null,
            EndReason = Word(report.Reason) ?? "closed",
            Node = report.Name,
        };
        audit.Record(entry);
        logger.LogInformation("Desk session on node {Node}: {DeskId} ({Host}) from {Started:u} to {Ended:u}: {Outcome}, ended: {Reason}, {Bytes} bytes.",
            report.Name, deskId, hostName, report.Started, report.Ended, entry.Outcome, entry.EndReason, report.Bytes);
        Release(report.Session, journaled: true);
        return KeyCheck.Ok;
    }

    // ---- the sessions the coordinator hands out

    // The node for the next session: healthy, the fewest sessions (those it reported and those handed to it since); null when there is none (the coordinator serves it itself).
    internal (string Name, string Address)? Choose()
    {
        var now = options.Clock();
        lock (_gate)
        {
            return _nodes.Values.Where(node => IsHealthy(node, now)).OrderBy(Load).ThenBy(node => node.Name, StringComparer.Ordinal).Select(node => ((string, string)?)(node.Name, node.Address)).FirstOrDefault();
        }
    }

    // A session that was just handed out: the host is held for it (active: the registry's entry).
    internal Reservation Hold(string session, string deskId, string hostName, string? node, DateTimeOffset expires, DeskActiveSession active, QuickHost host, string address)
    {
        var reservation = new Reservation(session, deskId, hostName, node, expires, active, host, address);
        lock (_gate)
        {
            _reservations[session] = reservation;
        }

        return reservation;
    }

    // The viewer of a session the coordinator serves itself came with its ticket: it is used now (once).
    internal Reservation? Use(string session)
    {
        lock (_gate)
        {
            if (!_reservations.TryGetValue(session, out var reservation) || reservation.Node is not null || reservation.Used)
            {
                return null;
            }

            reservation.Used = true;
            return reservation;
        }
    }

    // An administrator ends a session ("Beenden"): one on the coordinator at once; one on a node with the node's next heartbeat answer (at most a heartbeat interval,
    // DeskApi.NodeHeartbeatInterval): the node ends it with "admin" for the viewer and in its report, and closes the host's leg itself. The host is not told over its attach
    // socket - it would end the session first, as "closed". False for a session that is not one of these.
    public bool Close(string session)
    {
        Reservation? reservation;
        var known = false;
        lock (_gate)
        {
            if (!_reservations.TryGetValue(session, out reservation))
            {
                return false;
            }

            if (reservation.Node is { } name && _nodes.TryGetValue(name, out var node))
            {
                node.PendingClose.Add(session);
                known = true;
            }
        }

        if (reservation.Node is null)
        {
            // A running relay gives the host back at its end; anything else (the ticket not used yet, or used by a socket that never got its relay) is given back here.
            if (!reservation.Serving)
            {
                Release(session);
            }

            reservation.Stop.Request(ScreenEnded.Admin);
            return true;
        }

        if (!known)
        {
            // A node the coordinator does not know (any more) cannot be told: the host is free.
            Release(session);
        }

        return true;
    }

    // The host could not reach the node (desk.relayFailed): the node is told to let the viewer go, and the host is free again.
    internal void RelayFailed(string session, string reason)
    {
        lock (_gate)
        {
            if (_reservations.TryGetValue(session, out var reservation) && reservation.Node is { } name && _nodes.TryGetValue(name, out var node))
            {
                node.PendingClose.Add(session);
            }
        }

        logger.LogWarning("A desk host could not open session {Session} at its relay node: {Reason}.", session, reason);
        Release(session);
    }

    // The session ended (or never opened): the host is free for the next viewer.
    internal void Release(string session, bool journaled = false)
    {
        Reservation? reservation;
        lock (_gate)
        {
            if (!_reservations.Remove(session, out reservation))
            {
                return;
            }

            _released[session] = new Released(reservation.Node, reservation.DeskId, reservation.HostName, reservation.Address, options.Clock()) { Journaled = journaled };
        }

        registry.EndSession(reservation.DeskId, reservation.Active);
        if (reservation.Listener is { } listener)
        {
            reservation.Host.StopListeningAttach(session, listener);
        }
    }

    // What has run out: held sessions whose tickets were never used (on a node: not listed by its heartbeat in time), sessions on the coordinator whose ticket was used by a socket
    // that never got its relay, sessions on a node that stopped reporting, old ends.
    public void Sweep()
    {
        var now = options.Clock();
        List<string> due;
        lock (_gate)
        {
            due = [.. _reservations.Values.Where(reservation =>
                (!reservation.Seen && !reservation.Used && now > reservation.Expires + (reservation.Node is null ? TimeSpan.Zero : options.NodeReportGrace))
                || (reservation.Node is null && reservation.Used && !reservation.Serving && now > reservation.Expires)
                || (reservation.Node is { } name && !(_nodes.TryGetValue(name, out var node) && IsHealthy(node, now))))
                .Select(reservation => reservation.Session)];
            foreach (var old in _released.Where(pair => now - pair.Value.At > ReleasedMemory).Select(pair => pair.Key).ToList())
            {
                _released.Remove(old);
            }
        }

        foreach (var session in due)
        {
            Release(session);
        }
    }

    // The bearer must be one of the node keys; name: the node it belongs to.
    private KeyCheck CheckKey(string? authorization, out string name)
    {
        name = "";
        if (!Enabled)
        {
            return KeyCheck.NoNodes;
        }

        const string scheme = "Bearer ";
        var given = authorization is not null && authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? authorization[scheme.Length..].Trim() : "";
        if (given.Length == 0)
        {
            return KeyCheck.Wrong;
        }

        // Compared as hashes in fixed time: neither the length nor the first wrong character shows.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(given));
        string? match = null;
        foreach (var (node, key) in NodeKeys())
        {
            if (CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(Encoding.UTF8.GetBytes(key))))
            {
                match ??= node;
            }
        }

        name = match ?? "";
        return match is null ? KeyCheck.Wrong : KeyCheck.Ok;
    }

    private bool IsHealthy(Node node, DateTimeOffset now) => now - node.LastSeen < options.NodeHealthyFor;

    private int Load(Node node) => node.Sessions + _reservations.Values.Count(reservation => reservation.Node == node.Name && !reservation.Seen);

    private static bool IsSocketAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "wss" or "ws" && uri.Query.Length == 0 && address!.Length <= 200;

    // A word of the node's report (a reason): letters, digits and "_" only, 32 at most.
    private static string? Word(string? text) =>
        text is { Length: > 0 and <= 32 } && text.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') ? text : null;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]{0,62}$")]
    private static partial Regex NodeName();

    private sealed class Node(string name)
    {
        public string Name { get; } = name;

        public string Address { get; set; } = "";

        public string Version { get; set; } = "";

        public DateTimeOffset LastSeen { get; set; }

        public int Sessions { get; set; }

        public HashSet<string> PendingClose { get; } = new(StringComparer.Ordinal);
    }

    // A session the coordinator handed out and holds the host for. Node: where it runs (null: the coordinator itself). Seen: a heartbeat of its node listed it; Used: its viewer's
    // ticket was taken (on the coordinator) or its two sockets are paired (on a node).
    internal sealed class Reservation(string session, string deskId, string hostName, string? node, DateTimeOffset expires, DeskActiveSession active, QuickHost host, string address)
    {
        public string Session { get; } = session;

        public string DeskId { get; } = deskId;

        public string HostName { get; } = hostName;

        public string? Node { get; } = node;

        public DateTimeOffset Expires { get; } = expires;

        public DeskActiveSession Active { get; } = active;

        // The host it is held for (its attach socket - whichever it has now - hears desk.relayFailed).
        public QuickHost Host { get; } = host;

        public string Address { get; } = address;

        public DeskSessionStop Stop { get; } = new();

        public bool Seen { get; set; }

        public bool Used { get; set; }

        // On the coordinator: its relay runs (DeskAnonymous.ServeViewerAsync) and gives the host back at its end.
        public volatile bool Serving;

        // What hears the host's desk.relayFailed for this session on its attach socket.
        public IAgentScreenListener? Listener { get; set; }
    }

    private sealed class Released(string? node, string deskId, string hostName, string address, DateTimeOffset at)
    {
        public string? Node { get; } = node;

        public string DeskId { get; } = deskId;

        public string HostName { get; } = hostName;

        public string Address { get; } = address;

        public DateTimeOffset At { get; } = at;

        public bool Journaled { get; set; }
    }
}

// Looks through the held sessions now and then (DeskNodes.Sweep): a host whose anonymous viewer never came is free again without anybody asking.
public sealed class DeskNodeSweep(DeskNodes nodes, DeskServerOptions options, ILogger<DeskNodeSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    nodes.Sweep();
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "The held desk sessions could not be looked through.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

// What the coordinator hears on a host's attach socket about a session it handed to a node: only desk.relayFailed (everything else of that session runs on the node).
internal sealed class RelayOrderListener(DeskNodes nodes, string session) : IAgentScreenListener
{
    public Task OnFrameAsync(AgentFrame frame)
    {
        if (frame.Op == DeskOps.RelayFailed)
        {
            var reason = frame.Data?["reason"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "failed";
            nodes.RelayFailed(session, reason.Length > 64 ? reason[..64] : reason);
        }

        return Task.CompletedTask;
    }

    // The attach socket went away: a session that runs on the node goes on there (the node reports its end).
    public Task OnClosedAsync() => Task.CompletedTask;
}

internal static class DeskJson
{
    public static JsonObject ToData<T>(T message) => JsonSerializer.SerializeToNode(message, DeskApi.Json)!.AsObject();
}
