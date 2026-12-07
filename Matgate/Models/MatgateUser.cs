namespace Matgate.Models;

public sealed class MatgateUser
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string UserName { get; set; } = "";

    // Optional contact/login address: sign-in accepts the username OR this email. Unique across
    // users when set; legacy users (created before the field existed) simply have it empty.
    public string Email { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string PasswordHash { get; set; } = "";

    public string GuacamolePassword { get; set; } = "";

    public bool IsAdmin { get; set; }

    public bool CanManageServers { get; set; }

    public bool CanCreateServers { get; set; }

    // Allowed to open ad-hoc "Quick connect" sessions (enter host + credentials, connect without
    // saving a connection). Admins are always allowed.
    public bool CanQuickConnect { get; set; }

    // Remote maintenance (Desk-API): sees the QuickDesk hosts of everybody, not only those of their own invitations.
    // Admins always do. Users stored before it existed read as false.
    public bool CanSeeAllDesk { get; set; }

    // Before 0.41.0: every shared connection. Moved into an entry on "all connections" (grants.json) once, then cleared.
    public bool ServerAccessAll { get; set; }

    public string PreferredLanguage { get; set; } = "en";

    public string PreferredTheme { get; set; } = "system";

    // Which palette. "light | dark | system" above decides the brightness, this one the colours - the
    // two are independent: every theme has a light and a dark set.
    public string PreferredThemeName { get; set; } = "matgate";

    // An accent colour of the user's own, layered over the theme's. Empty means: the theme's. What was
    // picked is stored; what is shown may differ from it - see ThemeService.SafeAccent.
    public string AccentColor { get; set; } = "";

    // The second accent colour: the logo, the gradients and the secondary highlights. Empty means the
    // theme's again.
    public string AccentColor2 { get; set; } = "";

    // The background of the application. Empty means the theme's. From it the service derives the
    // surfaces on top of it - fields, lines, text - so that a freely chosen colour does not take
    // readability with it.
    public string BackgroundColor { get; set; } = "";

    // The home page: which sections it shows and in what order. Empty means the default - and that
    // lives in HomeSectionKeys, not in the data file, so a new section shows up for everyone who
    // never configured anything.
    public List<string> HomeSections { get; set; } = [];

    public List<string> HiddenHomeSections { get; set; } = [];

    // Connections that sit on the home page as a button in the action bar - one press connects. The
    // order is the order of the list; what is not in it does not appear.
    public List<Guid> ActionBarServerIds { get; set; } = [];

    // The order this user put their connections in (by dragging them, side panel or start page): within a folder,
    // these come first in this order, the rest after them by name. Only theirs - nobody else sees it.
    public List<Guid> ConnectionOrder { get; set; } = [];

    // The second factor. The secret is stored encrypted in the file (see JsonDataStore); it is only
    // switched on once a valid code has been entered - otherwise anyone who abandons the setup would
    // lock themselves out.
    public string TotpSecret { get; set; } = "";

    public bool TotpEnabled { get; set; }

    public DateTimeOffset? TotpConfirmedAt { get; set; }

    // The most recently used time step. A code is valid for 30 seconds - long enough for someone
    // reading along to use it a second time. Anything not newer than this is rejected.
    public long TotpLastStep { get; set; }

    // Only the hashes of the recovery codes, never the codes themselves. A used one is removed from
    // the list.
    public List<string> TotpRecoveryHashes { get; set; } = [];

    public bool RememberLoginByDefault { get; set; } = true;

    // Per-user session behaviour (display + keyboard helpers), applied to every remote session the
    // user opens, on any device. Configured under Account -> Session.
    public SessionPreferences Session { get; set; } = new();

    // The key bar of a session: the buttons a phone's keyboard has no keys for, and the user's own
    // shortcuts. Null means the default (see KeyBar.Defaults) - so a button added to it later shows up
    // for everyone who never configured anything. An empty list is a choice: no bar.
    public List<KeyBarButton>? KeyBar { get; set; }

    // Which of the gateway's file areas this user may use. A permission, not a preference: only an
    // admin sets it, and the user never sees it in their own account.
    public FileSharePermissions FileShare { get; set; } = new();

    public bool IsEnabled { get; set; } = true;

    public List<Guid> FavoriteServerIds { get; set; } = [];

    // Most-recently-opened connections (most recent first), updated whenever a connection launches.
    // Drives the "Recently used" section on the home page.
    public List<RecentConnectionEntry> RecentConnections { get; set; } = [];

    // Before 0.41.0: single connections. Moved into entries (grants.json) once, then cleared.
    public List<Guid> ServerAccess { get; set; } = [];

    // What the user's groups give them, filled in when the user is read (see JsonDataStore) - never stored.
    // Every entry of "who may do what" that reaches this user, directly or through a group (see AccessResolver).
    [System.Text.Json.Serialization.JsonIgnore]
    public Matgate.Services.UserAccess Access { get; set; } = Matgate.Services.UserAccess.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> GroupNames { get; set; } = [];

    // Optional per-(user, file-server) restrictions. Absence of a rule = full access.
    public List<FileAccessRule> FileAccessRules { get; set; } = [];

    // The accounts of a sign-in service (MatIdentity, Microsoft Entra ID) this user signs in with. A user made by
    // such a sign-in has no password of its own.
    public List<ExternalLogin> ExternalLogins { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

// Per-user remote-session behaviour. All independent on/off switches with sensible defaults; the
// session UI reads these at load and enables the matching controls/behaviours.
public static class HomeLayout
{
    // The sections of the home page in their built-in order. Anyone who configures nothing sees
    // exactly this.
    public static readonly string[] Keys =
    [
        "search", "quick", "folders", "recent", "connections", "places", "workspaces", "farm",
    ];

    public static bool IsKnown(string key)
    {
        return Keys.Contains(key, StringComparer.Ordinal);
    }

    // The stored order, extended by everything not yet in it. A section that did not exist at the
    // time of the last save does not vanish this way - it is appended at the end, and can be dragged
    // away from there.
    public static IReadOnlyList<string> Order(IEnumerable<string>? stored)
    {
        var ordered = new List<string>();
        foreach (var key in stored ?? [])
        {
            if (IsKnown(key) && !ordered.Contains(key, StringComparer.Ordinal))
            {
                ordered.Add(key);
            }
        }

        foreach (var key in Keys)
        {
            if (!ordered.Contains(key, StringComparer.Ordinal))
            {
                ordered.Add(key);
            }
        }

        return ordered;
    }
}

public sealed class SessionPreferences
{
    // --- Display (only relevant in the fixed-resolution "desktop" display mode) ---
    // Move the visible cut-out when the mouse reaches the window edge (map-style panning).
    public bool EdgePanning { get; set; } = true;

    // Pan the cut-out by holding the middle mouse button and dragging.
    public bool DragPanning { get; set; } = true;

    // Stretch the remote image to fill the whole window (may distort the aspect ratio).
    public bool StretchToWindow { get; set; }

    // --- Touch (Matgate's own engine: RDP, VNC, the agent's screen) ---
    // How a finger makes a right click: "both" (holding it still, or tapping with two fingers), "two" (only two
    // fingers - holding still does nothing of its own), "long" (only holding still).
    public string TouchRightClick { get; set; } = "both";

    public static readonly string[] TouchRightClickChoices = ["both", "two", "long"];

    public static string NormalizeTouchRightClick(string? value) =>
        TouchRightClickChoices.Contains(value ?? "") ? value! : "both";

    // How long a finger is held still before it is a right click, in milliseconds: short, medium or long.
    public int LongPressMs { get; set; } = 550;

    public static readonly int[] LongPressChoices = [400, 550, 850];

    // A value from before the three steps (700, 1000) goes to the nearest one; a tie to the shorter.
    public static int NormalizeLongPressMs(int value) =>
        value <= 0 ? 550 : LongPressChoices.OrderBy(choice => Math.Abs(choice - value)).ThenBy(choice => choice).First();

    // The ring that fills under the finger while it is held. Off: the right click still comes, unseen.
    public bool HoldRing { get; set; } = true;

    // --- Keyboard helpers ---
    // In fullscreen, capture browser-reserved shortcuts (Windows, Alt+Tab, Alt+F4, Ctrl+W/T, Escape)
    // via the Keyboard Lock API and send them to the session instead of the browser.
    public bool SystemCombos { get; set; } = true;

    // Add an F1-F12 ordered to the on-screen keyboard.
    public bool FunctionKeys { get; set; }

    // Offer Ctrl+Alt+Del as a toolbar button (in addition to the on-screen keyboard key).
    public bool CtrlAltDelHotkey { get; set; } = true;

    // --- Session toolbar ---
    // The order of the action buttons in a session, by key. Only as many fit in the ordered on a phone as
    // there is room for; the rest move into the overflow menu, so this decides which ones stay within
    // reach. Keys the user never sorted keep their built-in place at the end, and an empty list means
    // the built-in order - so a new action never disappears because of an order saved before it
    // existed. "disconnect" is always last and is not part of this.
    public List<string> ActionOrder { get; set; } = [];

    // Actions the user does not want to see at all. They are not merely pushed into the overflow
    // menu - they are gone, which is the point for anyone who never uses them. "disconnect" is not
    // hideable: ending a session has to stay reachable.
    public List<string> HiddenActions { get; set; } = [];

    // Quick-connect offers one chip per protocol. Not everyone uses all of them, and a ordered of chips
    // for things you never connect to is noise - these are left out.
    public List<string> HiddenQuickProtocols { get; set; } = [];

    // The order the user gave the chips. What it does not name keeps its built-in place behind the rest.
    public List<string> QuickProtocolOrder { get; set; } = [];

    public static readonly string[] QuickProtocolKeys =
        ["rdp", "ssh", "vnc", "sftp", "smb", "website", "ftp", "webdav", "mssql", "mysql", "postgres"];

    public static bool IsKnownQuickProtocol(string key) => QuickProtocolKeys.Contains(key);

    public static IReadOnlyList<string> OrderedQuickProtocols(IEnumerable<string>? order)
    {
        var chosen = (order ?? []).Where(IsKnownQuickProtocol).Distinct(StringComparer.Ordinal).ToList();
        return chosen.Concat(QuickProtocolKeys.Where(key => !chosen.Contains(key))).ToList();
    }

    // The sortable actions, in their built-in order. Kept next to the property it validates so the two
    // cannot drift apart; "disconnect" is deliberately absent because it is pinned last.
    public static readonly string[] SortableActions =
    [
        // The keyboards first: on a phone they are what a session is used with.
        "keyboard", "osk", "pointer", "rightClick", "fullscreen", "popOut", "reattach",
        "resolution", "autoResize", "zoomOut", "zoomIn", "copyUrl", "clipboard", "cad", "upload", "fileArea",
    ];

    public static bool IsKnownAction(string key) => SortableActions.Contains(key);

    // --- Sessions that outlive the browser ---
    // How many minutes a session of Matgate's own engine (RDP, VNC, SSH) keeps running after its browser
    // went away - a reload, a phone that lost its network, another device. The open tabs are kept on the
    // server with it, so whoever signs in again finds everything where it was. 0: a session ends with its
    // browser, and the tabs are the browser's own.
    public int KeepSessionMinutes { get; set; }

    public static readonly int[] KeepSessionChoices = [0, 5, 15, 30, 60, 120, 480, 1440];

    public static int NormalizeKeepSessionMinutes(int minutes) =>
        KeepSessionChoices.Contains(minutes) ? minutes : 0;

    // Start where it was left, always: the open tabs live on the server (on every device the same, and through
    // an update of Matgate), the one last in front comes to the front again, and the sessions run on for at
    // least RestoreAllMinutes - so an app closed on the phone and opened again finds its sessions running.
    public bool RestoreAll { get; set; }

    // The status bar at the bottom of the shell: connection state and numbers, clipboard, the machine's load.
    // Off: none, on every device (on an iPhone the strip of its home indicator stays clear).
    public bool StatusBar { get; set; } = true;

    public const int RestoreAllMinutes = 30;

    // The minutes that count: the ones chosen, or with RestoreAll at least RestoreAllMinutes.
    public static int KeptMinutes(SessionPreferences? preferences)
    {
        var chosen = NormalizeKeepSessionMinutes(preferences?.KeepSessionMinutes ?? 0);
        return chosen == 0 && preferences?.RestoreAll == true ? RestoreAllMinutes : chosen;
    }

    // For the tests, where nobody waits five minutes for a session to run out: this many seconds instead of
    // the minutes a user chose. It does not switch the option on for anyone.
    private static readonly int KeepSecondsOverride =
        int.TryParse(Environment.GetEnvironmentVariable("MATGATE_KEEP_SESSION_SECONDS"), out var seconds) && seconds > 0 ? seconds : 0;

    // How long this user's sessions stay without a browser; zero: not at all.
    public static TimeSpan KeepSessionTime(SessionPreferences? preferences)
    {
        var minutes = KeptMinutes(preferences);
        return minutes == 0 ? TimeSpan.Zero
            : KeepSecondsOverride > 0 ? TimeSpan.FromSeconds(KeepSecondsOverride)
            : TimeSpan.FromMinutes(minutes);
    }

    // --- Clipboard ---
    // Paste by TYPING the text as individual key events instead of handing it to the remote over the
    // clipboard channel. Required for SSH/terminal sessions (and a useful fallback elsewhere), where
    // the remote never pastes the clipboard we give it.
    public bool PasteAsKeystrokes { get; set; }

    // --- Picture ---
    // The picture quality a new screen session starts with (RDP, VNC and agent screens through Matgate's own
    // engine). Empty means "as last used on this device": every device keeps the choice made in a session's
    // Display dialog, which is how it worked before this setting existed. A string and not an enum, because
    // the data file has no enum converter and would store a number.
    public string ScreenQuality { get; set; } = "";

    public static readonly string[] ScreenQualityChoices = ["", "auto", "medium", "low", "fast"];

    // Trimmed and in lower case; anything unknown means "as last used on this device".
    public static string NormalizeScreenQuality(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return Array.IndexOf(ScreenQualityChoices, normalized) >= 0 ? normalized : "";
    }
}

// Which of the gateway's own file areas a user may use. They show up as folders on the redirected
// drive of a remote session, next to the session's own scratch folder.
//
// Deliberately two levels per area - handed over or not at all. The drive is served by a single
// system user, so the filesystem cannot tell two Matgate users apart; a "read-only" in between could
// not be enforced and would only look like a guarantee. Anything finer belongs in the file manager,
// where Matgate itself serves every request.
public sealed class FileSharePermissions
{
    // Shared by everyone who has it: the gateway-wide exchange folder.
    public bool Global { get; set; }

    // Belongs to the connection rather than to a person - the same folder for everyone who may open
    // that connection. Never handed to ad-hoc quick connections, whose id is new every time.
    public bool Connection { get; set; }

    // The user's own folder, identical in every session they open.
    public bool Personal { get; set; } = true;
}

// One entry in a user's recently-used connection history.
public sealed class RecentConnectionEntry
{
    public Guid ServerId { get; set; }

    public DateTimeOffset UsedAt { get; set; } = DateTimeOffset.UtcNow;
}

// Restricts a user's access to a single file connection (SMB/FTP/SFTP): optionally read-only
// and/or confined to a subfolder (relative to the server's configured file root).
public sealed class FileAccessRule
{
    public Guid ServerId { get; set; }

    public bool ReadOnly { get; set; }

    public string SubPath { get; set; } = "";
}

// One account of a sign-in service, linked to a Matgate user: found again by the service and its subject (the
// account's id there, which never changes - unlike a name or an address).
public sealed class ExternalLogin
{
    // "matidentity" or "entra".
    public string Provider { get; set; } = "";

    public string Subject { get; set; } = "";

    public string Issuer { get; set; } = "";

    public string Email { get; set; } = "";

    public DateTimeOffset LinkedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? LastSignInAt { get; set; }

    // The groups (and app roles) the service named at the last sign-in, as "<provider>:<value>" - what a group
    // of Matgate can be linked to. Shown on the user's page, so that nobody has to guess the spelling.
    public List<string> LastGroups { get; set; } = [];

    // True when the service said there are more groups than it puts into a sign-in (Entra above ~200 groups):
    // LastGroups is then the list from before, and the groups of Matgate were left as they were.
    public bool LastGroupsIncomplete { get; set; }
}
