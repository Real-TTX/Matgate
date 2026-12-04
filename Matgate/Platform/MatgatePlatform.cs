using Matgate.Models;
using Matgate.Services;
using MatPlatform;

namespace Matgate.Platform;

// Matgate as an app of the platform contract of the Mat apps (MatDesign docs/PLATFORM.md, contract 2), on the shared package MatPlatform
// (the folder MatPlatform/, a copy - never edited here). It describes Matgate at GET /api and answers its values: what a shell such as MatOS
// shows on its page of the app, and what Matgate adds to the home screen there - Matgate itself, its Terminal (TerminalHost) and its three
// focused views (Viewers) as apps of their own, each with its picture and a menu, and a tile for the administrators.
//
// The variables are all optional; without them Matgate is what it always was:
//   MAT_API_KEY            the key of /api/* (a shell sets it)
//   MAT_FRAME_ANCESTORS    who may show Matgate in a frame (MatOS's window); MatPlatform writes the headers
//   MATIDENTITY_*          the sign-in through MatIdentity: Matgate's own (SingleSignOn), the variables have the names of every Mat app
//   MATGATE_TERMINAL_HOST  the machine of the Terminal (MATGATE_TERMINAL_PORT, 22): without it there is no Terminal
public sealed class MatgatePlatform(JsonDataStore store, DisplayBridge display) : IMatPlatformState, IMatPlatformHealth
{
    public const string AppId = "matgate";

    // The colour of Matgate in the Mat family (MatDesign AppRegistry).
    public const string Accent = "#0a7d57";

    public static void Describe(MatPlatformBuilder o) => Describe(o, TerminalHost.Current);

    // terminal: the machine of the Terminal (MATGATE_TERMINAL_HOST), or null - then there is no Terminal anywhere in the description.
    public static void Describe(MatPlatformBuilder o, TerminalHost? terminal)
    {
        var T = o.T;
        var german = o.Language == "de";
        o.App(AppId, "Matgate",
            T("Ein Login für das ganze Netz: Remotedesktops, Terminals, Dateien, Datenbanken und Websites im Browser",
              "One login for your whole network: remote desktops, terminals, files, databases and websites in the browser"),
            Matgate.Web.HtmlViews.ApplicationVersion(), "/favicon.svg", Accent);

        // The apps on the home screen besides Matgate: the Terminal where there is one, then a view per kind.
        IReadOnlyList<Viewer> viewers = terminal is null ? Viewer.All : [Viewer.Terminal, .. Viewer.All];

        o.Page("overview", T("Übersicht", "Overview"), "dashboard",
            MatSection.Tiles("connections", "screens", "users"),
            new MatSection("tiles", ["sshConnections", "rdpConnections", "vncConnections"], T("Verbindungen nach Art", "Connections by kind")),
            MatSection.Actions(["open", .. viewers.Select(ActionKey), "administration"]));

        o.Tile(new MatStateItem("connections", T("Verbindungen", "Connections")) { Icon = "server" });
        o.Tile(new MatStateItem("screens", T("Offene Bildschirme", "Open screens")) { Icon = "monitor" });
        o.Tile(new MatStateItem("users", T("Benutzer", "Users")) { Icon = "users" });
        o.Tile(new MatStateItem("sshConnections", "SSH") { Icon = "terminal" });
        o.Tile(new MatStateItem("rdpConnections", "RDP") { Icon = "monitor" });
        o.Tile(new MatStateItem("vncConnections", "VNC") { Icon = "tv" });

        // The page of the app in the shell opens what its icons open: the Terminal, or the quick connect of a kind.
        o.LinkAction("open", T("Matgate öffnen", "Open Matgate"), "external", "/");
        foreach (var viewer in viewers)
        {
            o.LinkAction(ActionKey(viewer), viewer.Name(german), IconOf(viewer), viewer.LaunchPath);
        }

        o.LinkAction("administration", T("Verwaltung", "Administration"), "settings", "/admin");

        // The roles MatIdentity may give a person in Matgate (its mode "Admin"): the first is the administration of Matgate, the other a
        // user whose connections come from groups and shares, as always. Without a role from MatIdentity Matgate gives the rights itself.
        o.Role(ExternalIdentity.AdminRole, T("Administrator", "Administrator"));
        o.Role(ExternalIdentity.UserRole, T("Benutzer", "User"));

        // Contract 2: the sign-in through MatIdentity (Matgate's own, see SingleSignOn); the address and the window come with every app.
        o.Consumes(MatCapabilities.IdentityOidc, optional: true);

        // The home screen of a shell: Matgate itself and its focused views as apps of their own. One click connects: the Terminal opens
        // the shell of this machine, SSH, Remote Desktop and VNC open with the quick connect of their kind (?quick=1), the host to type.
        o.Launcher("matgate", "Matgate", "/favicon.svg", "/", accent: Accent);
        foreach (var viewer in viewers)
        {
            o.Launcher(viewer.Key, viewer.Name(german), viewer.IconPath, viewer.LaunchPath, accent: viewer.Accent);
        }

        // The menu of each icon. An entry is the same for everyone (docs/PLATFORM.md "Contributions": a quick action has no audience or
        // roles), so nothing in it may lead to a page only some may open: a new connection is made in its view (?new=1), which says so
        // to someone who may not add one, instead of the administration's form.
        foreach (var viewer in viewers)
        {
            o.QuickAction("matgate", viewer.Name(german), IconOf(viewer), viewer.LaunchPath);
        }

        foreach (var viewer in Viewer.All)
        {
            o.QuickAction(viewer.Key, T("Gespeicherte Verbindungen", "Saved connections"), "list", viewer.Path);
            o.QuickAction(viewer.Key, T("Neue gespeicherte Verbindung", "New saved connection"), "plus", viewer.Path + "?new=1");
        }

        if (terminal is not null)
        {
            o.QuickAction(Viewer.TerminalKey, Viewer.Ssh.Name(german), IconOf(Viewer.Ssh), Viewer.Ssh.LaunchPath);
        }

        foreach (var viewer in viewers)
        {
            o.QuickAction(viewer.Key, T("Ganzes Matgate", "All of Matgate"), "external", "/");
        }

        // What runs now and what there is, for the administrators: the values are the whole gateway's, not one person's.
        o.Widget(new MatWidget("sessions", T("Matgate", "Matgate"), MatWidgetKinds.Tiles, "medium")
        {
            Items = ["screens", "sshConnections", "rdpConnections", "vncConnections"],
            Icon = "shield",
            Url = "/",
            Refresh = 60,
            Audience = MatAudience.Admin,
        });
    }

