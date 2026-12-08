namespace Mat.Remote.Contracts.Desk;

// GET /app/api/desk/info (anonymous): { "api": 1, "kind": "matgate", "name": "...", "version": "...", "quickDesk": true, "features": ["screen","clipboard","audio","files","h264","viewmode","pcid"] } ("unattended" too, where the server takes devices).
// "quickDesk" says whether a host may register without more than a name; "quickDeskMode" says how (DeskApi.QuickOn/QuickInvite/QuickOff).
public sealed record DeskInfo(
    int Api,
    string Kind,
    string Name,
    string Version,
    bool QuickDesk,
    IReadOnlyList<string> Features)
{
    public string QuickDeskMode { get; init; } = DeskApi.QuickOn;
}

// POST /api/desk/quick (anonymous, 10 a minute per address): a host asks for an id.
// PcKey (step 10, feature "pcid"): the key of this PC for this server (PcKey.Compute) - the server then gives the PC the same fixed id every time (kept 90 days without use,
// see DeskRegistry) instead of a random one that is gone with the connection. There is no way to ask for a particular id: whatever else a request carries is ignored.
// 400 {"error":"bad_pckey"} when PcKey is not a key; 409 {"error":"id_in_use"} when this PC's id is connected right now (another program of the same PC, the PC's installed agent, another user
// of the same PC, or a connection that the server has not yet noticed to be dead). DeskHost then asks again without the key and gets a random id for this start (DeskHost.FixedIdBusy).
public sealed record QuickRequest(string? Name, string? Os, string? Version, string? Invite, string? PcKey = null);

// The answer. The token is shown once; "expiresIfIdle" is how long (seconds) the id lives without a connection.
// PcId: the id is this PC's fixed one (the request carried a PcKey and the server keeps it); KeptDays: how many days without use it is kept (only with PcId).
public sealed record QuickResponse(string DeskId, string AttachToken, int ExpiresIfIdle)
{
    // Left out of the JSON when false: the answer for a host without a key is exactly what it always was.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PcId { get; init; }

    public int? KeptDays { get; init; }
}

// The "error" of a refused POST /api/desk/quick besides quickdesk_off, invite_required, invite_unknown, too_many_requests, too_many_hosts and bad_request.
public static class QuickErrors
{
    public const string IdInUse = "id_in_use";
    public const string BadPcKey = "bad_pckey";
}

// What GET /app/api/desk/sessions lists: a host the user may see. Kind: "quick" or "device".
// ViewMode: the host can be asked for the mode "view" (watch only): a device always, a QuickDesk host when its program says so in its hello (an older one does not);
// the entry of an older server has none (false).
public sealed record DeskSessionEntry(string DeskId, string Name, string Os, string Kind, DateTimeOffset Since, string? Invite, bool Busy)
{
    // Left out of the JSON when false (an older server says nothing: the same).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ViewMode { get; init; }

    // Somebody is connected to it right now and in which mode ("view" / "control"); null when nobody (Busy then is false).
    public string? ActiveMode { get; init; }
}

// POST /app/api/desk/invites
public sealed record InviteRequest(string? Note);

// The answer: the code, until when it counts, and where the renamed host program comes from (GET /desk/quick/{code}/{os}, step 6).
public sealed record InviteResponse(string Code, string? Note, DateTimeOffset Expires, IReadOnlyDictionary<string, string> Downloads);

// POST /app/api/token (anonymous, the end of the app's sign-in in the browser): the app trades the one-time code it got at its own address for its token. The
// code verifier is the secret only the app knows (PKCE), the redirect address the one it gave when it asked. 400 {"error":"invalid_grant"} when the code is wrong,
// used, run out, or for another verifier or address.
public sealed record AppTokenRequest(string? Code, string? CodeVerifier, string? RedirectUri);

// The person an app signed in as.
public sealed record AppUserInfo(Guid Id, string UserName, string DisplayName);

// The answer: the device's token (shown once, "Authorization: Bearer ..." from then on), the id of the device and the person.
public sealed record AppTokenResponse(string Token, Guid DeviceId, AppUserInfo User);

