using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

public enum DeskState
{
    // Not started, or asking the server for an ID.
    Starting,

    // Connected: the ID and the password can be told to the supporter.
    Online,

    // The connection broke; the ID is kept for two minutes, and the host tries again.
    Reconnecting,

    // The server will not have this host (QuickDesk is off, an invitation is needed or wrong): see Problem.
    Failed,

    Stopped,
}

// What a desk host needs to know.
public sealed class DeskHostOptions
{
    // The server ("https://desk.example.com"). https, or http for a server on this machine (tests, a local Matgate).
    public required Uri Server { get; init; }

    // The question to the person at the machine (see DeskHandshake). Required: nobody is let in without one.
    public required Func<DeskRequest, Task<bool>> Confirm { get; init; }

    // The name the supporter sees for this machine.
    public string Name { get; init; } = Environment.MachineName;

    public string Version { get; init; } = "";

    // The code of an invitation (from the name of the QuickDesk file), or null.
    public string? Invite { get; init; }

    // What the host shows of the machine: by default the screen, as it is (Mat.Agent's ScreenPlugin).
    public IAgentScreen? Screen { get; init; }

    // How the first retry is spaced; it doubles up to 15 seconds.
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public Func<DateTimeOffset>? Clock { get; init; }

    public Func<string>? NewPassword { get; init; }

    public HttpMessageHandler? HttpHandler { get; init; }

    public Action<string>? Log { get; init; }

    // What a viewer may do beyond looking and steering until the person at the machine says otherwise (DeskHost.Policy): the clipboard, the
    // machine's sound, and receiving files into the Downloads folder. All on by default - every use of them is shown (DeskHost.Notice).
    public bool AllowClipboard { get; init; } = true;

    public bool AllowFiles { get; init; } = true;

    public bool AllowAudio { get; init; } = true;

    // Where received files go; by default the person's Downloads folder (DeskFiles.DownloadsFolder). Tests give a folder of their own.
    public Func<string>? DownloadsFolder { get; init; }

    // The fixed Desk-ID of this PC (step 10, docs/thixdesk-plan.md): the host sends the key of this PC for this server (PcKey.Compute) with its registration, and a server with the feature
    // "pcid" gives it the same id every time (kept 90 days without use) - no file is written for that. Off: a random id that is gone with the connection, as before.
    public bool UsePcKey { get; init; } = true;

    // Where the key comes from; by default PcKey.Compute(server) (the machine id of this PC). Tests give their own; null from it = no key.
    public Func<Uri, string?>? PcKeyProvider { get; init; }

    // How long the person has to answer a request for control, and how long a no silences the next one (DeskHandshake).
    public TimeSpan ControlRequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ControlRefusedPause { get; init; } = TimeSpan.FromSeconds(10);

    // Step 11 B, "Dauerhafter Zugriff aus QuickDesk": the program offers it only when it has both. ConfirmPermanent is the question to the person at the PC when a supporter offers it (a dialog of its
    // own, default "No"; DeskPermanentRequest says who, which server); InstallPermanent runs the installer after their yes - with the permit the server then gives (Matgate.Agent.Install.PermanentInstaller is
    // the shared way, with the question for administrator rights) - and says how it ended. Nothing happens without the person's yes, and the host never offers it by itself.
    public Func<DeskPermanentRequest, Task<bool>>? ConfirmPermanent { get; init; }

    public Func<DeskPermanentGrant, CancellationToken, Task<DeskPermanentResult>>? InstallPermanent { get; init; }

    // What a device that is set up on this PC already is, asked when the question is shown (DeskPermanentRequest.Replaces); null from it = nothing. By default the installed agent is asked
    // (Matgate.Agent.Install.DeskReplacement.ExistingDescription: its status pipe). Tests give their own.
    public Func<string?>? ReplacesProvider { get; init; }

    // Step 13: how the host waits for the time of a limited (anonymous) session - it ends the session itself when Clock says the time is up. Tests give their own.
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    // Step 13: how long opening a relay leg may take (then desk.relayFailed), and how long a leg that is open waits for its session's hello (the viewer's ticket is good for
    // DeskApi.TicketLifetime) before it closes again.
    public TimeSpan RelayConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan RelayWait { get; init; } = DeskApi.TicketLifetime + TimeSpan.FromSeconds(30);

