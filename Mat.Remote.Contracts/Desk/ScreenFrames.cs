namespace Mat.Remote.Contracts.Desk;

// The screen wire beyond picture and input (docs/thixdesk-plan.md, Desk-API, "Bildschirm: Selbstansicht, Auflösung, Monitore"): what a viewer and a host say about the viewer sitting at the very PC it shows,
// about who may change the PC's resolution, and about the monitors. The browser viewer (Matgate's AgentScreenPage, which MatDesk shows as it is) speaks all of it; the native viewer of ThixDesk
// can take it over field by field - a host ignores what it does not know, and a viewer that sends none of it gets the behaviour of before.
public static class ScreenFrames
{
    // ---- the viewer sits at the PC it shows ("Selbstansicht") ---------------------------------------------------------------------------------------------------

    // viewer -> host, in screen.open and/or screen.config: a random mark the viewer put into the title of its own window (document.title, 6 to 40 letters, digits or "-").
    // The host looks for a window on the desktop it shows whose title carries the mark - at once and every few seconds while the session runs. A viewer sends the mark again
    // in screen.config after screen.ready, because not every server passes it on in screen.open (MatDesk's own viewer endpoint does not, yet).
    public const string SelfMark = "selfMark";

    // host -> viewer: { session, selfView, viewerMonitor, monitor } - the window with the mark was found (selfView true; viewerMonitor = the index of the monitor it is on,
    // -1 when unknown, e.g. minimised) or, after it was found, is no longer found (selfView false). Sent whenever that changes. Once found, the host changes no resolution
    // automatically for the rest of the session ("auto" counts as "native"; a mode chosen by hand still applies) - the picture would chase itself.
    // A viewer that gets selfView true sends no input until the person explicitly says so (the browser: "Trotzdem steuern"), says why on the picture, and - when the person
    // has not chosen a monitor - shows another monitor than viewerMonitor where there is one.
    public const string SelfEvent = "screen.self";

    public const string SelfView = "selfView";

    public const string ViewerMonitor = "viewerMonitor";

    // ---- the PC's resolution -------------------------------------------------------------------------------------------------------------------------------------

    // viewer -> host, in screen.config beside resolution/fitWidth/fitHeight: true when the size comes from a choice of the person (a resolution or scale picked, the viewer's
    // window resized by hand or moved to another screen) and not from the picture area shrinking or growing by itself (that size goes without it, or false). "auto" follows a size that does not come from the person at most once per session
    // in the smaller direction, never within a few seconds after the host's own change, and never to the size it set last (the guard against the picture chasing itself).
    public const string FitUser = "fitUser";

    // host -> viewer, in screen.monitor: why "auto" does not follow right now - "" (it does, or "auto" is not chosen), "self" (the viewer sits at this PC), "loop"
    // (a further automatic shrink was refused), "hold" (the host changed the resolution a moment ago and waits).
    public const string ResolutionHeld = "resolutionHeld";

    // ---- input ---------------------------------------------------------------------------------------------------------------------------------------------------

    // viewer -> host, in screen.input { t: "m", x, y, w, h }: the size of the picture (screen.monitor width/height) x and y were computed for. The host scales them to the
    // monitor as it is now, so a move computed before a change of resolution still lands where it was meant. Without w/h a move is taken as it is (older viewers).
    // A host drops moves between a change of resolution of its own and the screen.monitor that follows it.
    public const string MoveWidth = "w";

    public const string MoveHeight = "h";

    // ---- monitors ------------------------------------------------------------------------------------------------------------------------------------------------

    // A monitor of the list (screen.ready "monitors", screen.monitors, screen.monitor "monitors"): index, name, width, height, primary - and left, top (the place on the
    // desktop, negative for one left of or above the primary). Index 0 is the primary monitor and the list comes in the order of the index (the primary first); a screen.open
    // without "monitor" (or with a negative one) shows the primary.
    // host -> viewer: { session, monitors } - the list changed (a monitor came, went or changed its resolution). Also part of every screen.monitor.
    public const string MonitorsEvent = "screen.monitors";

    // ---- which Windows session is shown --------------------------------------------------------------------------------------------------------------------------

    // host -> viewer, in screen.monitor: the Windows session the picture is of (a number; absent on other systems) and its kind - "console" (the PC's own monitor) or
    // "rdp" (a remote desktop session: a service shows it when nobody is signed in at the console but exactly one remote desktop session has somebody signed in).
    public const string SessionId = "sessionId";

    public const string SessionKind = "sessionKind";

    public const string SessionConsole = "console";

    public const string SessionRdp = "rdp";

    // ---- the pointer of a remote desktop (Matgate's own RDP engine) ----------------------------------------------------------------------------------------------

    // host -> viewer: screen.pointer { x, y, server: true } - the remote desktop moved its pointer by itself (not following this viewer's mouse); the viewer draws the pointer
    // there until its own mouse moves again. Only the place: whether it shows stays what the session said last (screen.pointer { visible, local: true }) - a hidden one stays hidden.
    public const string PointerFromServer = "server";

    // What a mark may look like; anything else is ignored.
    public static bool IsMark(string? mark) =>
        mark is { Length: >= 6 and <= 40 } && mark.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
}