// POST /app/api/desk/devices (Bearer mgd_..., a ThixDesk token): the app is about to install the agent on this computer as a service ("Unbeaufsichtigter Zugriff") and
// asks the server for the device. The server assigns it to the signed-in person - or to one of their groups (GroupId from GET /app/api/desk/groups: the group's
// members may then connect, the person who registered it keeps the right to take it away) - and gives it a fixed Desk-ID and the token the agent attaches with.
// ReplaceDeskId: the person's own device again (the app was reinstalled, the agent has to be set up anew): the token is changed, the id stays.
// InstallId: what tells this computer from another one of the same name (a hash of the system's machine id, up to 64 letters and digits; the server cleans it): GET /app/api/desk/devices
// gives it back, so that an app finds its own device again - and not that of another computer with the same name.
// 400 {"error":"bad_request"}, 403 {"error":"not_allowed"} (the person may not make a connection of this kind: one of their own, or one for a group), 404 {"error":"unknown_group"} / {"error":"unknown_device"},
// 409 {"error":"too_many_devices"}, 501 {"error":"not_supported"}.
// PcKey (step 10, feature "pcid"): the key of this PC for this server (PcKey.Compute): the device then gets this PC's fixed id (the same one QuickDesk and ThixDesk "Diesen PC freigeben" show)
// instead of a random one - for a new device, and also for ReplaceDeskId, when the PC's id is free; when another device already holds it, the device gets a random id as before.
public sealed record DeviceRequest(string? Name, string? Os, string? Version, Guid? GroupId, string? ReplaceDeskId, string? InstallId = null, string? PcKey = null);

// The answer. The agent's token is shown once (the server keeps it for the agent's attach, like a connection password). Assigned: "user", or "group" with GroupName.
public sealed record DeviceResponse(string DeskId, string AgentToken, string Name, string Assigned, string? GroupName);

// What GET /app/api/desk/devices lists: the devices this person registered (online or not). Assigned as in DeviceResponse.
public sealed record DeviceEntry(string DeskId, string Name, string Os, bool Online, string Assigned, string? GroupName, string? InstallId = null);

// What GET /app/api/desk/groups lists: the groups this person belongs to, for the choice at the registration.
public sealed record DeskGroupEntry(Guid Id, string Name);

public static class DeviceAssignment
{
    public const string User = "user";
    public const string Group = "group";
}

// The messages of the handshake between a viewer and a QuickDesk host; the server only passes them on (the host checks the
// password and asks the person at the machine). Every one is an event of the screen wire (the AgentWire frame's Data) and carries
// "session". The viewer starts, the host answers; the pictures (screen.*) begin after DeskAccepted.
public static class DeskOps
{
    // viewer -> host
    public const string Hello = "desk.hello";
    public const string Password = "desk.password";

    // The server tells the host that the viewer is gone (left before or after the answer): the question closes, the session ends.
    public const string Bye = "desk.bye";

    // viewer -> host (step 10): in the running session "view", the viewer asks for control (DeskControlRequest). The host asks the person at the machine (default: no)
    // and answers with desk.mode.
    public const string RequestControl = "desk.requestControl";

    // host -> viewer
    public const string Auth = "desk.auth";
    public const string Accepted = "desk.accepted";
    public const string Denied = "desk.denied";

    // host -> viewer (step 10): the mode of the running session changed, or a request for control was answered (DeskModeChanged). The server also sends one right after
    // desk.accepted (reason "start") with the mode the session starts in, so that a page that only sees the frames after the acceptance knows it.
    public const string Mode = "desk.mode";

    public const string Prefix = "desk.";
}

// The viewer's first message. The server adds what the host may trust and the viewer cannot claim: the name of the supporter,
// the server's name, and whether the supporter made the invitation this host started with (then no password, the question stays).
// Mode (step 10): what the viewer wants - DeskModes.View (watch only) or DeskModes.Control; absent = control (an older viewer). The host names it when it asks the person at the machine.
public sealed record DeskHello(string Session, string? Viewer = null, string? Server = null, bool InviteOwner = false, string? Picture = null, string? Quality = null, string? Mode = null);

// The host's answer: does it want a password?
// "AttemptsLeft" is set when the host asks again after a wrong password (three tries, then DeskDenied "password" and a lock of 30 seconds).
public sealed record DeskAuth(string Session, bool PasswordRequired)
{
    public int? AttemptsLeft { get; init; }
}

