using System.Diagnostics;
using Matgate.Agent.Desk;
using MatDesktop;

namespace Matgate.Agent.Ui;

// The screen helper's timer for DeskNoticeKeeper: while a device of an app or a QuickDesk session is looked at, a tray runs in the signed-in person's session (it draws the notice, ViewerOverlay).
// Windows only: there the helper is started with the signed-in person's own token; on the other systems the helper may run as root, which must not start a program - the tray's own menu refuses to
// end while somebody looks (AgentTray.Quit).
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
                () => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "tray") { UseShellExecute = false, CreateNoWindow = true }),
                DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            AgentLog.WriteLimited("notice-keeper", "The notice for a viewed device could not be brought up: " + exception.Message);
        }
    }
}
