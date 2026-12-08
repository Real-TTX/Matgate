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

    public static readonly IReadOnlyList<string> Features = [FeatureScreen, FeatureClipboard, FeatureAudio, FeatureFiles, FeatureH264, FeatureViewMode, FeaturePcId];

    // What an agent that is a desk host says about itself in its hello (the key "deskFeatures"): "viewmode" = it knows the modes (desk.hello carries "mode",
    // the host enforces watching, it takes desk.requestControl). The server asks a host without it for "control" only.
    public const string HostFeatureViewMode = "viewmode";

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
