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
}

// A machine that shares its screen with a supporter through a desk server (QuickDesk, ThixDesk "share this PC"): it asks the server for an ID
// (POST /api/desk/quick), connects outwards (/api/desk/attach, no port is opened), and shows its ID and its password. A viewer is let in only
// through the handshake (DeskHandshake). When the connection breaks, the host connects again with the same token - for two minutes the ID is
// still its own; after that, or when the server has forgotten it, it asks for a new one.
public sealed class DeskHost
{
    private const string Local = "localhost";

    private readonly DeskHostOptions _options;
    private readonly DeskHandshake _handshake;
    private readonly IAgentPlugin _plugin;
    private readonly Func<DateTimeOffset> _clock;
    private string? _token;
    private TimeSpan _idleLifetime = TimeSpan.FromMinutes(2);
    private DateTimeOffset _lastOnline;
    private readonly IAgentScreen _screen;

    public DeskHost(DeskHostOptions options)
    {
        CheckServer(options.Server);
        _options = options;
        _clock = options.Clock ?? (() => DateTimeOffset.UtcNow);
        _handshake = new DeskHandshake(options.Confirm, _clock, options.NewPassword) { ControlRequestTimeout = options.ControlRequestTimeout, ControlRefusedPause = options.ControlRefusedPause };
        _handshake.Changed += () => Changed?.Invoke();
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

        _plugin = new DeskGate(new ScreenAgentPlugin(screen), _handshake, Policy, new DeskFiles(options.DownloadsFolder), notice => Notice?.Invoke(notice), Permanent);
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

    // Runs until cancelled (or until the server turns this host away for good: State Failed).
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(_options.HttpHandler ?? new SocketsHttpHandler(), disposeHandler: _options.HttpHandler is null)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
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
            SetState(State == DeskState.Failed ? DeskState.Failed : DeskState.Stopped);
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
        try
        {
            await new Connection(socket, new AgentCoreConfig { Name = _options.Name }, _options.Version, [_plugin]).RunAsync(cancellationToken);
        }
        finally
        {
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
