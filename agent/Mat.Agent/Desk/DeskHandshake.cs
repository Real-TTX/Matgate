using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// What the person at the machine is asked when somebody wants to see it ("Max Mustermann from Support Schmoldt IT wants to look at your screen" / "... to control your PC").
// `Cancelled` fires when the question has become pointless - the viewer left, the connection broke, the time ran out - so a dialog can close itself.
// Mode (step 10): what the viewer wants - DeskModes.View (watch only) or DeskModes.Control; the question names it. Kind: the first question of a session, or - while it runs in "view" -
// the viewer's request for control (the question then says "wants to control now", the answer is no unless the person says yes, and it runs out after DeskHandshake.ControlRequestTimeout).
public sealed record DeskRequest(string Viewer, string Server, bool Invited, CancellationToken Cancelled)
{
    public string Mode { get; init; } = DeskModes.Control;

    public DeskRequestKind Kind { get; init; } = DeskRequestKind.Access;

    // Step 13: the viewer has no account (an anonymous connection). Viewer is then always DeskApi.AnonymousViewer - never a name the viewer chose -, the password was asked, and the window
    // says "ANONYME VERBINDUNG" / "ANONYMOUS CONNECTION" in its own words.
    public bool Anonymous { get; init; }

    // How long the session may run once the person says yes (an anonymous one: at most DeskApi.AnonymousLimit); null = no limit. The host ends it itself when the time is up.
    public TimeSpan? Limit { get; init; }
}

// A session that had been let in is over (DeskHandshake.AcceptedEnded): which one, why - "closed" (the viewer left, the person ended it, the connection broke) or ScreenEnded.TimeLimit (its time
// ran out) - and the connection it ran on (step 13: the attach socket or a relay leg), where the end is to be told.
public sealed record DeskSessionEnd(string Session, string Reason, Func<AgentFrame, Task>? Send);

public enum DeskRequestKind
{
    // Somebody wants to look at (Mode "view") or control (Mode "control") this machine.
    Access,

    // The viewer, who is watching, asks to control now (Mode is "control").
    ControlRequest,
}

