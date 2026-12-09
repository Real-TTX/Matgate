using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Matgate.Agent.Desk;
using MatDesktop;

namespace Matgate.Agent.Ui;

// The screen helper's timer for DeskNoticeKeeper: while a device of an app or a QuickDesk session is looked at, a tray runs in the signed-in person's session (it draws the notice, ViewerOverlay).
// Windows only. The helper of a service runs as SYSTEM (it has to: the sign-in screen, UAC prompts), so the tray is started with the signed-in person's own token (CreateProcessAsUser with
// WTSQueryUserToken, as the terminals are) - never as SYSTEM: a tray of SYSTEM on the person's desktop would open Explorer (its log folder) and the setup as SYSTEM for whoever sits there or
// steers the PC. Nobody signed in (the sign-in screen): no tray. On the other systems the helper may run as root, which must not start a program - the tray's own menu refuses to end
// while somebody looks (AgentTray.Quit).
// The probe "does a tray answer?" knocks at the PERSON's tray (DeskNoticeKeeper.TrayPipe with their account) - SYSTEM's own single-instance names would never reach it. A tray started
// here says "--ensure": should one run after all, the new one knocks with "ensure" and ends, without the Info window popping up on the PC.
internal static class NoticeKeeper
{
    private static readonly DeskNoticeKeeper Keeper = new();
    private static readonly TimeSpan KnockTimeout = TimeSpan.FromMilliseconds(300);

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
                TrayAnswers,
                StartTray,
                DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            AgentLog.WriteLimited("notice-keeper", "The notice for a viewed device could not be brought up: " + exception.Message);
        }
    }

    private static bool TrayAnswers()
    {
#if AGENT_WINDOWS
        if (SessionNative.IsLocalSystem)
        {
            // Nobody signed in (the sign-in screen): nothing would be started anyway.
            return SessionNative.AccountOf(SessionNative.CurrentSession) is not { } account || Knock(DeskNoticeKeeper.TrayPipe(account));
        }
#endif
        return new MatSingleInstance(DeskNoticeKeeper.TrayProduct).Knock([DeskNoticeKeeper.Ensure], KnockTimeout);
    }

    // MatSingleInstance.Knock with another user's pipe name: the length (4 bytes) and the arguments, as its listener reads them.
    private static bool Knock(string pipe)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out);
            client.Connect((int)KnockTimeout.TotalMilliseconds);
            var data = Encoding.UTF8.GetBytes(DeskNoticeKeeper.Ensure);
            client.Write(BitConverter.GetBytes(data.Length));
            client.Write(data);
            client.Flush();
            return true;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void StartTray()
    {
        var arguments = "tray " + DeskNoticeKeeper.EnsureArgument;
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
                using var tray = SessionNative.StartAsUser(token, arguments);
            }
            finally
            {
                SessionNative.CloseToken(token);
            }

            return;
        }
#endif
        using var started = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments) { UseShellExecute = false, CreateNoWindow = true });
    }
}
