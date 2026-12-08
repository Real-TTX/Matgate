using System.Text.RegularExpressions;

namespace Matgate.Agent;

// Which events of a screen viewer (the browser, ThixDesk) the gateway passes on to the machine, and which it drops. One list for the
// agent screen in the browser (EndpointMapping.AgentScreen) and for the desk screen (DeskRelay), so they cannot drift apart.
public static class ScreenOps
{
    // What a viewer may call its screen session (the id travels in the address and in every frame).
    public static readonly Regex SessionIdPattern = new("^[A-Za-z0-9-]{8,64}$", RegexOptions.Compiled);

    private static readonly HashSet<string> FromViewer =
    [
        "screen.input", "screen.ack", "screen.key", "screen.config", "screen.audio", "screen.sas", "screen.auth",
        "screen.clip.set", "screen.clip.begin", "screen.clip.chunk", "screen.clip.end",
        "screen.windows", "screen.window",
        // The viewer's game controllers and microphone, for a machine that can take them.
        "screen.pad", "screen.mic",
    ];

    // What a viewer who may only watch still sends: acknowledgements, the wish for a fresh picture, its size and
    // quality, sound, the list of windows (ViewOnly.Allowed has it too) and the answer to a login question. No keys, no pointer, no clipboard, no controller.
    private static readonly HashSet<string> WhenWatching =
    [
        "screen.ack", "screen.key", "screen.config", "screen.audio", "screen.auth", "screen.windows",
    ];

    public static bool Allowed(string op, bool watchOnly) => watchOnly ? WhenWatching.Contains(op) : FromViewer.Contains(op);
}
