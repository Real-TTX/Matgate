using System.Diagnostics;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Setup;

// A device that an app or a QuickDesk session set up (DeskManaged) removes itself when the server says it was taken away (desk.uninstall, docs/thixdesk-plan.md step 11 B): the supporter removed the
// device in the list, its token is dead, and the person at the PC should not be left with a program that is no longer anybody's. Only what an app set up - an agent somebody installed by hand does
// not listen to this (uninstall --desk leaves it as it is, exit 4). The service cannot remove itself while it runs, and the removal stops the service: the work is done by a second process that
// does not belong to the service - on Windows a copy of the program in the temporary folder (it deletes itself afterwards), on macOS a job of launchd, on Linux a transient systemd unit.
internal static class SelfUninstall
{
    // Starts the removal; false when it could not be started (the agent then stays, dead, and the person can remove it in the list of programs).
    public static bool Start(Action<string> log)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var program = Environment.ProcessPath!;
                var copy = program;
                var singleFile = string.IsNullOrEmpty(typeof(SelfUninstall).Assembly.Location);
                if (singleFile)
                {
                    copy = Path.Combine(Path.GetTempPath(), $"matgate-agent-remove-{Guid.NewGuid():N}.exe");
                    File.Copy(program, copy);
                }

                var command = $"\"{copy}\" uninstall --desk" + (singleFile ? $" & ping -n 4 127.0.0.1 >nul & del /f /q \"{copy}\"" : "");
                Process.Start(new ProcessStartInfo("cmd.exe") { Arguments = $"/c \"{command}\"", UseShellExecute = false, CreateNoWindow = true });
                return true;
            }

            var installed = AgentInstall.InstalledProgram;
            var info = OperatingSystem.IsMacOS()
                ? new ProcessStartInfo("/bin/launchctl") { ArgumentList = { "submit", "-l", "com.matgate.agent.remove", "--", installed, "uninstall", "--desk" } }
                : new ProcessStartInfo("systemd-run") { ArgumentList = { "--no-block", "--unit=matgate-agent-remove", installed, "uninstall", "--desk" } };
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            Process.Start(info);
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log($"The agent could not start its own removal: {exception.Message}");
            return false;
        }
    }
}
