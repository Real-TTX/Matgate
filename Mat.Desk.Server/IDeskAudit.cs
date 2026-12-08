namespace Mat.Desk.Server;

// The journal of desk sessions: who watched which host, from when to when, and how the person at the machine answered. The host program decides how
// many it keeps and where (Matgate: the last 500 in desk-log.json). A refused session (busy, no answer) is recorded too.
public interface IDeskAudit
{
    // One session, when it has ended (or never began, for a refusal).
    void Record(DeskLogEntry entry);

    // The newest sessions, newest first.
    IReadOnlyList<DeskLogEntry> Recent(int count);
}
