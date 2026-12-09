using System.Text.Json;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// What the person at the PC is asked when a supporter offers permanent access ("Dauerhafter Zugriff", docs/thixdesk-plan.md step 11 B). The program shows its own dialog for it: who
// (Supporter, the account's shown name - the server says it), which server, what it means (this PC will be reachable without asking, also when QuickDesk is not running), how to remove it.
// The default answer is "No". `Cancelled` fires when the question has become pointless (the supporter left, the time ran out), so the dialog can close itself.
// Replaces: words for a device that is already set up on this PC and that this would replace ("Anna Meier (Matgate)"), or null - the dialog says it, and the yes covers it.
public sealed record DeskPermanentRequest(string Supporter, string Server, CancellationToken Cancelled, string? Replaces = null);

// What the installer is given after the person said yes: the one-time permit, who it is for (what the entry in the Programs list says) and how long it counts.
// Replaces: what the person was told would be replaced (the setup is then run with --replace), or null.
public sealed record DeskPermanentGrant(string Permit, string Supporter, string Server, int ExpiresIn, string? Replaces = null);

// How the installation ended. Reason when it did not: "cancelled" (the question for administrator rights was declined - nothing was installed) or "install_failed" (Message says why in words).
public sealed record DeskPermanentResult(bool Ok, string? Reason = null, string? Message = null)
{
    public const string Cancelled = "cancelled";
    public const string InstallFailed = "install_failed";
}

public enum DeskPermanentStep
{
    // Nothing is going on.
    Idle,

    // The question is on the screen.
    Asking,

    // The person said yes: the installer runs (and asks for administrator rights).
    Installing,

    // The last installation ended well / badly (Result says how).
    Done,
    Failed,
}

// The host's side of "Dauerhafter Zugriff aus QuickDesk": it takes the server's question, asks the person, and - only after their yes, only for the offer that was asked - runs the
// installer with the permit the server then gives. It does nothing on its own: a permit that comes without a yes of this very offer is ignored, a question outside an accepted session
// is ignored, a second question while one is open is ignored (the server holds to that too). The program offers the feature (deskFeatures "permanent") only when it has both callbacks.
public sealed class DeskPermanentHost
{
    private readonly object _gate = new();
    private readonly Func<DeskPermanentRequest, Task<bool>> _confirm;
    private readonly Func<DeskPermanentGrant, CancellationToken, Task<DeskPermanentResult>> _install;
    private readonly Func<string?, bool> _isAccepted;
    private readonly Func<string?>? _replaces;
    private Offer? _current;

    public DeskPermanentHost(
        Func<DeskPermanentRequest, Task<bool>> confirm,
        Func<DeskPermanentGrant, CancellationToken, Task<DeskPermanentResult>> install,
        Func<string?, bool> isAccepted,
        Func<string?>? replaces = null)
    {
        _confirm = confirm;
        _install = install;
        _isAccepted = isAccepted;
        _replaces = replaces;
    }

    private sealed class Offer(string session, string id, string supporter, string server)
    {
        public string Session { get; } = session;

        public string Id { get; } = id;

        public string Supporter { get; } = supporter;

        public string Server { get; } = server;

        // What a device that is on the PC already would lose by this (told to the person in the question).
        public string? Replaces { get; set; }

        // The person said yes to exactly this offer.
        public bool Allowed { get; set; }

        public bool PermitTaken { get; set; }

        public CancellationTokenSource Cancel { get; } = new();
    }

    public DeskPermanentStep Step { get; private set; } = DeskPermanentStep.Idle;

    // Who offers (while asking or installing), for the window.
    public string? Supporter { get; private set; }

    // How the last installation ended (null before one).
    public DeskPermanentResult? Result { get; private set; }

    public event Action? Changed;

    // How long a yes may wait for its permit before the offer is let go (the server sends it right after the reply; a server that does not must not hold the viewer's input forever).
    public TimeSpan PermitWait { get; init; } = TimeSpan.FromSeconds(60);

