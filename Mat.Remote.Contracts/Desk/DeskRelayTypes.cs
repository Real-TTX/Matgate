using System.Buffers.Text;
using System.Text.Json;

namespace Mat.Remote.Contracts.Desk;

// Step 13 (docs/thixdesk-plan.md): anonymous viewers (at most DeskApi.AnonymousLimit per connection) and relay nodes ("Forward").
//
// The coordinator (the server an app knows: desk.matcloud.info) keeps everything with an account - ids, invitations, rights, the log - and decides where a session's
// screen runs. A relay node only serves "/r/{session}": it checks the two tickets the coordinator signed (host and viewer), pairs the two sockets and runs the session
// exactly as the coordinator's own relay does (the handshake, the filters of the mode, the limit) with what the tickets say instead of a database. It reports its
// health and every session to the coordinator, which therefore sees all connections. While no node is healthy the coordinator serves "/r/{session}" itself over the
// host's attach socket - the same address shape, the same tickets.

// POST /api/desk/anonymous (no token, rate-limited): { "deskId": "908764520", "mode": "control" | "view" }.
public sealed record AnonymousRequest(string? DeskId, string? Mode = null);

// The answer: the session, the full address of its socket (Relay: "wss://server1.desk.matcloud.info/r/<session>", or the coordinator's own "/r/<session>"), the viewer's ticket
// (used once, until Expires), and Limit = how many seconds the session may run after desk.accepted.
public sealed record AnonymousResponse(string Session, string Relay, string Ticket, DateTimeOffset Expires, int Limit);

public static class AnonymousErrors
{
    // 404: no host with this id is online.
    public const string UnknownId = "unknown_id";

    // 403: the administrator does not allow anonymous connections (or QuickDesk is off).
    public const string Off = "anonymous_off";

    // 403: the id is a device of the unattended access (it needs an account with a right).
    public const string NotAnonymous = "not_anonymous";

    // 403: the host program is too old to show "ANONYME VERBINDUNG" and to end the session after the limit.
    public const string HostTooOld = "host_too_old";

    // 409: somebody else is connected to this host.
    public const string Busy = "busy";

    // 429: too many tries (per address and per id).
    public const string TooMany = "too_many_requests";
}

// desk.relay (server -> host): open the screen leg of Session at Relay (a full "wss://.../r/<session>" address) with Ticket ("Authorization: Bearer"). The host connects
// there as it does to /api/desk/attach (its agent hello first) and serves that one session on it; everything else stays on the attach socket.
public sealed record DeskRelayOrder(string Session, string Relay, string Ticket, DateTimeOffset Expires);

// desk.relayFailed (host -> server): the node could not be reached or refused the ticket.
public sealed record DeskRelayFailed(string Session, string Reason);

// What a ticket says. The coordinator signs it (Ed25519; only it has the private key, a node knows the public one); a node takes each ticket once (Id) and only before Expires.
// Role: "host" or "viewer"; both tickets of a session carry the same fields, so that the node can run the session from either one.
public sealed record DeskTicket
{
    public int V { get; init; } = 1;

    public required string Id { get; init; }

    public required string Session { get; init; }

    public required string Role { get; init; }

    public required string DeskId { get; init; }

    // The node the ticket is for (its name); a ticket for another node is refused.
    public required string Node { get; init; }

    public required DateTimeOffset Expires { get; init; }

    // The host's shown name (in the host's ticket only: an anonymous viewer learns nothing of the PC before its password) and kind ("quick"), whether it knows the mode "view"
    // (DeskApi.HostFeatureViewMode).
    public string HostName { get; init; } = "";

    public string HostKind { get; init; } = "quick";

    public bool HostViewMode { get; init; }

    // What the node puts into desk.hello for the host - from the coordinator, never from the viewer.
    public string Viewer { get; init; } = DeskApi.AnonymousViewer;

    public string Server { get; init; } = "";

    public bool Anonymous { get; init; }

    // Seconds the session may run after desk.accepted (0 = no limit).
    public int Limit { get; init; }

    public string Mode { get; init; } = DeskModes.Control;

    // The viewer's address as the coordinator saw it (for the node's report and log) - in the viewer's ticket only: the host's ticket goes to the PC.
    public string Address { get; init; } = "";
}

public static class DeskTicketRoles
{
    public const string Host = "host";
    public const string Viewer = "viewer";
}

// The text form of a ticket: base64url(payload JSON) + "." + base64url(signature). Signing and checking are the server's (Mat.Desk.Server: Ed25519); this only packs and unpacks.
public static class DeskTicketText
{
    // A ticket is never longer than this (a node refuses longer ones before parsing).
    public const int MaxLength = 4096;

    public static byte[] Payload(DeskTicket ticket) => JsonSerializer.SerializeToUtf8Bytes(ticket, DeskApi.Json);

    public static string Join(byte[] payload, byte[] signature) => Base64Url.EncodeToString(payload) + "." + Base64Url.EncodeToString(signature);

    // Splits the text; false when it is not "<payload>.<signature>" in base64url. The payload is NOT checked here.
    public static bool TrySplit(string? text, out byte[] payload, out byte[] signature)
    {
        payload = [];
        signature = [];
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        var dot = text.IndexOf('.');
        if (dot <= 0 || dot != text.LastIndexOf('.') || dot == text.Length - 1)
        {
            return false;
        }

        try
        {
            payload = Base64Url.DecodeFromChars(text.AsSpan(0, dot));
            signature = Base64Url.DecodeFromChars(text.AsSpan(dot + 1));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // The payload as a ticket, or null when it is not one.
    public static DeskTicket? Read(byte[] payload)
    {
        try
        {
            return JsonSerializer.Deserialize<DeskTicket>(payload, DeskApi.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// What a node tells the coordinator every DeskApi.NodeHeartbeatInterval: its name, the address of its sockets ("wss://server1.desk.matcloud.info"), its version and the sessions it runs.
public sealed record NodeHeartbeat(string Name, string Address, string Version, IReadOnlyList<NodeSession> Sessions);

// A session on a node: who (DeskId, the host's name), since when, until when (a limited session), anonymous, the bytes passed (both ways), its state ("waiting" for the
// second socket, "open"). Mode: the mode it runs in once the host said yes (DeskModes), null before that - for the coordinator's list of running sessions.
public sealed record NodeSession(string Session, string DeskId, string HostName, DateTimeOffset Started, DateTimeOffset? Until, bool Anonymous, long Bytes, string State)
{
    public string? Mode { get; init; }
}

// The coordinator's answer: the sessions the node is to end now (an administrator pressed "Beenden"), and the public key the tickets are signed with (base64url, raw 32 bytes) -
// a node that was started without one takes it from here (the node key is the trust).
public sealed record NodeHeartbeatAnswer(IReadOnlyList<string> Close, string PublicKey);

// The end of a session on a node (POST NodeReportPath): why ("closed", "time_limit", "gone", "ticket", "declined", "admin", ...), the bytes, and how the person answered
// (Outcome: accepted / declined / password / timeout / none - the words of DeskLogEntry).
public sealed record NodeSessionReport(string Name, string Session, string DeskId, DateTimeOffset Started, DateTimeOffset Ended, string Reason, string Outcome, long Bytes, bool Anonymous, string Mode, string Address);

// How a screen session ends (the "reason" of screen.ended, which the host or the server sends to the viewer).
public static class ScreenEnded
{
    public const string Op = "screen.ended";

    // An anonymous session ran DeskApi.AnonymousLimit: connect again (password and question again).
    public const string TimeLimit = "time_limit";

    // An administrator ended it on the server.
    public const string Admin = "admin";
}