    // Step 13: the program takes anonymous viewers (a viewer without an account, sent by a server that allows it). Set it only once the window shows such a connection as one:
    // DeskRequest.Anonymous in the question ("ANONYME VERBINDUNG" / "ANONYMOUS CONNECTION"), DeskHost.ViewerAnonymous while it runs, and the countdown to DeskHost.SessionUntil. Off: the
    // host does not say it can (deskFeatures "anonymous"), a server sends it no anonymous viewer, and one that comes anyway is refused without asking the person.
    public bool AllowAnonymous { get; init; }
}

// A machine that shares its screen with a supporter through a desk server (QuickDesk, ThixDesk "share this PC"): it asks the server for an ID
// (POST /api/desk/quick), connects outwards (/api/desk/attach, no port is opened), and shows its ID and its password. A viewer is let in only
// through the handshake (DeskHandshake). When the connection breaks, the host connects again with the same token - for two minutes the ID is
// still its own; after that, or when the server has forgotten it, it asks for a new one.
//
// Step 13, relay nodes: the server may put a session on a relay node (desk.relay on the attach socket, DeskRelayOrder). The host then opens a second socket - the session's relay leg -
// at the node's address with the ticket of the order, says its agent hello there as on /api/desk/attach, and serves that one session on it: the node speaks the server's part (desk.hello,
// screen.open ...). Everything of the session goes out on the leg, nothing on the attach socket. The leg closes when its session ends; the attach socket dropping meanwhile does not end
// the session, the leg closing ends only its session. A leg that cannot be opened (bad address, node not reachable within RelayConnectTimeout, ticket refused) is told to the server
// with desk.relayFailed - on the attach socket the host has at that moment (it may have connected again while it tried the node), not necessarily the one the order came on.
public sealed class DeskHost
{
    private const string Local = "localhost";

    // The reasons of desk.relayFailed: the order was not one to follow (an address that is not wss, or ws on this machine), the node could not be reached, it refused the ticket.
    public const string RelayBadOrder = "bad_order";
    public const string RelayUnreachable = "unreachable";
    public const string RelayRefused = "refused";

    private static readonly TimeSpan RelayCloseWait = TimeSpan.FromSeconds(5);

    // How long desk.relayFailed waits for an attach socket when there is none (the host is connecting again), and how often it looks.
    private static readonly TimeSpan RelayFailedWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RelayFailedLook = TimeSpan.FromMilliseconds(100);

    private readonly DeskHostOptions _options;
    private readonly DeskHandshake _handshake;
    private readonly IAgentPlugin _plugin;
    private readonly Func<DateTimeOffset> _clock;
    private string? _token;
    private TimeSpan _idleLifetime = TimeSpan.FromMinutes(2);
    private DateTimeOffset _lastOnline;
    private readonly IAgentScreen _screen;
    // The relay legs that are open or opening, by session; RunAsync's token ends them all.
    private readonly ConcurrentDictionary<string, RelayLeg> _legs = new();
    private CancellationToken _running;
    // The sender of the attach socket that is open right now (its hello is out), or null between two.
    private Func<AgentFrame, Task>? _attach;

    public DeskHost(DeskHostOptions options)
    {
        CheckServer(options.Server);
        _options = options;
        _clock = options.Clock ?? (() => DateTimeOffset.UtcNow);
        _handshake = new DeskHandshake(options.Confirm, _clock, options.NewPassword)
        {
            ControlRequestTimeout = options.ControlRequestTimeout,
            ControlRefusedPause = options.ControlRefusedPause,
            Delay = options.Delay ?? Task.Delay,
            AllowAnonymous = options.AllowAnonymous,
        };
        _handshake.Changed += () => Changed?.Invoke();
        // A session is over: its relay leg (if it has one) closes.
        _handshake.Ended += session =>
        {
            if (_legs.TryGetValue(session, out var leg))
            {
                leg.Over.TrySetResult();
            }
        };
        var screen = options.Screen ?? new Screen.ScreenPlugin(new AgentCoreConfig { Name = options.Name });
        _screen = screen;
        // The notice on the PC (the program's frame and bar) goes around the monitor shown: Changed when that changes.
        screen.ViewedMonitorChanged += () => Changed?.Invoke();
        Policy = new DeskPolicy(options.AllowClipboard, options.AllowFiles, options.AllowAudio);
        if (options is { ConfirmPermanent: { } confirmPermanent, InstallPermanent: { } installPermanent })
        {
            Permanent = new DeskPermanentHost(confirmPermanent, installPermanent, _handshake.IsAccepted, options.ReplacesProvider ?? Matgate.Agent.Install.DeskReplacement.ExistingDescription);
            Permanent.Changed += () => Changed?.Invoke();
        }

        _plugin = new DeskGate(new ScreenAgentPlugin(screen), _handshake, Policy, new DeskFiles(options.DownloadsFolder), notice => Notice?.Invoke(notice), Permanent, RelayAsync);
    }