    // True from the question until the installation has ended (asking, yes without the permit yet, installing). The viewer's input does not reach the machine meanwhile (DeskGate): the supporter must not
    // be able to click "Erlauben" in the person's dialog himself, nor confirm the administrator question that follows. The person at the PC is not held back - only what comes from the viewer.
    public bool InputPaused
    {
        get
        {
            lock (_gate)
            {
                return _current is not null;
            }
        }
    }

    public static bool TakesEvent(string op) => op is DeskOps.OfferPermanent or DeskOps.Permit or DeskOps.PermanentCancel;

    public async Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        var session = frame.Text("session");
        var id = frame.Text("offer");
        if (string.IsNullOrWhiteSpace(session) || session.Length > 128 || string.IsNullOrWhiteSpace(id) || id.Length > 64)
        {
            return;
        }

        switch (frame.Op)
        {
            case DeskOps.OfferPermanent:
                if (_isAccepted(session))
                {
                    await AskAsync(session, id, Clean(frame.Text("supporter"), "?"), Clean(frame.Text("server"), "?"), send);
                }

                break;
            case DeskOps.PermanentCancel:
                CancelOffer(session, id);
                break;
            case DeskOps.Permit:
                await PermitAsync(session, id, frame.Text("permit"), frame.Data?["expiresIn"] is JsonValue seconds && seconds.TryGetValue<int>(out var left) ? left : 600, send);
                break;
        }
    }

    // The session ended (desk.bye, the connection broke): a question that is open closes. An installation that runs goes on - its permit is the server's to refuse when it comes.
    public void SessionEnded(string? session)
    {
        Offer? asking;
        lock (_gate)
        {
            asking = _current is { Allowed: false } current && (session is null || current.Session == session) ? current : null;
            if (asking is not null)
            {
                _current = null;
            }
        }

        if (asking is not null)
        {
            asking.Cancel.Cancel();
            Set(DeskPermanentStep.Idle, null);
        }
    }

    private async Task AskAsync(string session, string id, string supporter, string server, Func<AgentFrame, Task> send)
    {
        Offer offer;
        lock (_gate)
        {
            if (_current is not null)
            {
                // One question at a time: a second one is not asked.
                return;
            }

            offer = new Offer(session, id, supporter, server);
            _current = offer;
        }

        Set(DeskPermanentStep.Asking, supporter);
        _ = Task.Run(async () =>
        {
            var allow = false;
            try
            {
                offer.Replaces = Replaces();
                allow = await _confirm(new DeskPermanentRequest(supporter, server, offer.Cancel.Token, offer.Replaces));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A dialog that fails is no yes.
                AgentLog.Write("The question about permanent access failed: " + exception.Message);
            }

            bool stillAsked;
            lock (_gate)
            {
                // A yes that comes after the question was withdrawn (the supporter left) is no yes: the server has dropped the offer, and a permit would not follow.
                stillAsked = ReferenceEquals(_current, offer) && !offer.Cancel.IsCancellationRequested;
                if (stillAsked && allow)
                {
                    offer.Allowed = true;
                }
                else if (ReferenceEquals(_current, offer))
                {
                    _current = null;
                }
            }

            if (!stillAsked)
            {
                return;
            }

            if (!allow)
            {
                Set(DeskPermanentStep.Idle, null);
            }

            try
            {
                await send(Frame(DeskOps.PermanentReply, new DeskPermanentReply(session, id, allow)));
                if (allow)
                {
                    _ = LetGoWithoutPermitAsync(offer);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
                // The connection is gone: the server has nothing to answer and the permit will not come.
                lock (_gate)
                {
                    if (ReferenceEquals(_current, offer))
                    {
                        _current = null;
                    }
                }

                Set(DeskPermanentStep.Idle, null);
            }
        });

        await Task.CompletedTask;
    }

    // What a device that is on this PC already would lose (null: nothing). A failing look is no reason to withhold the question - the setup refuses a replacement that nobody agreed to anyway.
    private string? Replaces()
    {
        try
        {
            return _replaces?.Invoke();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // A yes whose permit never comes (the server dropped the offer, the connection broke after the reply): the offer ends, the viewer's input flows again.
    private async Task LetGoWithoutPermitAsync(Offer offer)
    {
        await Task.Delay(PermitWait);
        lock (_gate)
        {
            if (!ReferenceEquals(_current, offer) || offer.PermitTaken)
            {
                return;
            }

            _current = null;
        }

        Set(DeskPermanentStep.Idle, null);
    }

    private void CancelOffer(string session, string id)
    {
        Offer? cancelled = null;
        lock (_gate)
        {
            if (_current is { Allowed: false } current && current.Session == session && current.Id == id)
            {
                cancelled = current;
                _current = null;
            }
        }

        if (cancelled is not null)
        {
            cancelled.Cancel.Cancel();
            Set(DeskPermanentStep.Idle, null);
        }
    }

    // The permit: only for the offer the person said yes to, once.
    private async Task PermitAsync(string session, string id, string? permit, int expiresIn, Func<AgentFrame, Task> send)
    {
        if (string.IsNullOrWhiteSpace(permit) || !permit.StartsWith(DeskApi.PermitPrefix, StringComparison.Ordinal) || permit.Length > 100)
        {
            // Not a permit.
            return;
        }

        Offer? offer;
        lock (_gate)
        {
            offer = _current is { Allowed: true, PermitTaken: false } current && current.Session == session && current.Id == id ? current : null;
            if (offer is not null)
            {
                offer.PermitTaken = true;
            }
        }

        if (offer is null)
        {
            // Nobody asked for this, or the person did not say yes to it: no installation, whatever the server sends.
            return;
        }

        Set(DeskPermanentStep.Installing, offer.Supporter);
        _ = Task.Run(async () =>
        {
            DeskPermanentResult result;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(offer.Cancel.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(expiresIn, 30, 900)));
                result = await _install(new DeskPermanentGrant(permit, offer.Supporter, offer.Server, expiresIn, offer.Replaces), limit.Token);
            }
            catch (OperationCanceledException)
            {
                result = new DeskPermanentResult(false, DeskPermanentResult.InstallFailed, "Die Einrichtung wurde nicht rechtzeitig fertig.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AgentLog.Write("Permanent access: the installation failed: " + exception.Message);
                result = new DeskPermanentResult(false, DeskPermanentResult.InstallFailed, exception.Message);
            }

            lock (_gate)
            {
                if (ReferenceEquals(_current, offer))
                {
                    _current = null;
                }
            }

            Result = result;
            Set(result.Ok ? DeskPermanentStep.Done : DeskPermanentStep.Failed, result.Ok ? offer.Supporter : null);
            try
            {
                await send(Frame(DeskOps.PermitResult, new DeskPermitResult(session, id, result.Ok, result.Ok ? null : result.Reason ?? DeskPermanentResult.InstallFailed)));
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
                // the session is gone: the person sees the result in the window
            }
        });

        await Task.CompletedTask;
    }

    private void Set(DeskPermanentStep step, string? supporter)
    {
        Step = step;
        Supporter = supporter;
        Changed?.Invoke();
    }

    // What a supporter or a server calls itself is shown on the person's screen: no control characters, no line breaks, no format characters (U+202E reverses text), 60 characters.
    public static string Clean(string? text, string fallback)
    {
        var clean = new string((text ?? "").Where(character => !char.IsControl(character) && char.GetUnicodeCategory(character) is not System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        if (clean.Length > 60)
        {
            clean = clean[..60].Trim();
        }

        return clean.Length == 0 ? fallback : clean;
    }

    private static AgentFrame Frame<T>(string op, T message) => new() { Kind = "evt", Op = op, Data = JsonSerializer.SerializeToNode(message, DeskApi.Json)!.AsObject() };
}
