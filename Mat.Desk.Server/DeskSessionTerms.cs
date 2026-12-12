namespace Mat.Desk.Server;

// What DeskRelay.ServeViewerAsync takes as given for one session instead of finding it out itself (step 13): the coordinator passes what it checked for an anonymous viewer, a relay
// node what the signed ticket says - the node has no settings, no registry of hosts and no journal of its own, and runs the very same relay. A signed-in viewer on the coordinator
// needs none of it (DeskSessionTerms.Default).
public sealed class DeskSessionTerms
{
    public static readonly DeskSessionTerms Default = new();

    // The server's name the host shows in its question; null: the name of the settings (or the default name).
    public string? Server { get; init; }

    // The viewer has no account: the host is told "Anonym" whatever the viewer is called, the password is always asked (no invitation counts), permanent access is refused,
    // and the journal line says so (with the address).
    public bool Anonymous { get; init; }

    // How long the session may run from desk.accepted; null: as long as it likes. When it is up, the viewer is told screen.ended { reason: "time_limit" } and both sides end.
    public TimeSpan? Limit { get; init; }

    // The relay node the session runs on (for the journal line); null on the coordinator.
    public string? Node { get; init; }

    // The host is already held for this session (DeskRegistry.BeginSession by whoever handed out the tickets): it is not taken again, and it is given back when the session ends.
    public DeskActiveSession? Reservation { get; init; }

    // Ends the session from outside (an administrator): the viewer is told screen.ended with the reason given.
    public DeskSessionStop? Stop { get; init; }

    // Whether the line goes into the IDeskAudit; a node sends it to the coordinator instead (Finished).
    public bool Journal { get; init; } = true;

    // The finished journal line, whoever keeps it.
    public Action<DeskLogEntry>? Finished { get; init; }

    // The end of a limited session, as soon as the host said yes.
    public Action<DateTimeOffset>? Accepted { get; init; }

    // The clock the end of a limited session is told by.
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
}

// The handle to end a running session from outside (DeskSessionTerms.Stop). The first reason counts.
public sealed class DeskSessionStop
{
    private readonly TaskCompletionSource<string> _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsRequested => _requested.Task.IsCompleted;

    internal Task<string> Requested => _requested.Task;

    public bool Request(string reason) => _requested.TrySetResult(reason);
}