// The session password of a desk host: six characters a person can read aloud and type - no 0, O, 1, I, l.
public static class SessionPassword
{
    public const int Length = 6;

    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    public static string Generate()
    {
        var characters = new char[Length];
        for (var index = 0; index < characters.Length; index++)
        {
            characters[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return new string(characters);
    }
}

// The host's side of the handshake of the Desk-API v1 (docs/thixdesk-plan.md): a viewer says hello (desk.hello), the host asks for the password
// (desk.auth) and checks it - the server never knows it -, asks the person at the machine (the callback), and says yes or no (desk.accepted /
// desk.denied). Without a yes, no picture and no input get through (DeskGate asks IsAccepted).
//
//  - A viewer whose invitation the host started with (inviteOwner in desk.hello, set by the server) needs no password. The question stays - always.
//  - A wrong password: three tries, then desk.denied "password" and no new session for 30 seconds.
//  - One viewer at a time: another one is told "busy".
//  - desk.bye (the viewer left, the server gave up waiting) and a lost connection end the question or the session.
//  - An anonymous viewer (step 13, desk.hello "anonymous" - only the server or a relay node sets it), on a host whose program opted in (AllowAnonymous; any other host refuses it
//    as "declined"): always the password (an "inviteOwner" does not count), the viewer's name is always DeskApi.AnonymousViewer, and the session ends by itself "limit" seconds after
//    the yes (at most DeskApi.AnonymousLimit): desk.accepted says until when, the screen says screen.ended "time_limit".
//  - A session belongs to the connection its hello came on (step 13: the attach socket or a relay leg): everything of it goes out there, and only there its password and its requests count.
//  - The mode (step 10): desk.hello says whether the viewer wants to watch ("view") or control; the question to the person names it and desk.accepted carries it. In "view" the host drops
//    whatever would reach the machine (DeskGate asks IsViewOnly). The viewer may then ask for control (desk.requestControl): the person is asked again (default no, runs out after
//    ControlRequestTimeout, no new question for a while after a no) and desk.mode answers. The person may take control back at any time (RevokeControlAsync): desk.mode "revoked", the session stays.
public sealed class DeskHandshake
{
    public const int MaxTries = 3;

    public static readonly TimeSpan Lock = TimeSpan.FromSeconds(30);

    private const int MaxSessionLength = 64;
    private const int MaxPasswordLength = 100;
    private const int MaxNameLength = 80;

    private enum Step
    {
        Password,
        Question,
        Accepted,
    }

    // The reason of an end that is not the time limit (the word ScreenPlugin has always said in screen.ended).
    public const string EndClosed = "closed";

    // A limited session's time is checked at least this often (a PC that slept does not stretch it).
    private static readonly TimeSpan LimitCheck = TimeSpan.FromSeconds(30);

    private sealed class Pending(string session, string viewer, string server, bool invited, string mode, bool anonymous, TimeSpan? limit, Func<AgentFrame, Task> send)
    {
        // The mode the viewer asked for, and - once accepted - the mode the session runs in (it changes with a granted request and with RevokeControlAsync).
        public string Mode { get; set; } = mode;

        // A request for control is being asked right now / not asked again before this time.
        public bool ControlAsking { get; set; }

        public DateTimeOffset ControlPausedUntil { get; set; } = DateTimeOffset.MinValue;

        public CancellationTokenSource? ControlCancel { get; set; }

        public string Session { get; } = session;

        public string Viewer { get; } = viewer;

        public string Server { get; } = server;

        public bool Invited { get; } = invited;

        // Step 13: no account; how long the session may run after the yes, and - once accepted - until when.
        public bool Anonymous { get; } = anonymous;

        public TimeSpan? Limit { get; } = limit;

        public DateTimeOffset? Until { get; set; }

        // The connection the hello came on: everything of this session goes out there.
        public Func<AgentFrame, Task> Send { get; } = send;

        public Step Step { get; set; } = Step.Password;

        public int Tries { get; set; }

        public CancellationTokenSource Cancel { get; } = new();
    }

    private readonly object _gate = new();
    private readonly Func<DeskRequest, Task<bool>> _confirm;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _newPassword;
    private Pending? _current;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;
    private string _password;

    public DeskHandshake(Func<DeskRequest, Task<bool>> confirm, Func<DateTimeOffset>? clock = null, Func<string>? newPassword = null)
    {
        _confirm = confirm;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _newPassword = newPassword ?? SessionPassword.Generate;
        _password = _newPassword();
    }

    // How long the person has to answer a request for control, and how long a no (or no answer) silences the next request - the viewer is told "declined" at once meanwhile.
    public TimeSpan ControlRequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ControlRefusedPause { get; init; } = TimeSpan.FromSeconds(10);

    // How the host waits for a limited session's time (step 13); tests give their own.
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    // Step 13: whether this host takes anonymous viewers at all - the program sets it once its window shows DeskRequest.Anonymous ("ANONYME VERBINDUNG"), ViewerAnonymous and SessionUntil.
    // Only then does the host say so (DeskGate: deskFeatures "anonymous"); a hello with "anonymous" that comes anyway (a server or node that does not keep to it) is refused as "declined",
    // and the person is never asked without the label.
    public bool AllowAnonymous { get; init; }

    // Something about the state changed (a new password, a viewer asking, a session over): a window shows it.
    public event Action? Changed;

    // Told when a session that had been accepted ends (the screen has to stop): which, why, and on which connection it ran.
    public Func<DeskSessionEnd, Task>? AcceptedEnded { get; set; }

    // A session is over on this host, whatever step it had reached - also a hello that was turned away (busy, locked) and a no (step 13: its relay leg closes). Any thread.
    public event Action<string>? Ended;

    public string Password
    {
        get
        {
            lock (_gate)
            {
                return _password;
            }
        }
    }

    // Who is asking or watching right now, or null.
    public string? Viewer
    {
        get
        {
            lock (_gate)
            {
                return _current?.Viewer;
            }
        }
    }

    // The mode of the viewer who is asking or has been let in: DeskModes.View or DeskModes.Control; null when nobody. During a session it is the mode that counts right now.
    public string? ViewerMode
    {
        get
        {
            lock (_gate)
            {
                return _current?.Mode;
            }
        }
    }

    // Step 13: the viewer who is asking or watching has no account (DeskRequest.Anonymous).
    public bool ViewerAnonymous
    {
        get
        {
            lock (_gate)
            {
                return _current is { Anonymous: true };
            }
        }
    }

    // When the session that was let in ends by itself (an anonymous one); null when nobody was let in or the session has no limit.
    public DateTimeOffset? SessionUntil
    {
        get
        {
            lock (_gate)
            {
                return _current is { Step: Step.Accepted } current ? current.Until : null;
            }
        }
    }

    // Whether this session (asking or let in) is an anonymous one.
    public bool IsAnonymous(string? session)
    {
        lock (_gate)
        {
            return _current is { Anonymous: true } current && current.Session == session;
        }
    }

    // The connection this session (asking or let in) came on - where everything of it goes out -, or null when it is not the current one.
    public Func<AgentFrame, Task>? SenderOf(string? session)
    {
        lock (_gate)
        {
            return _current is { } current && current.Session == session ? current.Send : null;
        }
    }

    // A request for control of the accepted session is being asked right now.
    public bool ControlRequested
    {
        get
        {
            lock (_gate)
            {
                return _current is { ControlAsking: true };
            }
        }
    }

    // Whether the session of this id is accepted and only watches: nothing it sends reaches the machine (DeskGate).
    public bool IsViewOnly(string? session)
    {
        lock (_gate)
        {
            return _current is { Step: Step.Accepted } current && current.Session == session && current.Mode == DeskModes.View;
        }
    }

    // Whether somebody has been let in and is watching.
    public bool HasSession
    {
        get
        {
            lock (_gate)
            {
                return _current is { Step: Step.Accepted };
            }
        }
    }

    // The session of the viewer who was let in and is watching, or null.
    public string? AcceptedSession
    {
        get
        {
            lock (_gate)
            {
                return _current is { Step: Step.Accepted } current ? current.Session : null;
            }
        }
    }

    // A new password ("roll the dice"): the one before no longer opens anything. A session that is open stays.
    public string NewPassword()
    {
        string password;
        lock (_gate)
        {
            password = _password = _newPassword();
        }

        Changed?.Invoke();
        return password;
    }

    // Whether the person at the machine said yes to this session - and it has not ended.
    public bool IsAccepted(string? session)
    {
        lock (_gate)
        {
            return _current is { Step: Step.Accepted } current && current.Session == session;
        }
    }

    // The same, for what came on this connection: a session's screen and input count only on the connection it came on (step 13: a relay leg's session is not steered over the attach socket).
    public bool IsAccepted(string? session, Func<AgentFrame, Task> send)
    {
        lock (_gate)
        {
            return _current is { Step: Step.Accepted } current && current.Session == session && Equals(current.Send, send);
        }
    }

    public static bool TakesEvent(string op) => op.StartsWith(DeskOps.Prefix, StringComparison.Ordinal);

    // An event of the viewer (through the server). Returns quickly: the question to the person goes its own way.
    public async Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        var session = frame.Text("session");
        if (string.IsNullOrWhiteSpace(session) || session.Length > MaxSessionLength)
        {
            return;
        }

        switch (frame.Op)
        {
            case DeskOps.Hello:
                await HelloAsync(frame, session, send);
                break;
            case DeskOps.Password:
                await PasswordAsync(frame, session, send);
                break;
            case DeskOps.RequestControl:
                ControlRequest(session, send);
                break;
            case DeskOps.Bye:
                // From either connection: the server may end a session that runs on a relay leg over the attach socket (an administrator, the node is gone).
                await EndAsync(session, EndClosed);
                break;
        }
    }

    // Nobody is asking or watching any more (the program stops, the person ends the session).
    public async Task AbortAsync()
    {
        Pending? current;
        lock (_gate)
        {
            current = _current;
        }

        if (current is not null)
        {
            await EndAsync(current, EndClosed);
        }
    }

    // A connection is gone: the session that came on it ends - one on another connection (step 13: a relay leg while the attach socket drops, or the other way round) goes on.
    public async Task AbortAsync(Func<AgentFrame, Task> send)
    {
        Pending? current;
        lock (_gate)
        {
            current = _current is { } pending && Equals(pending.Send, send) ? pending : null;
        }

        if (current is not null)
        {
            await EndAsync(current, EndClosed);
        }
    }

    private async Task HelloAsync(AgentFrame frame, string session, Func<AgentFrame, Task> send)
    {
        Pending? pending = null;
        string? refused = null;
        lock (_gate)
        {
            if (_current is { } existing)
            {
                if (existing.Session == session)
                {
                    // The same viewer greeting twice: nothing new.
                    return;
                }

                refused = DeskDeniedReasons.Busy;
            }
            else if (_clock() < _lockedUntil)
            {
                // Three wrong passwords, and the lock is not over: not even a try.
                refused = DeskDeniedReasons.Password;
            }
            else if (frame.Bool("anonymous") && !AllowAnonymous)
            {
                // Step 13: this program does not show an anonymous connection as one - nobody is asked about it.
                refused = DeskDeniedReasons.Declined;
            }
            else
            {
                // Step 13: an anonymous viewer is never invited (the password is always asked), never named by itself, and limited.
                var anonymous = frame.Bool("anonymous");
                pending = new Pending(
                    session,
                    anonymous ? DeskApi.AnonymousViewer : Clean(frame.Text("viewer"), "?"),
                    Clean(frame.Text("server"), "?"),
                    !anonymous && frame.Bool("inviteOwner"),
                    DeskModes.Normalize(ModeOf(frame)),
                    anonymous,
                    anonymous ? LimitOf(frame) : null,
                    send);
                _current = pending;
            }
        }

        if (pending is null)
        {
            // Told after the answer is out (a relay leg closes on Ended).
            try
            {
                await send(Denied(session, refused!));
            }
            finally
            {
                Ended?.Invoke(session);
            }

            return;
        }

        Changed?.Invoke();
        if (pending.Invited)
        {
            // The supporter made the invitation this program was started with: no password - the question stays.
            Ask(pending, send);
        }
        else
        {
            await send(Auth(session, MaxTries));
        }
    }

    private async Task PasswordAsync(AgentFrame frame, string session, Func<AgentFrame, Task> send)
    {
        var offered = frame.Text("password") ?? "";
        Pending pending;
        var right = false;
        var tries = 0;
        var locked = false;
        lock (_gate)
        {
            if (_current is not { Step: Step.Password } current || current.Session != session || !Equals(current.Send, send) || offered.Length > MaxPasswordLength)
            {
                return;
            }

            pending = current;
            right = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(offered), Encoding.UTF8.GetBytes(_password));
            if (!right)
            {
                tries = ++pending.Tries;
                if (tries >= MaxTries)
                {
                    locked = true;
                    _lockedUntil = _clock() + Lock;
                    _current = null;
                }
            }
        }

        if (right)
        {
            Ask(pending, send);
        }
        else if (locked)
        {
            pending.Cancel.Cancel();
            try
            {
                await send(Denied(session, DeskDeniedReasons.Password));
            }
            finally
            {
                Ended?.Invoke(session);
            }

            Changed?.Invoke();
        }
        else
        {
            await send(Auth(session, MaxTries - tries));
        }
    }