    // What the person at the machine lets a viewer do (the clipboard, the sound, files): changeable at any time, also while somebody watches.
    public DeskPolicy Policy { get; }

    // Step 11 B: permanent access offered by the supporter (null when the program does not offer the feature). Its Step/Supporter/Result are for the window.
    public DeskPermanentHost? Permanent { get; }

    // A viewer used the clipboard or the sound, or sent a file (any thread). The host shows it to the person; nothing of it happens unnoticed.
    public event Action<DeskNotice>? Notice;

    // The state, the ID or the password changed - or the monitor the viewer sees (ViewedMonitor).
    public event Action? Changed;

    // The monitor the viewer sees right now (device name and place on the desktop, in physical pixels; Overlay.OverlayLayout takes it as `captured`); null while nobody looks or
    // before the first picture. Changed is raised when it changes - the host lays its notice out again then.
    public (string Name, int Left, int Top, int Width, int Height)? ViewedMonitor => _screen.ViewedMonitor;

    public DeskState State { get; private set; } = DeskState.Starting;

    // "123456789" (DeskApi.FormatId makes "123 456 789"); null until the server has given one.
    public string? DeskId { get; private set; }

    public string Password => _handshake.Password;

    // Who is asking or watching, or null.
    public string? Viewer => _handshake.Viewer;

    // What the viewer who is asking or watching wants / has: DeskModes.View (it only looks) or DeskModes.Control; null when nobody. During a session this is the mode that counts right now.
    public string? ViewerMode => _handshake.ViewerMode;

    // Whether the viewer has been let in (the screen is shared).
    public bool HasSession => _handshake.HasSession;

    // The viewer has asked for control and the person at the machine is being asked (a window shows the question; see DeskRequest.Kind).
    public bool ControlRequested => _handshake.ControlRequested;

    // Step 13: the viewer who is asking or watching has no account - the window says "ANONYME VERBINDUNG" / "ANONYMOUS CONNECTION" (Changed is raised when it changes).
    public bool ViewerAnonymous => _handshake.ViewerAnonymous;

    // Step 13: when the open session ends by itself (an anonymous one, DeskApi.AnonymousLimit after the yes); null while nobody watches or the session has no limit. The window counts down
    // to it on its own ticker; Changed is raised when it is set and when it goes.
    public DateTimeOffset? SessionUntil => _handshake.SessionUntil;

    // The id is this PC's fixed one (the server gave it for the key; it stays for the next start while the PC is used at least every KeptDays days). False: a random id.
    public bool IdIsFixed { get; private set; }

    public int? IdKeptDays { get; private set; }

    // The PC's fixed id is held by another connection right now - another program of this PC (QuickDesk and ThixDesk at once), the installed agent, another Windows user of the same PC, or a
    // connection the server has not yet noticed to be dead: this start got a random id that is gone with the connection (IdIsFixed is false). The UI says so ("the fixed ID is busy").
    // The next registration (a new token) asks for the fixed id again.
    public bool FixedIdBusy { get; private set; }

    // Why the state is Failed: the server's own word - "quickdesk_off", "invite_required", "invite_unknown" - or a sentence.
    public string? Problem { get; private set; }

    // A new password; the one before opens nothing any more.
    public string NewPassword() => _handshake.NewPassword();

    // The person at the machine takes control back ("Nur noch ansehen lassen"): the viewer's input is dropped from now on, what it held down is released, it is told "revoked"; the session stays.
    // False when the session was not in control.
    public Task<bool> RevokeControlAsync() => _handshake.RevokeControlAsync();

