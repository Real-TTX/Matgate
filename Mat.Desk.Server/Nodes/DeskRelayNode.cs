using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// What a relay node is told about itself (AddDeskRelayNode).
public sealed class DeskRelayNodeOptions
{
    // Its name as the coordinator knows it ("server1"); the tickets name it.
    public string Name { get; set; } = "";

    // The base of its sockets as a viewer and a host reach it ("wss://server1.desk.matcloud.info"). Read at every heartbeat: no heartbeat goes out while it is empty.
    public string PublicAddress { get; set; } = "";

    // The coordinator ("https://desk.matcloud.info") and the node's key there (DeskServerOptions.NodeKeys names it with this node's Name).
    public Uri? Coordinator { get; set; }

    public string NodeKey { get; set; } = "";

    // The public key of the tickets (base64url, raw 32 bytes); unset: the one the coordinator's heartbeat answer names.
    public string? PublicKey { get; set; }

    public Func<string> Version { get; set; } = () => "0";

    // How often it reports (DeskApi.NodeHeartbeatInterval); it also reports at once when a session opens or ends.
    public TimeSpan HeartbeatInterval { get; set; } = DeskApi.NodeHeartbeatInterval;

    // How often the end of a session is tried to be reported, and the pause between the tries.
    public int ReportTries { get; set; } = 4;

    public TimeSpan ReportPause { get; set; } = TimeSpan.FromSeconds(2);

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
}

// A relay node (step 13, docs/thixdesk-plan.md: "die eigentliche Verbindung über ein Forward, damit ich später mehrere Nodes einbauen kann"): it serves "/r/{session}" and nothing
// else. The host of a session connects there with its ticket and speaks the agent wire as on /api/desk/attach (its hello first); the viewer connects with its ticket and the query of
// the screen. Either may come first and waits for the other until the tickets run out. Then the session runs with the very relay of the coordinator (DeskRelay.ServeViewerAsync) -
// the handshake, the filters of the mode, the limit - on what the ticket says (the coordinator signed it) instead of a database. The node keeps its sessions in memory, tells the
// coordinator about them every HeartbeatInterval (and ends those the answer names), and reports each session's end.
public sealed class DeskRelayNode
{
    private readonly DeskRelayNodeOptions _options;
    private readonly IHttpClientFactory _http;
    private readonly ILogger _logger;
    private readonly DeskRegistry _registry;
    private readonly DeskRelay _relay;
    private readonly DeskTicketGate _gate;
    // A session the coordinator ended before any of its sockets came is remembered this long (longer than a ticket lives).
    private static readonly TimeSpan ClosedKept = DeskApi.TicketLifetime * 2;

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _closed = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _soon = new(0, 1);
    private byte[]? _publicKey;

    public DeskRelayNode(DeskRelayNodeOptions options, IHttpClientFactory http, ILoggerFactory loggers)
    {
        _options = options;
        _http = http;
        _logger = loggers.CreateLogger("Matgate.Desk.Node");
        // The node holds no data: a registry and settings that keep nothing (one viewer at a time per host, the modes of the sessions), no journal (the coordinator's report is it).
        var store = new NullDeskStore();
        _registry = new DeskRegistry(store, options.Clock);
        _relay = new DeskRelay(_registry, new DeskSettingsStore(store), new NullDeskAudit(), new DeskServerOptions { DefaultName = options.Name }, loggers.CreateLogger<DeskRelay>());
        _gate = new DeskTicketGate(options.Name, () => _publicKey, options.Clock);
        if (options.PublicKey is { Length: > 0 } key)
        {
            _publicKey = Base64Url.DecodeFromChars(key.Trim());
        }
    }

    // The sessions it runs or waits for right now.
    public int Count => _slots.Count;