    // The question to the person at the machine, on its own task: the connection goes on reading meanwhile (a "bye" must get through).
    private void Ask(Pending pending, Func<AgentFrame, Task> send)
    {
        lock (_gate)
        {
            pending.Step = Step.Question;
        }

        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            var yes = false;
            try
            {
                yes = await _confirm(new DeskRequest(pending.Viewer, pending.Server, pending.Invited, pending.Cancel.Token) { Mode = pending.Mode, Anonymous = pending.Anonymous, Limit = pending.Limit });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A question that cannot be asked is a no.
            }

            lock (_gate)
            {
                if (!ReferenceEquals(_current, pending) || pending.Cancel.IsCancellationRequested)
                {
                    // The viewer left (or the connection broke) while the person thought about it.
                    return;
                }

                if (yes)
                {
                    pending.Step = Step.Accepted;
                    // Step 13: the time of a limited session runs from the yes.
                    pending.Until = _clock() + pending.Limit;
                }
                else
                {
                    _current = null;
                }
            }

            try
            {
                await send(yes ? Accepted(pending.Session, pending.Mode, pending.Until) : Denied(pending.Session, DeskDeniedReasons.Declined));
                if (yes && pending.Until is { } until)
                {
                    _ = EndAtLimitAsync(pending, until);
                }
            }
            catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                await EndAsync(pending, EndClosed);
            }

