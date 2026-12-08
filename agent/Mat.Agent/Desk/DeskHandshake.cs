using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// What the person at the machine is asked when somebody wants to see it ("Max Mustermann from Support Schmoldt IT wants access").
// `Cancelled` fires when the question has become pointless - the viewer left, the connection broke - so a dialog can close itself.
public sealed record DeskRequest(string Viewer, string Server, bool Invited, CancellationToken Cancelled);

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

    private sealed class Pending(string session, string viewer, string server, bool invited)
    {
        public string Session { get; } = session;

        public string Viewer { get; } = viewer;

        public string Server { get; } = server;

        public bool Invited { get; } = invited;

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

    // Something about the state changed (a new password, a viewer asking, a session over): a window shows it.
    public event Action? Changed;

    // Told when a session that had been accepted ends (the screen has to stop).
    public Func<string, Task>? AcceptedEnded { get; set; }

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
            case DeskOps.Bye:
                await EndAsync(session);
                break;
        }
    }

    // The connection is gone: nobody is asking or watching any more.
    public async Task AbortAsync()
    {
        string? session;
        lock (_gate)
        {
            session = _current?.Session;
        }

        if (session is not null)
        {
            await EndAsync(session);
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
            else
            {
                pending = new Pending(session, Clean(frame.Text("viewer"), "?"), Clean(frame.Text("server"), "?"), frame.Bool("inviteOwner"));
                _current = pending;
            }
        }

        if (pending is null)
        {
            await send(Denied(session, refused!));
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
            if (_current is not { Step: Step.Password } current || current.Session != session || offered.Length > MaxPasswordLength)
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
            await send(Denied(session, DeskDeniedReasons.Password));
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
                yes = await _confirm(new DeskRequest(pending.Viewer, pending.Server, pending.Invited, pending.Cancel.Token));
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
                }
                else
                {
                    _current = null;
                }
            }

            try
            {
                await send(yes ? Accepted(pending.Session) : Denied(pending.Session, DeskDeniedReasons.Declined));
            }
            catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                await EndAsync(pending.Session);
            }

            Changed?.Invoke();
        });
    }

    // The viewer left, or the connection went: the question is withdrawn, an open session stops.
    private async Task EndAsync(string session)
    {
        Pending ended;
        lock (_gate)
        {
            if (_current is not { } current || current.Session != session)
            {
                return;
            }

            ended = current;
            _current = null;
        }

        ended.Cancel.Cancel();
        if (ended.Step == Step.Accepted && AcceptedEnded is { } stop)
        {
            await stop(session);
        }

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

    private static AgentFrame Accepted(string session) => Message(DeskOps.Accepted, new DeskAccepted(session));

    private static AgentFrame Denied(string session, string reason) => Message(DeskOps.Denied, new DeskDenied(session, reason));
}