    // The person at the machine ends the session that is open (the red bar's "Beenden"): the screen stops, the viewer hears screen.ended, and this host stays online, free for the next one.
    public Task EndSessionAsync() => _handshake.AbortAsync();

    // The address a server is allowed to have: https, or http for this machine only (a password-less channel to anything else is no channel).
    public static void CheckServer(Uri server)
    {
        var local = server.IsLoopback || server.Host.Equals(Local, StringComparison.OrdinalIgnoreCase);
        if (!server.IsAbsoluteUri || !((server.Scheme == Uri.UriSchemeHttps) || (server.Scheme == Uri.UriSchemeHttp && local)) || !string.IsNullOrEmpty(server.UserInfo))
        {
            throw new ArgumentException("A desk server is reached over https (http only on this machine).", nameof(server));
        }
    }

    // Step 13: the address of a session's relay leg as the server orders it, or null when it is not one to connect to: wss (ws only on this machine), no user info, ending in the session's
    // RelayPath ("/r/<session>").
    public static Uri? RelayAddress(string? relay, string session)
    {
        if (!Uri.TryCreate(relay, UriKind.Absolute, out var address))
        {
            return null;
        }

        var local = address.IsLoopback || address.Host.Equals(Local, StringComparison.OrdinalIgnoreCase);
        var secure = address.Scheme == Uri.UriSchemeWss || (address.Scheme == Uri.UriSchemeWs && local);
        var shaped = address.AbsolutePath.EndsWith(DeskApi.RelayPath(session), StringComparison.Ordinal) && address.Fragment.Length == 0;
        return secure && shaped && string.IsNullOrEmpty(address.UserInfo) ? address : null;
    }

