namespace Matgate.Agent;

// What the windows show of this machine: its name, the user at the screen and the home folder. For the pictures that "snapshot"
// draws, the same sample machine everywhere (the computer ANNA-PC, the user Anna), so that no picture carries a real computer
// name, user name or path and every one of them may be published (MatDesign, docs/DESKTOP.md section 6).
public static class Machine
{
    // The sample machine is of the system the pictures are drawn on: its paths look as that system's do.
    private static readonly bool Windows = OperatingSystem.IsWindows();

    // Set by snapshot, before any window is made.
    public static bool Sample { get; set; }

    // For a picture of what only a Mac shows (the permissions on the setup's first and last page).
    public static bool SampleMac { get; set; }

    // Who the user at this machine's screen is - the program that is built on this one says how it finds out (the Matgate agent asks
    // its setup: the user signed in, not the administrator whose name UAC may have asked for). Environment.UserName until then.
    public static Func<string> InteractiveUser { get; set; } = () => Environment.UserName;

    // Linux and macOS: the agent runs as the system's own service (root) - then its screen is shown through a helper in the user's session.
    public static bool IsRoot => Environment.UserName == "root";

    public static string Name => Sample ? "ANNA-PC" : Environment.MachineName;

    public static string User => !Sample ? InteractiveUser() : Windows ? @"ANNA-PC\Anna" : "anna";

    public static string Home => !Sample ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : Windows ? @"C:\Users\Anna" : "/home/anna";
}
