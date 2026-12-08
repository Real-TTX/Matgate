namespace Matgate.Agent.Desk;

// What the person at a desk host lets a viewer do beyond looking and steering: the clipboard (text and pictures, both ways), the machine's sound,
// and receiving files into the Downloads folder. The person can change it at any time - also during a session; the viewer is told (DeskGate sends
// DeskSessionFeatures), and what is switched off stops at once, whatever the viewer sends. Nothing of it happens before the person said yes.
public sealed class DeskPolicy(bool clipboard = true, bool files = true, bool audio = true)
{
    private volatile bool _clipboard = clipboard;
    private volatile bool _files = files;
    private volatile bool _audio = audio;

    public bool Clipboard => _clipboard;

    public bool Files => _files;

    public bool Audio => _audio;

    // Something was switched: the gate tells the viewer and ends what is no longer allowed.
    public event Action? Changed;

    public void Set(bool? clipboard = null, bool? files = null, bool? audio = null)
    {
        var changed = false;
        if (clipboard is { } newClipboard && newClipboard != _clipboard)
        {
            _clipboard = newClipboard;
            changed = true;
        }

        if (files is { } newFiles && newFiles != _files)
        {
            _files = newFiles;
            changed = true;
        }

        if (audio is { } newAudio && newAudio != _audio)
        {
            _audio = newAudio;
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }
}

public enum DeskNoticeKind
{
    // The viewer put text or a picture on this machine's clipboard (Detail: "text" or "image").
    ClipboardFromViewer,

    // This machine's clipboard (text or picture) went to the viewer.
    ClipboardToViewer,

    // The viewer starts to send files (Detail: the first name, Count: how many, Size: all together).
    FileIncoming,

    // A file arrived and is saved (Detail: its name as saved, Path: where, Size).
    FileReceived,

    // A transfer was turned away or broke (Detail: one of DeskFileRefusals).
    FileRefused,

    // The viewer listens to this machine's sound, or stopped.
    SoundStarted,
    SoundStopped,
}

// Something the person at the machine is to see: a viewer's use of the clipboard, sound or files. The host shows it (QuickDesk: in its bar and window)
// - nothing of this happens unnoticed. Never carries the content of a clipboard.
public sealed record DeskNotice(DeskNoticeKind Kind, string? Detail = null, long Size = 0, int Count = 1, string? Path = null);