public sealed record DeskPassword(string Session, string Password);

// After the person at the machine said yes. Mode (step 10): the mode the session runs in - the host sets it (a host that knows modes always does); the server tells the viewer
// the one that counts (control for a host that does not say, view when it forces watching: a device the person may only watch). A viewer goes by the one it gets from the server.
public sealed record DeskAccepted(string Session, string? Mode = null);

// Reasons: "password" (wrong, too often), "declined" (the person said no), "busy" (somebody else watches), "gone" (the host left),
// "timeout" (nobody answered), "view_unsupported" (step 10: the host cannot do the mode "view" - an older program; the server says it, the viewer may connect to control).
public sealed record DeskDenied(string Session, string Reason);

public static class DeskDeniedReasons
{
    public const string Password = "password";
    public const string Declined = "declined";
    public const string Busy = "busy";
    public const string Gone = "gone";
    public const string Timeout = "timeout";
    public const string ViewUnsupported = "view_unsupported";
}

// The two modes of a session (step 10). In "view" the viewer gets picture and sound, and nothing it sends reaches the machine - no mouse, no keys, no Ctrl+Alt+Del, no clipboard,
// no file, no change of the machine's resolution. The host enforces it (DeskHost), and so does the server (DeskRelay), whatever the viewer shows.
public static class DeskModes
{
    public const string View = "view";
    public const string Control = "control";

    // Anything that is not "view" is control (an older viewer sends nothing).
    public static string Normalize(string? mode) => string.Equals(mode, View, StringComparison.Ordinal) ? View : Control;
}

// desk.requestControl: the viewer of a session in "view" asks for control.
public sealed record DeskControlRequest(string Session);

// desk.mode: the session's mode is now Mode, and why. Reasons: "start" (the mode the session starts in), "granted" (the person at the host said yes to a request, or a device granted it
// itself: control), "revoked" (the person at the host took control back: view), "declined" (the person said no: still view), "timeout" (nobody answered the request in time: still
// view), "unsupported" (the host cannot ask: still view), "notallowed" (the viewer may only watch this device: still view).
public sealed record DeskModeChanged(string Session, string Mode, string Reason);

public static class DeskModeReasons
{
    public const string Start = "start";
    public const string Granted = "granted";
    public const string Revoked = "revoked";
    public const string Declined = "declined";
    public const string Timeout = "timeout";
    public const string Unsupported = "unsupported";
    public const string NotAllowed = "notallowed";
}

// What a host allows in a session besides the picture, told to the viewer when the screen opens and whenever the person at the machine switches
// one off or on (the event DeskSessionOps.Features, from the host through the server). A viewer that never gets it (an older host) shows none of
// the switches. "Clipboard": text and pictures both ways; "Files": the viewer may send files, which land in the host's Downloads folder (and nowhere
// else); "Audio": the host's sound. MaxFileBytes and MaxFiles are the host's limits for one transfer.
public sealed record DeskSessionFeatures(string Session, bool Clipboard, bool Files, bool Audio, long MaxFileBytes, int MaxFiles);

// The events of a session beyond the handshake. Like the pictures they are screen events (the AgentWire frame's Data, with "session"), so a
// server that passes the screen on passes these on as well. The viewer's side of a file transfer reuses the clipboard's upload events:
// screen.clip.begin { id, to: "downloads", files: [{ name, size }] }, screen.clip.chunk { id, index, offset } + bytes, screen.clip.end { id }.
public static class DeskSessionOps
{
    // host -> viewer: DeskSessionFeatures.
    public const string Features = "screen.desk.features";

    // host -> viewer: a transfer arrived { id, files: [{ name, size }] } (the names as saved: the host may have renamed them), or did not
    // { id, reason, message } (see DeskFileRefusals).
    public const string FileDone = "screen.file.done";
    public const string FileFailed = "screen.file.failed";

    // "to" of screen.clip.begin: the one place a viewer can put files.
    public const string ToDownloads = "downloads";
}

public static class DeskFileRefusals
{
    // The person at the machine switched files off.
    public const string Off = "off";
    public const string TooLarge = "toolarge";
    public const string TooMany = "toomany";
    public const string Invalid = "invalid";
    public const string Failed = "failed";
}