    // GET /r/{session}. A ticket that does not count gets 401 and nothing else.
    public async Task ServeAsync(HttpContext context, string session)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (_gate.Take(DeskEndpoints.TicketOf(context.Request), session, DeskTicketRoles.Host, DeskTicketRoles.Viewer) is not { } ticket)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        DeskScreenRequest? request = null;
        if (ticket.Role == DeskTicketRoles.Viewer && (request = DeskEndpoints.ScreenRequest(context.Request.Query, session, ticket.Mode)) is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (_closed.ContainsKey(session))
        {
            // The coordinator gave the session up before this socket came: the viewer is told so (as for a host that went away), the host is refused.
            if (ticket.Role == DeskTicketRoles.Viewer)
            {
                using var gone = await context.WebSockets.AcceptWebSocketAsync();
                await DeskSockets.DenyAsync(gone, session, DeskDeniedReasons.Gone);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var slot = _slots.GetOrAdd(session, _ => new Slot(session, ticket, _options.Clock()));
        if (_closed.ContainsKey(session))
        {
            // Close ran between the check above and GetOrAdd and found no slot: this one is given up as well, so the socket does not wait until its ticket runs out.
            slot.Cancel();
        }

        if (!slot.Take(ticket.Role))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (ticket.Role == DeskTicketRoles.Host)
        {
            // What the node knows of the PC (its name, whether it knows "view") is the host's ticket's; the viewer's carries none of it.
            slot.HostTicket = ticket;
            await ServeHostAsync(context, slot);
        }
        else
        {
            await ServeViewerAsync(context, slot, ticket, request!);
        }
    }

    // The heartbeat: what runs here, sent to the coordinator; the answer's sessions to end are ended. False when the coordinator could not be reached (or refused).
    public async Task<bool> HeartbeatAsync(CancellationToken cancellationToken)
    {
        if (_options.Coordinator is null || _options.PublicAddress.Length == 0)
        {
            return false;
        }

        var modes = _registry.ActiveSessions().Where(active => active.Session is not null).GroupBy(active => active.Session!).ToDictionary(group => group.Key, group => group.First().Mode);
        var sessions = _slots.Values
            .Select(slot => new NodeSession(slot.Session, slot.Ticket.DeskId, slot.HostTicket?.HostName ?? "", slot.Started, slot.Until, slot.Ticket.Anonymous, slot.Bytes, slot.State)
            {
                Mode = modes.GetValueOrDefault(slot.Session),
            })
            .ToList();
        var beat = new NodeHeartbeat(_options.Name, _options.PublicAddress.TrimEnd('/'), _options.Version(), sessions);
        try
        {
            using var client = _http.CreateClient("desk-node");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.Coordinator, DeskApi.NodeHeartbeatPath)) { Content = JsonContent.Create(beat, options: DeskApi.Json) };
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _options.NodeKey);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("The coordinator refused the heartbeat of desk node {Name}: {Status}.", _options.Name, (int)response.StatusCode);
                return false;
            }

            var answer = await response.Content.ReadFromJsonAsync<NodeHeartbeatAnswer>(DeskApi.Json, cancellationToken);
            if (answer is null)
            {
                return false;
            }

            if (_options.PublicKey is not { Length: > 0 } && answer.PublicKey is { Length: > 0 } key)
            {
                try
                {
                    Volatile.Write(ref _publicKey, Base64Url.DecodeFromChars(key));
                }
                catch (FormatException)
                {
                }
            }

