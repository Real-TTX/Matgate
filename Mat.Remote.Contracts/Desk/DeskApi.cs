using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mat.Remote.Contracts.Desk;

// The Desk-API v1: what a server must offer to be a desk server (Matgate, MatDesk), and what ThixDesk, QuickDesk and
// the browser speak to it. The paths, the names and the tokens' prefixes are fixed here; the shapes are the records of this folder.
public static class DeskApi
{
    // GET /app/api/desk/info says it: an app refuses a server that says less than this.
    public const int Version = 1;

    // What the server is: only these two exist (docs/thixdesk-plan.md).
    public const string KindMatgate = "matgate";
    public const string KindMatDesk = "matdesk";

    public const string InfoPath = "/app/api/desk/info";
    public const string QuickPath = "/api/desk/quick";
    public const string AttachPath = "/api/desk/attach";
    public const string SessionsPath = "/app/api/desk/sessions";
    public const string InvitesPath = "/app/api/desk/invites";
    public const string DevicesPath = "/app/api/desk/devices";
    public const string GroupsPath = "/app/api/desk/groups";

    // Step 11 B: the installer of "Dauerhafter Zugriff aus QuickDesk" trades the one-time permit for the device (anonymous, the permit is the key); "undo" takes the device back when the
    // installation failed after that (the permit and the agent's token together are the key).
    public const string PermitPath = "/api/desk/permit";
    public const string PermitUndoPath = "/api/desk/permit/undo";
    public const string TokenPath = "/app/api/token";
    public const string LogoutPath = "/app/api/logout";

    // The viewer's screen: "/app/api/desk/{deskId}/screen".
    public static string ScreenPath(string deskId) => $"/app/api/desk/{deskId}/screen";

    // One of the person's own installed devices: "/app/api/desk/devices/{deskId}" (DELETE takes it away).
    public static string DevicePath(string deskId) => $"/app/api/desk/devices/{deskId}";

    // A QuickDesk host's key to /api/desk/attach (the host got it from POST /api/desk/quick). A viewer's token is "mgd_" (the app
    // sign-in), an installed agent's is its own.
    public const string QuickTokenPrefix = "mdq_";

    // The viewer's side of a screen asks for one of these pictures (query "picture"). H.264 is the video the browser decodes too: Annex B, one
    // "screen.video" event per picture with the stream in the payload (seq, key, width, height). A host that cannot make the picture asked for
    // (no H.264 encoder) sends tiles and says so in the "picture" of its screen.monitor event, which is what a viewer goes by; a viewer whose
    // decoder fails while the session runs asks for tiles again (screen.config { picture: "tiles" }).
    public const string PictureTiles = "tiles";
    public const string PictureH264 = "h264";

    // What a server can carry (DeskInfo.Features): the screen, the clipboard (text and pictures, both ways), the host's sound, and files that a
    // viewer sends to the host's Downloads folder. The server only passes these on (the screen wire of the session); whether a host takes them is
    // the host's (DeskSessionFeatures, told to the viewer when the session opens), and a viewer shows the switches only when both agree.
    public const string FeatureScreen = "screen";
    public const string FeatureClipboard = "clipboard";
    public const string FeatureAudio = "audio";
    public const string FeatureFiles = "files";

    // The server carries the picture "h264". A viewer asks for it only when this is listed (an older server does not list it and gets tiles).
    public const string FeatureH264 = "h264";

    // "unattended": the server also takes devices that an app installs the agent on (POST /app/api/desk/devices) - added to Features by the
    // service only when its directory supports devices; an app offers "Unbeaufsichtigter Zugriff" only for such a server.
    public const string FeatureUnattended = "unattended";

    // "viewmode" (docs/thixdesk-plan.md, step 10): a viewer connects to "view" (watch only) or "control" (the default); the server drops a watching viewer's
    // input, a viewer in the running session may ask for control (desk.requestControl) and the host may take it back. A viewer offers the choice only when this is
    // listed, and asks a host for "view" only when that host can do it (DeskSessionEntry.ViewMode, or the answer "view_unsupported").
    public const string FeatureViewMode = "viewmode";

    // "pcid" (step 10): a host that sends its PcKey with POST /api/desk/quick gets one fixed Desk-ID per PC from the server (kept 90 days without use).
    public const string FeaturePcId = "pcid";

    // "quickdesk-unattended" (step 11 B): a viewer in a running QuickDesk session may offer "Dauerhaften Zugriff" (desk.offerPermanent); listed only where the server takes devices
    // (feature "unattended") and the administrator has not switched it off (DeskSettings.QuickDeskUnattended). A viewer shows the button only when this is listed.
    public const string FeatureQuickDeskUnattended = "quickdesk-unattended";

    public static readonly IReadOnlyList<string> Features = [FeatureScreen, FeatureClipboard, FeatureAudio, FeatureFiles, FeatureH264, FeatureViewMode, FeaturePcId];

    // What an agent that is a desk host says about itself in its hello (the key "deskFeatures"): "viewmode" = it knows the modes (desk.hello carries "mode",
    // the host enforces watching, it takes desk.requestControl). The server asks a host without it for "control" only.
    public const string HostFeatureViewMode = "viewmode";