    // Runs until cancelled (or until the server turns this host away for good: State Failed).
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(_options.HttpHandler ?? new SocketsHttpHandler(), disposeHandler: _options.HttpHandler is null)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _running = cancellationToken;
        var delay = _options.RetryDelay;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_token is null)
                {
                    SetState(DeskState.Starting);
                    var registered = await RegisterAsync(http, cancellationToken);
                    if (registered == Registration.Refused)
                    {
                        SetState(DeskState.Failed);
                        return;
                    }

                    if (registered == Registration.Retry)
                    {
                        await Task.Delay(delay, cancellationToken);
                        delay = Next(delay);
                        continue;
                    }
                }

                var connected = await ConnectAsync(cancellationToken);
                if (connected)
                {
                    delay = _options.RetryDelay;
                }

                if (_token is not null && _clock() - _lastOnline >= _idleLifetime)
                {
                    // The ID has run out on the server: a new one.
                    Forget();
                }

                if (_token is not null)
                {
                    SetState(DeskState.Reconnecting);
                }

                await Task.Delay(delay, cancellationToken);
                delay = Next(delay);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await _handshake.AbortAsync();
            await StopRelayLegsAsync();
            SetState(State == DeskState.Failed ? DeskState.Failed : DeskState.Stopped);
        }
    }

    // ---- relay legs (step 13)

    private sealed class RelayLeg(CancellationToken running)
    {
        // Ends the leg at once (the program stops, or a leg that does not close in time).
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(running);

        // The leg's session is over (or never began): the leg closes.
        public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool HelloSeen;

        public Task? Task { get; set; }
    }

    // desk.relay from the server: the leg is opened on its own task - the attach socket goes on reading meanwhile.
    private Task RelayAsync(DeskRelayOrder order)
    {
        var session = order.Session;
        if (session is not { Length: >= 8 and <= 64 } || !session.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
        {
            return Task.CompletedTask;
        }

        if (RelayAddress(order.Relay, session) is not { } address || order.Ticket is not { Length: > 0 } ticket || ticket.Length > DeskTicketText.MaxLength || ticket.Any(char.IsControl))
        {
            _options.Log?.Invoke($"The desk server's relay order for {session} is not one to follow.");
            // Not on the attach socket's reading: should that socket break just now, the report waits for the next one, which cannot come while this one is still reading.
            _ = Task.Run(() => RelayFailedAsync(session, RelayBadOrder), CancellationToken.None);
            return Task.CompletedTask;
        }

        var leg = new RelayLeg(_running);
        if (!_legs.TryAdd(session, leg))
        {
            // The same order twice: the leg is open already.
            leg.Stop.Dispose();
            return Task.CompletedTask;
        }

        leg.Task = Task.Run(() => RunRelayLegAsync(session, address, ticket, leg), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunRelayLegAsync(string session, Uri address, string ticket, RelayLeg leg)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(leg.Stop.Token);
                timeout.CancelAfter(_options.RelayConnectTimeout);
                await socket.ConnectAsync(address, timeout.Token);
            }
            catch (Exception exception) when (exception is WebSocketException or HttpRequestException or OperationCanceledException && !leg.Stop.IsCancellationRequested)
            {
                var refused = socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                _options.Log?.Invoke($"The relay node for {session} {(refused ? "refused the ticket" : "cannot be reached: " + exception.Message)}.");
                await RelayFailedAsync(session, refused ? RelayRefused : RelayUnreachable);
                return;
            }

            _options.Log?.Invoke($"Relay leg for {session} is open.");
            var plugin = new DeskRelayLegPlugin(_plugin, session, () => leg.HelloSeen = true);
            var running = new Connection(socket, new AgentCoreConfig { Name = _options.Name }, _options.Version, [plugin]).RunAsync(leg.Stop.Token);
            _ = CloseIfNeverBegunAsync(leg);
            await Task.WhenAny(running, leg.Over.Task);
            if (!running.IsCompleted)
            {
                // The session is over (what it had to say - screen.ended - is out): the leg closes, the node answers the close; one that does not is cut.
                await CloseQuietlyAsync(socket);
                if (await Task.WhenAny(running, Task.Delay(RelayCloseWait, CancellationToken.None)) != running)
                {
                    leg.Stop.Cancel();
                }

                await running;
            }

            await CloseQuietlyAsync(socket);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _legs.TryRemove(KeyValuePair.Create(session, leg));
            leg.Stop.Cancel();
            leg.Stop.Dispose();
            socket.Dispose();
        }
    }

    // A leg whose session never says hello (the viewer did not come; the node gave the session to nobody) does not stay open.
    private async Task CloseIfNeverBegunAsync(RelayLeg leg)
    {
        try
        {
            await Task.Delay(_options.RelayWait, leg.Stop.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        if (!leg.HelloSeen)
        {
            leg.Over.TrySetResult();
        }
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RelayCloseWait);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session ended", timeout.Token);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Gone already.
        }
    }

    // desk.relayFailed goes out on the attach socket that is open now - the one the order came on may have broken meanwhile (the network flapped, which is often why the node was not
    // reached), and the server hears it on whichever attach socket the host has. Between two attach sockets it waits a little for the next one; when none comes (or the program stops),
    // the server frees the host itself once the session's ticket has run out.
    private async Task RelayFailedAsync(string session, string reason)
    {
        var data = JsonSerializer.SerializeToNode(new DeskRelayFailed(session, reason), DeskApi.Json)!.AsObject();
        var deadline = DateTime.UtcNow + RelayFailedWait;
        Func<AgentFrame, Task>? tried = null;
        while (!_running.IsCancellationRequested)
        {
            if (Volatile.Read(ref _attach) is { } attach && !ReferenceEquals(attach, tried))
            {
                try
                {
                    await attach(new AgentFrame { Kind = "evt", Op = DeskOps.RelayFailed, Data = data.DeepClone().AsObject() });
                    return;
                }
                catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // That attach socket broke just now: the next one.
                    tried = attach;
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                _options.Log?.Invoke($"desk.relayFailed for {session} could not be told: no connection to the desk server.");
                return;
            }

            try
            {
                await Task.Delay(RelayFailedLook, _running);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task StopRelayLegsAsync()
    {
        var legs = _legs.Values.ToList();
        foreach (var leg in legs)
        {
            leg.Over.TrySetResult();
        }

        try
        {
            await Task.WhenAll(legs.Select(leg => leg.Task ?? Task.CompletedTask)).WaitAsync(RelayCloseWait * 2);
        }
        catch (TimeoutException)
        {
        }
    }

    private enum Registration
    {
        Done,
        Retry,
        Refused,
    }

    private async Task<Registration> RegisterAsync(HttpClient http, CancellationToken cancellationToken, bool withKey = true)
    {
        try
        {
            var pcKey = withKey ? PcKeyForServer() : null;
            var request = new QuickRequest(_options.Name, OsName(), _options.Version, _options.Invite, pcKey);
            using var response = await http.PostAsJsonAsync(Url(DeskApi.QuickPath, https: true), request, DeskApi.Json, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var quick = await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json, cancellationToken)
                    ?? throw new InvalidDataException("The server's answer is empty.");
                _token = quick.AttachToken;
                _idleLifetime = TimeSpan.FromSeconds(Math.Clamp(quick.ExpiresIfIdle, 10, 3600));
                _lastOnline = _clock();
                DeskId = quick.DeskId;
                IdIsFixed = quick.PcId;
                IdKeptDays = quick.KeptDays;
                FixedIdBusy = !withKey;
                Problem = null;
                Changed?.Invoke();
                return Registration.Done;
            }

            var error = await ReadErrorAsync(response, cancellationToken);
            _options.Log?.Invoke($"The desk server said {(int)response.StatusCode} {error}.");
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                Problem = error ?? "forbidden";
                return Registration.Refused;
            }

            // 409 id_in_use: this PC's id is connected right now - another program of the same PC (QuickDesk and ThixDesk at once, the installed agent), another user of the same PC (a terminal
            // server) or a connection the server has not yet noticed to be dead. Waiting would leave the person with no id at all: this start takes a random one (as before the fixed ids),
            // FixedIdBusy says so, and the UI tells the person in words.
            if (response.StatusCode == HttpStatusCode.Conflict && withKey && pcKey is not null)
            {
                return await RegisterAsync(http, cancellationToken, withKey: false);
            }

            Problem = error;
            return Registration.Retry;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException && !cancellationToken.IsCancellationRequested)
        {
            _options.Log?.Invoke("The desk server cannot be reached: " + exception.Message);
            Problem = "unreachable";
            return Registration.Retry;
        }
    }

    // True when the connection was made (and has ended since).
    private async Task<bool> ConnectAsync(CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(Url(DeskApi.AttachPath, https: false), timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
            {
                // The server does not know this token any more (its two minutes ran out, or it was restarted): a new ID.
                _options.Log?.Invoke("The desk server forgot this ID.");
                Forget();
            }
            else
            {
                _options.Log?.Invoke("The desk server cannot be reached: " + exception.Message);
            }

            return false;
        }

        _lastOnline = _clock();
        SetState(DeskState.Online);
        _options.Log?.Invoke($"Desk host {DeskId} is online.");
        Func<AgentFrame, Task>? mine = null;
        try
        {
            var connection = new Connection(socket, new AgentCoreConfig { Name = _options.Name }, _options.Version, [_plugin])
            {
                // From now on the host's own frames to the server (desk.relayFailed) go out on this socket.
                Opened = send => Volatile.Write(ref _attach, mine = send),
            };
            await connection.RunAsync(cancellationToken);
        }
        finally
        {
            if (mine is not null)
            {
                Interlocked.CompareExchange(ref _attach, null, mine);
            }

            _lastOnline = _clock();
        }

        return true;
    }

    private string? PcKeyForServer()
    {
        if (!_options.UsePcKey)
        {
            return null;
        }

        return _options.PcKeyProvider is { } provider ? provider(_options.Server) : PcKey.Compute(_options.Server);
    }

    private void Forget()
    {
        _token = null;
        DeskId = null;
        Changed?.Invoke();
    }

    private void SetState(DeskState state)
    {
        if (State != state)
        {
            State = state;
            Changed?.Invoke();
        }
    }

    private static TimeSpan Next(TimeSpan delay) => TimeSpan.FromSeconds(Math.Min(15, delay.TotalSeconds * 2));

    // The address of a way of the API: below the server's own path (a server may live under "/desk").
    private Uri Url(string path, bool https)
    {
        var server = _options.Server;
        var builder = new UriBuilder(server)
        {
            Path = server.AbsolutePath.TrimEnd('/') + path,
            Query = "",
        };
        if (!https)
        {
            builder.Scheme = server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        }

        return builder.Uri;
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(DeskApi.Json, cancellationToken);
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) ? error.GetString() : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static string OsName() => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
}