            foreach (var session in answer.Close ?? [])
            {
                Close(session, ScreenEnded.Admin);
            }

            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            _logger.LogWarning("Desk node {Name} could not reach its coordinator: {Message}", _options.Name, exception.Message);
            return false;
        }
    }

    // The heartbeat loop waits for this or its interval, whichever comes first.
    internal async Task WaitForNextHeartbeatAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _soon.WaitAsync(_options.HeartbeatInterval, cancellationToken);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Ends a session (the coordinator's "Beenden"): a running one tells the viewer screen.ended with the reason (and is cut off should its end not come within a few grace
    // times); one that waits for its second socket lets the first go.
    public void Close(string session, string reason)
    {
        // The coordinator gave the session up: a socket that comes for it later (the host could not open its leg - desk.relayFailed - and the viewer is still on its way, or one side
        // waited and was let go) is let go at once instead of waiting until its ticket runs out. Kept no longer than a ticket could still count.
        var now = _options.Clock();
        foreach (var old in _closed.Where(entry => now - entry.Value > ClosedKept))
        {
            _closed.TryRemove(old);
        }

        _closed[session] = now;
        if (_slots.TryGetValue(session, out var slot))
        {
            slot.Stop.Request(reason);
            slot.Cancel(_relay.CloseGrace * 4);
        }
    }

    private void HeartbeatSoon()
    {
        try
        {
            if (_soon.CurrentCount == 0)
            {
                _soon.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
    }

    // The host's leg: an agent connection for this one session. It stays until the session ends (or the viewer never comes).
    private async Task ServeHostAsync(HttpContext context, Slot slot)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        AgentLink link;
        try
        {
            link = await AgentLink.AttachAsync(socket, _logger, context.RequestAborted);
        }
        catch (Exception exception) when (exception is TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            slot.Cancel();
            Forget(slot);
            return;
        }

        slot.Host.TrySetResult(link);
        HeartbeatSoon();
        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, slot.Cancelled);
            var left = slot.Ticket.Expires - _options.Clock();
            try
            {
                // The viewer must come while the tickets count; once it did, the leg lives as long as the session.
                await slot.ViewerCame.Task.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, waiting.Token);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                Forget(slot);
                return;
            }

            await Task.WhenAny(slot.Ended.Task, link.Completion).WaitAsync(context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await link.CloseAsync(TimeSpan.FromSeconds(3));
        }
    }

    // The viewer's leg: once the host is there, the session runs here with the coordinator's relay.
    private async Task ServeViewerAsync(HttpContext context, Slot slot, DeskTicket ticket, DeskScreenRequest request)
    {
        using var raw = await context.WebSockets.AcceptWebSocketAsync();
        var socket = new CountingWebSocket(raw, slot.Count);
        AgentLink link;
        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, slot.Cancelled);
            var left = ticket.Expires - _options.Clock();
            link = await slot.Host.Task.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, waiting.Token);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            // The host never came (or the session was ended before it did).
            Forget(slot);
            await DeskSockets.DenyAsync(socket, slot.Session, DeskDeniedReasons.Gone);
            return;
        }

        slot.ViewerCame.TrySetResult();
        slot.State = "open";
        HeartbeatSoon();
        var host = slot.HostTicket ?? ticket;
        var target = new DeskTarget(ticket.DeskId, host.HostName, "quick", link, InviteOwnerId: null, WatchOnly: false, SupportsViewMode: host.HostViewMode);
        var viewer = new DeskViewer(Guid.Empty, ticket.Viewer, ticket.Viewer, ticket.Address);
        // The coordinator's end (Close) ends the relay with its reason; should that not come to an end, the relay is cut off.
        using var running = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, slot.Running);
        try
        {
            await _relay.ServeViewerAsync(socket, viewer, target, request, new DeskSessionTerms
            {
                Server = ticket.Server,
                Anonymous = ticket.Anonymous,
                Limit = ticket.Limit > 0 ? TimeSpan.FromSeconds(ticket.Limit) : null,
                Node = _options.Name,
                Stop = slot.Stop,
                Journal = false,
                Clock = _options.Clock,
                Accepted = until => slot.Until = until,
                Finished = entry => _ = ReportAsync(new NodeSessionReport(
                    _options.Name,
                    slot.Session,
                    ticket.DeskId,
                    entry.Started,
                    entry.Ended ?? _options.Clock(),
                    entry.EndReason ?? "closed",
                    entry.Outcome,
                    slot.Bytes,
                    ticket.Anonymous,
                    entry.Mode ?? "",
                    ticket.Address)),
            }, running.Token);
        }
        finally
        {
            slot.Ended.TrySetResult();
            Forget(slot);
        }
    }

    private void Forget(Slot slot)
    {
        if (_slots.TryRemove(new KeyValuePair<string, Slot>(slot.Session, slot)))
        {
            HeartbeatSoon();
        }
    }

    // The end of a session, to the coordinator - a few tries; a heartbeat that no longer lists the session frees the host there anyway.
    private async Task ReportAsync(NodeSessionReport report)
    {
        if (_options.Coordinator is null)
        {
            return;
        }

        for (var attempt = 1; attempt <= Math.Max(1, _options.ReportTries); attempt++)
        {
            try
            {
                using var client = _http.CreateClient("desk-node");
                client.Timeout = TimeSpan.FromSeconds(10);
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.Coordinator, DeskApi.NodeReportPath)) { Content = JsonContent.Create(report, options: DeskApi.Json) };
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _options.NodeKey);
                using var response = await client.SendAsync(request);
                // A refusal (a wrong key, a bad report) does not get better with trying again.
                if (response.IsSuccessStatusCode || (int)response.StatusCode is >= 400 and < 500)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning("Desk node {Name} could not report session {Session} (try {Attempt}): {Message}", _options.Name, report.Session, attempt, exception.Message);
            }

            await Task.Delay(_options.ReportPause);
        }
    }

    // One session on the node: the ticket that opened it, its two sides, how it stands.
    private sealed class Slot(string session, DeskTicket ticket, DateTimeOffset started)
    {
        private readonly CancellationTokenSource _cancel = new();
        private readonly CancellationTokenSource _running = new();
        private volatile DeskTicket? _hostTicket;
        private int _host;
        private int _viewer;
        private long _bytes;
        private long _until;

        public string Session { get; } = session;

        // The ticket that opened the slot (either side's).
        public DeskTicket Ticket { get; } = ticket;

        // The host's ticket once the host came.
        public DeskTicket? HostTicket
        {
            get => _hostTicket;
            set => _hostTicket = value;
        }

        public DateTimeOffset Started { get; } = started;

        public TaskCompletionSource<AgentLink> Host { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ViewerCame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DeskSessionStop Stop { get; } = new();

        // Cancelled when the coordinator ends the session: what waits for the other side gives up.
        public CancellationToken Cancelled => _cancel.Token;

        // Cancelled a while after that: a relay that has not ended by then is cut off.
        public CancellationToken Running => _running.Token;

        public volatile string State = "waiting";

        public long Bytes => Interlocked.Read(ref _bytes);

        public DateTimeOffset? Until
        {
            get => Interlocked.Read(ref _until) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
            set => Interlocked.Exchange(ref _until, value?.UtcTicks ?? 0);
        }

        // Each side comes once.
        public bool Take(string role) => role == DeskTicketRoles.Host ? Interlocked.Exchange(ref _host, 1) == 0 : Interlocked.Exchange(ref _viewer, 1) == 0;

        public void Count(long bytes) => Interlocked.Add(ref _bytes, bytes);

        public void Cancel()
        {
            try
            {
                _cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // Cancel, and the running relay after "grace".
        public void Cancel(TimeSpan grace)
        {
            Cancel();
            try
            {
                _running.CancelAfter(grace);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}

// The node's heartbeat (DeskRelayNode.HeartbeatAsync): right after the start, every interval, and at once when a session opens or ends.
public sealed class DeskRelayNodeHeartbeat(DeskRelayNode node) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await node.HeartbeatAsync(stoppingToken);
                await node.WaitForNextHeartbeatAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

public static class DeskRelayNodeEndpoints
{
    // The services of a relay node: the node and its heartbeat. Needs nothing else of the desk side (no store, no people).
    public static IServiceCollection AddDeskRelayNode(this IServiceCollection services, Action<DeskRelayNodeOptions> configure)
    {
        var options = new DeskRelayNodeOptions();
        configure(options);
        services.AddSingleton(options);
        services.AddHttpClient();
        services.TryAddSingleton<DeskRelayNode>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DeskRelayNodeHeartbeat>());
        return services;
    }

    // GET /r/{session} (WebSocket, the ticket as "Authorization: Bearer" or query "ticket"); needs app.UseWebSockets(). Health is the host program's.
    public static IEndpointRouteBuilder MapDeskRelayNode(this IEndpointRouteBuilder app)
    {
        app.Map("/r/{session}", (string session, HttpContext context, DeskRelayNode node) => node.ServeAsync(context, session)).AllowAnonymous();
        return app;
    }
}

// The store of a node: it keeps nothing.
internal sealed class NullDeskStore : IDeskStore
{
    public IReadOnlyList<DeskInvite> LoadInvites() => [];

    public void SaveInvites(IReadOnlyList<DeskInvite> invites)
    {
    }

    public IReadOnlyDictionary<Guid, string> LoadDeviceIds() => new Dictionary<Guid, string>();

    public void SaveDeviceIds(IReadOnlyDictionary<Guid, string> ids)
    {
    }

    public DeskSettings LoadSettings() => new();

    public void SaveSettings(DeskSettings settings)
    {
    }

    public IReadOnlyList<AppDevice> LoadAppDevices() => [];

    public void SaveAppDevices(IReadOnlyList<AppDevice> devices)
    {
    }
}

internal sealed class NullDeskAudit : IDeskAudit
{
    public void Record(DeskLogEntry entry)
    {
    }

    public IReadOnlyList<DeskLogEntry> Recent(int count) => [];
}