            if (!yes)
            {
                // After the "no" is out (a relay leg closes on Ended).
                Ended?.Invoke(pending.Session);
            }

            Changed?.Invoke();
        });
    }

    // Step 13: the host holds a limited session to its time itself - also when the server or the node would not. The screen then says screen.ended "time_limit", and the viewer has to connect anew
    // (the password and the question again).
    private async Task EndAtLimitAsync(Pending pending, DateTimeOffset until)
    {
        try
        {
            for (var left = until - _clock(); left > TimeSpan.Zero; left = until - _clock())
            {
                await Delay(left < LimitCheck ? left : LimitCheck, pending.Cancel.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The session ended before its time.
            return;
        }

        try
        {
            await EndAsync(pending, ScreenEnded.TimeLimit);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Nobody awaits this task: what went wrong is written down, the session is over anyway.
            AgentLog.Write("Ending a session after its time limit failed: " + exception.Message);
        }
    }

    // How long an anonymous session may run: what the server says, never longer than DeskApi.AnonymousLimit; nothing (or nonsense) = the whole limit.
    private static TimeSpan LimitOf(AgentFrame frame)
    {
        var most = (int)DeskApi.AnonymousLimit.TotalSeconds;
        var seconds = frame.Int("limit");
        return TimeSpan.FromSeconds(seconds is > 0 ? Math.Min(seconds, most) : most);
    }

    // The viewer of the session in "view" asks for control. The person is asked (on its own task, like the first question); nobody is asked while another request is open or shortly after a no.
    private void ControlRequest(string session, Func<AgentFrame, Task> send)
    {
        Pending pending;
        bool refuse;
        lock (_gate)
        {
            if (_current is not { Step: Step.Accepted } current || current.Session != session || !Equals(current.Send, send))
            {
                return;
            }

            if (current.Mode == DeskModes.Control || current.ControlAsking)
            {
                // Already control (the viewer missed it): said again. An open question is not asked twice.
                if (current.Mode == DeskModes.Control)
                {
                    _ = SendQuietAsync(send, ModeChanged(session, DeskModes.Control, DeskModeReasons.Granted));
                }

                return;
            }

            pending = current;
            refuse = _clock() < current.ControlPausedUntil;
            if (!refuse)
            {
                current.ControlAsking = true;
                current.ControlCancel = CancellationTokenSource.CreateLinkedTokenSource(current.Cancel.Token);
            }
        }

        if (refuse)
        {
            _ = SendQuietAsync(send, ModeChanged(session, DeskModes.View, DeskModeReasons.Declined));
            return;
        }

        Changed?.Invoke();
        var asking = pending.ControlCancel!;
        _ = Task.Run(async () =>
        {
            var yes = false;
            var timedOut = false;
            try
            {
                var question = Task.Run(() => _confirm(new DeskRequest(pending.Viewer, pending.Server, pending.Invited, asking.Token)
                {
                    Mode = DeskModes.Control,
                    Kind = DeskRequestKind.ControlRequest,
                    Anonymous = pending.Anonymous,
                    Limit = pending.Limit,
                }));
                var finished = await Task.WhenAny(question, Task.Delay(ControlRequestTimeout, asking.Token));
                if (finished == question)
                {
                    yes = await question;
                }
                else
                {
                    timedOut = !asking.IsCancellationRequested;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A question that cannot be asked is a no (and a viewer that is gone cancelled it).
            }
            finally
            {
                // The dialog closes itself: the answer is in, the time is up, or the viewer left.
                try
                {
                    asking.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            string? reason = null;
            lock (_gate)
            {
                if (!ReferenceEquals(_current, pending) || pending.Cancel.IsCancellationRequested)
                {
                    return;
                }

                pending.ControlAsking = false;
                if (yes && pending.Mode == DeskModes.View)
                {
                    pending.Mode = DeskModes.Control;
                    reason = DeskModeReasons.Granted;
                }
                else
                {
                    pending.ControlPausedUntil = _clock() + ControlRefusedPause;
                    reason = timedOut ? DeskModeReasons.Timeout : DeskModeReasons.Declined;
                }
            }

            await SendQuietAsync(send, ModeChanged(pending.Session, reason == DeskModeReasons.Granted ? DeskModes.Control : DeskModes.View, reason));
            Changed?.Invoke();
        });
    }

    // The person at the machine takes control back (the session stays, as "view"): what the viewer sends from now on is dropped, anything that was held (a key, a mouse button) is
    // released (ControlRevoked), the viewer is told "revoked". An open request for control is withdrawn. False when the session was not in control.
    public async Task<bool> RevokeControlAsync()
    {
        Pending pending;
        lock (_gate)
        {
            if (_current is not { Step: Step.Accepted, Mode: DeskModes.Control } current)
            {
                return false;
            }

            pending = current;
            pending.Mode = DeskModes.View;
            pending.ControlPausedUntil = DateTimeOffset.MinValue;
        }

        if (ControlRevoked is { } revoked)
        {
            await revoked(pending.Session);
        }

        // On the connection the session runs on (step 13: a relay leg's session hears it there, not on the attach socket).
        await SendQuietAsync(pending.Send, ModeChanged(pending.Session, DeskModes.View, DeskModeReasons.Revoked));

        Changed?.Invoke();
        return true;
    }

    // The mode of the accepted session went from control to view: what the viewer still held down on the machine is let go (DeskGate).
    public Func<string, Task>? ControlRevoked { get; set; }

    private static async Task SendQuietAsync(Func<AgentFrame, Task> send, AgentFrame frame)
    {
        try
        {
            await send(frame);
        }
        catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection is gone: the session ends with it.
        }
    }

    // The viewer left, or the connection went: the question is withdrawn, an open session stops.
    private async Task EndAsync(string session, string reason)
    {
        Pending? current;
        lock (_gate)
        {
            current = _current is { } pending && pending.Session == session ? pending : null;
        }

        if (current is not null)
        {
            await EndAsync(current, reason);
        }
    }

    // Only this one: a timer or a connection of an earlier session must not end the next one.
    private async Task EndAsync(Pending pending, string reason)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, pending))
            {
                return;
            }

            _current = null;
        }

        pending.Cancel.Cancel();
        if (pending.Step == Step.Accepted && AcceptedEnded is { } stop)
        {
            await stop(new DeskSessionEnd(pending.Session, reason, pending.Send));
        }

        Ended?.Invoke(pending.Session);
        Changed?.Invoke();
    }

    private static string Clean(string? value, string fallback)
    {
        var text = new string((value ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (text.Length > MaxNameLength)
        {
            text = text[..MaxNameLength].Trim();
        }

        return text.Length == 0 ? fallback : text;
    }

    private static AgentFrame Message<T>(string op, T message) =>
        new() { Kind = "evt", Op = op, Data = JsonSerializer.SerializeToNode(message, DeskApi.Json)!.AsObject() };

    private static AgentFrame Auth(string session, int triesLeft) =>
        Message(DeskOps.Auth, new DeskAuth(session, PasswordRequired: true) { AttemptsLeft = triesLeft });

    private static AgentFrame Accepted(string session, string mode, DateTimeOffset? until) => Message(DeskOps.Accepted, new DeskAccepted(session, mode) { Until = until });

    private static AgentFrame ModeChanged(string session, string mode, string reason) => Message(DeskOps.Mode, new DeskModeChanged(session, mode, reason));

    private static string? ModeOf(AgentFrame frame) => frame.Data?["mode"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static AgentFrame Denied(string session, string reason) => Message(DeskOps.Denied, new DeskDenied(session, reason));
}
