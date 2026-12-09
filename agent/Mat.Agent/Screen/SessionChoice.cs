namespace Matgate.Agent.Screen;

// A Windows session as the service sees it: its number, whether it is active (somebody's desktop is shown, locally or remotely), whether it is a remote desktop session, and whether somebody is signed in.
public sealed record SessionCandidate(int Id, bool Active, bool Remote, bool HasUser);

// Which Windows session the screen of a service shows (docs/thixdesk-plan.md, Desk-API "Bildschirm: welche Sitzung"):
//   1. The console (the PC's own monitor) when somebody is signed in there - whatever else runs.
//   2. Nobody at the console, but exactly one active remote desktop session with somebody signed in: that one (the person works through RDP, the console only shows the sign-in screen).
//   3. Otherwise the console - the sign-in screen, or several remote sessions where none is the obvious one.
// The viewer is told which it is (screen.monitor sessionId / sessionKind).
public static class SessionChoice
{
    public sealed record Choice(int Session, bool Remote);

    public static Choice? Pick(int console, bool consoleHasUser, IReadOnlyList<SessionCandidate> sessions)
    {
        if (console > 0 && consoleHasUser)
        {
            return new Choice(console, false);
        }

        var remote = sessions.Where(session => session.Id != 0 && session.Id != console && session.Active && session.Remote && session.HasUser).ToList();
        if (remote.Count == 1)
        {
            return new Choice(remote[0].Id, true);
        }

        return console >= 0 ? new Choice(console, false) : null;
    }

    // Whether a helper that runs in `current` is in the wrong session (it ends, and the agent starts one where `choice` says). Never while there is no console session: that is
    // a moment during a switch (signing in or out, the console taken over), in which Pick would name the one remote session - the helper at the console would end for nothing.
    public static bool Misplaced(int console, Choice? choice, int current) => console >= 0 && choice is { } wanted && wanted.Session != current;
}