    // "permanent" (step 11 B): the host program can ask its person about permanent access and install the agent when the person says yes (QuickDesk). The server passes a viewer's
    // "desk.offerPermanent" only to a host that says so.
    public const string HostFeaturePermanent = "permanent";

    // ---- step 13 (docs/thixdesk-plan.md): anonymous viewers, relay nodes ----

    // "anonymous": a viewer WITHOUT an account may connect to a QuickDesk host (QuickDesk, "Diesen PC freigeben") with the Desk-ID and the session password - never to a
    // device of the unattended access, always with the password and the question at the PC, at most AnonymousLimit per connection. Listed only when the administrator allows it
    // (DeskSettings.AnonymousConnections) and QuickDesk is not off. An app offers "connect without sign-in" only for a server that lists it.
    public const string FeatureAnonymous = "anonymous";

    // "relay": the server hands out sessions on relay nodes (POST /api/desk/anonymous answers a node's address). Listed while at least one node is healthy.
    public const string FeatureRelay = "relay";

    // The host's side (its hello's "deskFeatures"): "anonymous" = it reads DeskHello.Anonymous/Limit, shows "ANONYME VERBINDUNG" and ends the session itself after the limit. The
    // server sends an anonymous viewer only to a host that says so. "relay" = it opens a session's screen leg at a relay node when the server orders it (DeskOps.Relay); a host
    // without it gets its sessions over its attach socket as before.
    public const string HostFeatureAnonymous = "anonymous";
    public const string HostFeatureRelay = "relay";

    // POST: an anonymous viewer asks for a session with a host (AnonymousRequest -> AnonymousResponse; AnonymousErrors). Rate-limited, no token.
    public const string AnonymousPath = "/api/desk/anonymous";

    // A relay node's calls to the server that hands out its sessions (the coordinator): every NodeHeartbeatInterval (NodeHeartbeat -> NodeHeartbeatAnswer), and the end of each
    // session (NodeSessionReport). Both carry "Authorization: Bearer <node key>".
    public const string NodeHeartbeatPath = "/api/desk/nodes/heartbeat";
    public const string NodeReportPath = "/api/desk/nodes/report";

    // A session's sockets on a relay node (and on the coordinator itself while no node is healthy): the viewer and the host connect to the same "/r/{session}", each with its
    // ticket (query "ticket" - the browser cannot set headers on a WebSocket - or "Authorization: Bearer <ticket>"). The viewer adds the query of ScreenPath (picture, quality, ...).
    public static string RelayPath(string session) => $"/r/{session}";

    // How long one anonymous connection may run, counted from desk.accepted (the owner: "immer 15min begrenzt", "Nach 15min muss man sich immer neu verbinden"). Fixed in v1.
    public static readonly TimeSpan AnonymousLimit = TimeSpan.FromMinutes(15);

    // How long a ticket may wait to be used (it is used once); how often a node reports; when the coordinator counts a node as gone.
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan NodeHeartbeatInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan NodeHealthyFor = TimeSpan.FromSeconds(45);

    // What the host is told for the viewer's name of an anonymous session (DeskHello.Viewer): never a name the viewer chose ("Microsoft Support"). Apps show their own words
    // ("Anonym" / "Anonymous") by DeskRequest.Anonymous.
    public const string AnonymousViewer = "Anonym";

    // The one-time permit has a prefix of its own (the agent's token, the host program's connection password, has none).
    public const string PermitPrefix = "mdp_";

    // How long a permit counts after the person at the PC said yes; how long the person has to answer the question; the pause after a "no"; how many offers one session may make.
    public static readonly TimeSpan PermitLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PermanentAnswerTime = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan PermanentPause = TimeSpan.FromSeconds(30);
    public const int PermanentOffersPerSession = 3;

    // How many installed devices one account may have by default (DeskSettings.MaxDevicesPerAccount) and the bounds of the setting.
    public const int DefaultMaxDevicesPerAccount = 25;
    public const int MaxDevicesPerAccountLimit = 500;

    // How long a Desk-ID that nobody used (a host registering or connecting, a viewer connecting) is kept for its PC, and how long an expired one is not given to
    // another PC.
    public static readonly TimeSpan IdKeepTime = TimeSpan.FromDays(90);

    public static readonly TimeSpan IdBarTime = TimeSpan.FromDays(365);

    // An invitation's code: four characters of the alphabet below (no 0/O/1/I/L - read aloud and typed in by hand).
    public const string InviteAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    public const int InviteLength = 4;

    // A host's id: nine digits, shown as "123 456 789".
    public const int IdLength = 9;

    // How QuickDesk may be used on a server (a setting of the server): "on" (with or without an invitation), "invite" (only with an
    // invitation of a supporter), "off".
    public const string QuickOn = "on";
    public const string QuickInvite = "invite";
    public const string QuickOff = "off";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // "123456789" -> "123 456 789".
    public static string FormatId(string deskId) =>
        deskId.Length == IdLength ? $"{deskId[..3]} {deskId[3..6]} {deskId[6..]}" : deskId;

    // What a person typed ("123 456 789", "123-456-789") back to nine digits; null when it is not an id.
    public static string? ParseId(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var digits = new string(text.Where(character => !char.IsWhiteSpace(character) && character != '-').ToArray());
        return digits.Length == IdLength && digits.All(char.IsAsciiDigit) ? digits : null;
    }
}
