using Matgate.Models;

namespace Matgate.Platform;

// The focused views of Matgate (/view/ssh, /view/rdp, /view/vnc): Matgate for one kind of connection, with the same library, engine,
// credentials and rights - not a copy. A shell such as MatOS puts each on its home screen as an app of its own ("SSH",
// "Remote Desktop", "VNC"), through the launchers of the platform contract (MatgatePlatform). The page is the session shell of the
// start page, told to show only this kind and none of the gateway around it (HtmlViews.SessionsWorkspace with a viewer).
//
// An icon opens its view with the quick connect of its kind already open (LaunchPath, ?quick=1): click, type the host, Enter. The
// Terminal (/view/terminal) is the SSH view whose session is a shell on the machine Matgate runs on (TerminalHost): there only when the
// installation names that machine, and it opens that shell at once instead of asking for a host.
public sealed record Viewer(string Key, ServerProtocol Protocol, string NameDe, string NameEn, string Accent, string AccentDark)
{
    public const string TerminalKey = "terminal";

    public const string QuickQuery = "?quick=1";

    public string Path => "/view/" + Key;

    // What its icon on a home screen opens: the quick connect of its kind; the Terminal asks nothing, it connects by itself.
    public string LaunchPath => IsTerminal ? Path : Path + QuickQuery;

    public string IconPath => "/launcher/" + Key + ".svg";

    public string Name(bool german) => german ? NameDe : NameEn;

    // The Terminal: a shell on this machine (TerminalHost).
    public bool IsTerminal => Key == TerminalKey;

    // The protocol as the chips of the quick connect name it ("ssh", "rdp", "vnc").
    public string QuickProtocol => Protocol.ToString().ToLowerInvariant();

    // The picture on a home screen: a tile of its own colour with the glyph of its kind, so they are told apart at a glance and
    // none of them looks like Matgate itself.
    public string Icon() => $$"""
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128" role="img" aria-label="{{NameEn}}">
          <defs>
            <linearGradient id="g" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0" stop-color="{{Accent}}"/>
              <stop offset="1" stop-color="{{AccentDark}}"/>
            </linearGradient>
          </defs>
          <rect width="128" height="128" rx="28" fill="url(#g)"/>
          {{Glyph}}
        </svg>
        """;

    private string Glyph => Key switch
    {
        // A prompt and a cursor: the shell of this machine.
        TerminalKey => """
            <rect x="22" y="30" width="84" height="68" rx="10" fill="none" stroke="#fff" stroke-opacity=".35" stroke-width="5"/>
            <path d="M38 52l14 12-14 12" fill="none" stroke="#fff" stroke-width="8" stroke-linecap="round" stroke-linejoin="round"/>
            <path d="M60 78h28" stroke="#fff" stroke-width="8" stroke-linecap="round"/>
            """,
        // A prompt in a smaller window and a key: a login to another machine.
        "ssh" => """
            <rect x="16" y="20" width="82" height="60" rx="9" fill="none" stroke="#fff" stroke-opacity=".35" stroke-width="5"/>
            <path d="M30 38l12 11-12 11" fill="none" stroke="#fff" stroke-width="7" stroke-linecap="round" stroke-linejoin="round"/>
            <path d="M50 62h20" stroke="#fff" stroke-width="7" stroke-linecap="round"/>
            <circle cx="74" cy="96" r="10" fill="none" stroke="#fff" stroke-width="7"/>
            <path d="M84 96h26M100 96v9M109 96v7" fill="none" stroke="#fff" stroke-width="7" stroke-linecap="round" stroke-linejoin="round"/>
            """,
        // A screen with a window on it, on its stand.
        "rdp" => """
            <rect x="20" y="26" width="88" height="60" rx="8" fill="none" stroke="#fff" stroke-width="7"/>
            <rect x="34" y="40" width="36" height="24" rx="4" fill="#fff" fill-opacity=".9"/>
            <rect x="74" y="40" width="20" height="10" rx="3" fill="#fff" fill-opacity=".55"/>
            <path d="M50 102h28M64 88v14" stroke="#fff" stroke-width="7" stroke-linecap="round"/>
            """,
        // A screen with the pointer that is shared.
        _ => """
            <rect x="20" y="26" width="88" height="60" rx="8" fill="none" stroke="#fff" stroke-width="7"/>
            <path d="M56 40l26 18-12 3 7 13-7 4-7-13-8 9z" fill="#fff" stroke="#fff" stroke-width="2" stroke-linejoin="round"/>
            <path d="M50 102h28M64 88v14" stroke="#fff" stroke-width="7" stroke-linecap="round"/>
            """,
    };

    // The keys stay what they were (ssh, rdp, vnc): a home screen keeps where a person put an app by the key of its launcher.
    public static readonly Viewer Ssh = new("ssh", ServerProtocol.Ssh, "SSH", "SSH", "#e0592a", "#a83a12");
    public static readonly Viewer RemoteDesktop = new("rdp", ServerProtocol.Rdp, "Remotedesktop", "Remote Desktop", "#2f6feb", "#1946a8");
    public static readonly Viewer Vnc = new("vnc", ServerProtocol.Vnc, "VNC", "VNC", "#8a4fd8", "#5a2aa0");
    public static readonly Viewer Terminal = new(TerminalKey, ServerProtocol.Ssh, "Terminal", "Terminal", "#3b4452", "#1c2129");

    // The views of one kind of connection each. The Terminal is not among them: it is there only where the installation has one.
    public static readonly IReadOnlyList<Viewer> All = [Ssh, RemoteDesktop, Vnc];

    // A view by its address: the Terminal only where there is one (TerminalHost.Current).
    public static Viewer? Find(string? key) => Find(key, TerminalHost.Current is not null);

    public static Viewer? Find(string? key, bool withTerminal) =>
        withTerminal && string.Equals(key, TerminalKey, StringComparison.OrdinalIgnoreCase)
            ? Terminal
            : All.FirstOrDefault(viewer => string.Equals(viewer.Key, key, StringComparison.OrdinalIgnoreCase));

    // What the view lists: the enabled connections of its kind the user may open (canOpen: Matgate's access rule), shared ones first,
    // then by folder and name - the order of the start page.
    public List<ServerEndpoint> Select(IEnumerable<ServerEndpoint> servers, Func<ServerEndpoint, bool> canOpen) =>
        servers
            .Where(server => server.Protocol == Protocol && server.IsEnabled && canOpen(server))
            .OrderBy(server => server.OwnerUserId is null ? 0 : 1)
            .ThenBy(server => server.FolderName)
            .ThenBy(server => server.Name)
            .ToList();
}
