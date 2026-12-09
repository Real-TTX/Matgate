using System.Diagnostics;
using Matgate.Agent.Desk;
using MatDesktop;

namespace Matgate.Agent.Ui;

// The screen helper's timer for DeskNoticeKeeper: while a device of an app or a QuickDesk session is looked at, a tray runs in the signed-in person's session (it draws the notice, ViewerOverlay).
// Windows only. The helper of a service runs as SYSTEM (it has to: the sign-in screen, UAC prompts), so the tray is started with the signed-in person's own token (CreateProcessAsUser with
// WTSQueryUserToken, as the terminals are) - never as SYSTEM: a tray of SYSTEM on the person's desktop would open Explorer (its log folder) and the setup as SYSTEM for whoever sits there or
// steers the PC. Nobody signed in (the sign-in screen): no tray. On the other systems the helper may run as root, which must not start a program - the tray's own menu refuses to end
// while somebody looks (AgentTray.Quit).
internal static class NoticeKeeper
{
    private static readonly DeskNoticeKeeper Keeper = new();

    public static void Tick()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            Keeper.Check(
                AgentStatus.QueryInstalled() is { Desk: true, Viewed: true },
                () => new MatSingleInstance("MatgateAgentTray").Knock([DeskNoticeKeeper.Ensure], TimeSpan.FromMilliseconds(300)),
                StartTray,
                DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            AgentLog.WriteLimited("notice-keeper", "The notice for a viewed device could not be brought up: " + exception.Message);
        }
    }

    private static void StartTray()
    {
#if AGENT_WINDOWS
        if (SessionNative.IsLocalSystem)
        {
            if (SessionNative.UserToken(SessionNative.CurrentSession) is not { } token)
            {
                // The sign-in screen: nobody to show it to, and nothing is started as SYSTEM.
                return;
            }

            try
            {
                using var tray = SessionNative.StartAsUser(token, "tray");
            }
            finally
            {
                SessionNative.CloseToken(token);
            }

            return;
        }
#endif
        using var started = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "tray") { UseShellExecute = false, CreateNoWindow = true });
    }
}
