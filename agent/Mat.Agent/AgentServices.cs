using System.Runtime.InteropServices;

namespace Matgate.Agent;

// What a program built on Mat.Agent - the Matgate agent, later ThixDesk and QuickDesk - shares with every other one: the machine's
// screen for a viewer, and which build this is. What differs between them is which of it they offer on the connection (see
// IAgentPlugin and Connection).

// The machine's screen for a viewer in Matgate - or the lack of one.
public interface IAgentScreen
{
    bool IsAvailable { get; }

    // "ok", or why the browser's microphone and controllers cannot be this machine's.
    string MicrophoneState { get; }

    string GamepadState { get; }

    Task<AgentFrame> OpenAsync(AgentFrame request, Func<AgentFrame, Task> send);

    Task<AgentFrame> ReadClipAsync(AgentFrame request);

    void Event(AgentFrame frame);

    void DetachAll(Func<AgentFrame, Task> send);

    // Somebody watches this machine's screen right now (a session is open). The agent's tray says so: a machine that is shared without anybody sitting at it must
    // show, when somebody looks.
    bool IsViewed => false;

    // Step 11 B: who looks (the shown name the server gave with screen.open for an installed device; null when none or not named) and whether they steer. For the notice on the PC.
    string? ViewerName => null;

    bool ViewerControls => false;

    // The monitor the open session shows (device name and place on the desktop, in pixels) - the notice on the PC draws its frame around it. Null while nobody looks or before it is known.
    (string Name, int Left, int Top, int Width, int Height)? ViewedMonitor => null;

    // ViewedMonitor changed (any thread): another monitor is shown, the one shown changed, or nothing is shown any more.
    event Action? ViewedMonitorChanged
    {
        add
        {
        }

        remove
        {
        }
    }
}

// A system the agent does not show the screen of (yet).
public sealed class NoScreen : IAgentScreen
{
    public bool IsAvailable => false;

    public string MicrophoneState => "off";

    public string GamepadState => "off";

    public Task<AgentFrame> OpenAsync(AgentFrame request, Func<AgentFrame, Task> send) =>
        throw new InvalidOperationException("This agent does not share its screen.");

    public Task<AgentFrame> ReadClipAsync(AgentFrame request) =>
        throw new InvalidOperationException("This agent does not share its screen.");

    public void Event(AgentFrame frame)
    {
    }

    public void DetachAll(Func<AgentFrame, Task> send)
    {
    }
}

public static class AgentPlatform
{
    // Which build this is, as Matgate needs it to bring the right update: win-x64, linux-x64, linux-arm64,
    // osx-arm64, osx-x64.
    public static string Id
    {
        get
        {
            var system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            var architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                Architecture.Arm => "arm",
                _ => "x64",
            };
            return system + "-" + architecture;
        }
    }
}
