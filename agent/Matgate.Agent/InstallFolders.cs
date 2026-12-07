using System.Runtime.CompilerServices;
using Matgate.Agent.Setup;

namespace Matgate.Agent;

// Where the agent is installed, as the windows show it - on the sample machine of the pictures (see Machine, in Mat.Agent) a path of its own.
internal static class InstallFolders
{
    public static string Program => !Machine.Sample || !OperatingSystem.IsWindows() ? AgentInstall.ProgramFolder : @"C:\Program Files\Matgate Agent";

    public static string Data => !Machine.Sample || !OperatingSystem.IsWindows() ? AgentInstall.DataFolder : @"C:\ProgramData\Matgate Agent";

    // The user at the screen is the one signed in, not the administrator whose name UAC may have asked for (see AgentInstall).
    [ModuleInitializer]
    internal static void TeachMachineWhoTheUserIs() => Machine.InteractiveUser = () => AgentInstall.InteractiveUser;
}
