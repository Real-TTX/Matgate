namespace Matgate.Agent.Desk;

// The notice on a PC that somebody looks at through a device an app or a QuickDesk session set up (red frame, bar) lives in the tray program. The tray can be ended (its menu, the task manager - by whoever
// sits at the PC, or by the supporter who steers it), and then the promise "Sie sehen jederzeit, wenn jemand zusieht" would be empty. So the screen helper - which runs in the signed-in person's session
// anyway while somebody looks - makes sure that a tray runs there as long as such a device is being looked at: when none answers, it starts one (the tray then draws the notice within two seconds).
// This is the decision; what "looked at", "answers" and "start" mean is the program's (Matgate.Agent.Ui.NoticeKeeper).
public sealed class DeskNoticeKeeper
{
    // The argument a probe sends to a running tray: it ignores it (a second start of the program shows its Info window instead).
    public const string Ensure = "ensure";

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