    // The key of a view's action on the page of the app (as before: "remoteDesktop" for rdp).
    private static string ActionKey(Viewer viewer) => viewer.Key == "rdp" ? "remoteDesktop" : viewer.Key;

    // The icon of MatUi for a view: the Terminal a prompt, SSH a key, a remote desktop a screen, VNC a television.
    public static string IconOf(Viewer viewer) => viewer.Key switch
    {
        Viewer.TerminalKey => "terminal",
        "ssh" => "key",
        "rdp" => "monitor",
        _ => "tv",
    };

    public async Task<IReadOnlyDictionary<string, MatStateValue>> GetStateAsync(MatPlatformCall call, CancellationToken ct)
        => State(await store.GetServersAsync(ct), await store.GetUsersAsync(ct), display.Held.Values.Count(held => !held.Screen.Completion.IsCompleted));

    // The values of the tiles: the enabled connections (a WireGuard tunnel is a way in, not a connection), by kind; the enabled users;
    // the screens of Matgate's own engine that run now.
    public static IReadOnlyDictionary<string, MatStateValue> State(IEnumerable<ServerEndpoint> allServers, IEnumerable<MatgateUser> allUsers, int screens)
    {
        var servers = allServers.Where(server => server.IsEnabled).ToList();
        int Count(ServerProtocol protocol) => servers.Count(server => server.Protocol == protocol);
        var users = allUsers.Count(user => user.IsEnabled);
        return new Dictionary<string, MatStateValue>
        {
            ["connections"] = new(servers.Count(server => server.Protocol != ServerProtocol.WireGuard)),
            ["screens"] = new(screens),
            ["users"] = new(users),
            ["sshConnections"] = new(Count(ServerProtocol.Ssh)),
            ["rdpConnections"] = new(Count(ServerProtocol.Rdp)),
            ["vncConnections"] = new(Count(ServerProtocol.Vnc)),
        };
    }

    public async Task<IReadOnlyList<MatHealthCheck>> CheckHealthAsync(MatPlatformCall call, CancellationToken ct)
    {
        var checks = new List<MatHealthCheck>();
        try
        {
            await store.GetServersAsync(ct);
            checks.Add(new MatHealthCheck("data", "ok"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            checks.Add(new MatHealthCheck("data", "down", call.T("Die Daten sind nicht lesbar.", "The data cannot be read.")));
        }

        // A remote session needs an engine: Matgate's own (with its H.264 encoder) or Guacamole.
        checks.Add(DisplayBridge.Available || GuacamoleLauncher.Available
            ? new MatHealthCheck("engine", "ok")
            : new MatHealthCheck("engine", "degraded", call.T("Weder die eigene Engine noch Guacamole ist verfügbar.", "Neither the own engine nor Guacamole is available.")));
        return checks;
    }
}
