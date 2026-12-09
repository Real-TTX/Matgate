namespace Matgate.Agent.Desk;

// The notice on a PC that somebody looks at through a device an app or a QuickDesk session set up (red frame, bar) lives in the tray program. The tray can be ended (its menu, the task manager - by whoever
// sits at the PC, or by the supporter who steers it), and then the promise "Sie sehen jederzeit, wenn jemand zusieht" would be empty. So the screen helper - which runs in the signed-in person's session
// anyway while somebody looks - makes sure that a tray runs there as long as such a device is being looked at: when none answers, it starts one (the tray then draws the notice within two seconds).
// This is the decision; what "looked at", "answers" and "start" mean is the program's (Matgate.Agent.Ui.NoticeKeeper).
public sealed class DeskNoticeKeeper
{
    // The argument a probe sends to a running tray: it ignores it (a second start of the program shows its Info window instead).
    public const string Ensure = "ensure";

    // The tray's start by the helper ("tray --ensure"): when a tray runs already after all, the new one knocks with Ensure, not with "info" - no Info window pops up on the PC.
    public const string EnsureArgument = "--ensure";

    // The product name of the tray's single instance (MatDesktop's MatSingleInstance).
    public const string TrayProduct = "MatgateAgentTray";

    // The pipe a running tray of `account` listens on - MatSingleInstance's name "<product>.ShowWindow.<user>", the user as Environment.UserName gives it in the tray: the account name
    // without its domain ("PC\Anna" -> "Anna"), every character but letters, digits, '-' and '_' made '_'. The screen helper of a service runs as SYSTEM: its own MatSingleInstance
    // would knock at SYSTEM's pipe, never at the tray of the person who is signed in - and start another one every 20 s.
    public static string TrayPipe(string account)
    {
        var user = account[(account.LastIndexOf('\\') + 1)..];
        return $"{TrayProduct}.ShowWindow.{new string(user.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray())}";
    }

    private readonly TimeSpan _pause;
    private long _lastStart;

    // pause: how long after a start another one is not tried (the tray needs a moment before it listens).
    public DeskNoticeKeeper(TimeSpan? pause = null)
    {
        _pause = pause ?? TimeSpan.FromSeconds(20);
    }

    // One look. deskViewed: a device of this kind is being looked at right now. True when a tray was started.
    public bool Check(bool deskViewed, Func<bool> trayAnswers, Action startTray, DateTime now)
    {
        if (!deskViewed)
        {
            return false;
        }

        var last = Interlocked.Read(ref _lastStart);
        if (last != 0 && now.Ticks - last < _pause.Ticks)
        {
            return false;
        }

        if (trayAnswers())
        {
            return false;
        }

        Interlocked.Exchange(ref _lastStart, now.Ticks);
        startTray();
        return true;
    }
}
