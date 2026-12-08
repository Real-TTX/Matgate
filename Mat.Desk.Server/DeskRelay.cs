using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// Who looks (a signed-in user of an app) and at what (a connection to a host: a QuickDesk host that registered, or an installed
// agent), as the desk endpoint found them.
public sealed record DeskViewer(Guid UserId, string UserName, string DisplayName);

public sealed record DeskTarget(string DeskId, string HostName, string Kind, AgentLink Link, Guid? InviteOwnerId, bool WatchOnly);

// What the viewer asked for with its address: ?session=...&picture=tiles&quality=...
public sealed record DeskScreenRequest(string Session, string Picture, string Quality, string Resolution, int Monitor, int MaxWidth, int FitWidth, int FitHeight);

// The two sockets of a desk session: the host's (/api/desk/attach) and the viewer's (/app/api/desk/{id}/screen). The host is an agent
// connection like any other (AgentLink); the viewer speaks the screen wire of the browser's agent screen. In between the server passes the
// handshake on and does not look into it: the password is the host's to check, and so is asking the person at the machine. Only after
// the host said "desk.accepted" does the server open the screen - until then no input of the viewer reaches the host.
public sealed class DeskRelay(DeskRegistry registry, DeskSettingsStore settings, IDeskAudit audit, DeskServerOptions options, ILogger<DeskRelay> logger)
{
    private const string Accepted = "accepted";

    // A session password has six characters; whatever is much longer is no try at it.
    private const int MaxPasswordLength = 100;

    // A viewer that opens the socket must say hello within this; a person at the host has this long to answer.
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromMinutes(3);

    // After the server has closed its end, a viewer has this long to close its own before the socket is cut.
    public TimeSpan CloseGrace { get; init; } = TimeSpan.FromSeconds(3);

    // The host's socket: the host becomes an AgentLink, holds its id while the socket lives, and the id runs out two minutes after.
    public async Task ServeHostAsync(WebSocket socket, QuickHost host, CancellationToken cancellationToken)
    {
        AgentLink link;
        try
        {
            link = await AgentLink.AttachAsync(socket, logger, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return;
        }

        registry.Attach(host, link);
        logger.LogInformation("Desk host {DeskId} ({Name}, {Os}) is connected.", host.DeskId, host.Name, host.Os);
        try
        {
            await link.Completion.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            registry.Detach(host, link);
            link.Dispose();
        }
    }

    // The viewer's socket, to its end. Everything that happened goes to the journal once.
    public async Task ServeViewerAsync(WebSocket socket, DeskViewer viewer, DeskTarget target, DeskScreenRequest request, CancellationToken cancellationToken)
    {
        var entry = new DeskLogEntry
        {
            Started = DateTimeOffset.UtcNow,
            UserId = viewer.UserId,
            UserName = viewer.UserName,
            DeskId = target.DeskId,
            HostName = target.HostName,
            HostKind = target.Kind,
        };

        await using var queue = new ViewerQueue(socket);
        if (!registry.TryBeginViewer(target.DeskId))
        {
            queue.Post(Denied(request.Session, DeskDeniedReasons.Busy));
            entry.Outcome = DeskDeniedReasons.Busy;
            Finish(entry);
            return;
        }

        var link = target.Link;
        var decision = new Decision(queue);
        var opened = 0;
        var greeted = 0;
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var deadlines = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var listener = new HostListener(request.Session, queue, decision);
        link.ListenScreen(request.Session, listener);
        try
        {
            _ = HelloDeadlineAsync(() => Volatile.Read(ref greeted) == 1, queue, reading, deadlines.Token);
            _ = OpenWhenAcceptedAsync(link, request, queue, decision, reading, () => Interlocked.Exchange(ref opened, 1), cancellationToken);
            while (socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                AgentFrame? frame;
                try
                {
                    frame = await AgentWire.ReceiveAsync(socket, reading.Token);
                }
                catch (InvalidDataException)
                {
                    break;
                }

                if (frame is null)
                {
                    break;
                }

                if (frame.Kind != "evt")
                {
                    continue;
                }

                if (frame.Op == DeskOps.Hello && Interlocked.Exchange(ref greeted, 1) == 0)
                {
                    if (target.Kind == "device")
                    {
                        // An installed agent: the host program's own rights stand for the password and the question.
                        decision.TryDecide(Accepted, Message(DeskOps.Accepted, new DeskAccepted(request.Session)));
                    }
                    else
                    {
                        await link.SendEventAsync(DeskOps.Hello, ToData(new DeskHello(
                            request.Session,
                            viewer.DisplayName,
                            settings.Current.DisplayName is { Length: > 0 } name ? name : options.DefaultName,
                            target.InviteOwnerId == viewer.UserId,
                            request.Picture,
                            request.Quality)));
                        _ = AnswerDeadlineAsync(request.Session, decision, AnswerTimeout, deadlines.Token);
                    }

                    continue;
                }

                if (Volatile.Read(ref greeted) == 0)
                {
                    continue;
                }

                if (frame.Op == DeskOps.Password && target.Kind != "device" && !decision.IsDecided)
                {
                    if ((frame.Text("password") ?? "").Length > MaxPasswordLength)
                    {
                        continue;
                    }

                    // Whatever is in it is the host's to check - only the session is the server's.
                    await link.SendEventAsync(DeskOps.Password, new JsonObject { ["session"] = request.Session, ["password"] = frame.Text("password") ?? "" });
                    continue;
                }

                if (Volatile.Read(ref opened) == 1 && ScreenOps.Allowed(frame.Op, target.WatchOnly))
                {
                    // Whatever the viewer says, it speaks for its own session only.
                    var data = frame.Data ?? [];
                    data["session"] = request.Session;
                    await link.SendEventAsync(frame.Op, data, frame.Payload);
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or WebSocketException or OperationCanceledException or JsonException or InvalidDataException)
        {
            if (exception is InvalidOperationException)
            {
                queue.Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = exception.Message } });
            }
        }
        finally
        {
            deadlines.Cancel();
            link.StopListeningScreen(request.Session, listener);
            if (link.IsOpen)
            {
                try
                {
                    if (Volatile.Read(ref opened) == 1)
                    {
                        await link.SendEventAsync("screen.close", new JsonObject { ["session"] = request.Session });
                    }

                    if (target.Kind != "device")
                    {
                        await link.SendEventAsync(DeskOps.Bye, new JsonObject { ["session"] = request.Session });
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }

            registry.EndViewer(target.DeskId);
            entry.Outcome = decision.Result ?? "none";
            decision.TryDecide("none", null);
            Finish(entry);
        }
    }

    private void Finish(DeskLogEntry entry)
    {
        entry.Ended = DateTimeOffset.UtcNow;
        audit.Record(entry);
        logger.LogInformation("Desk session: {User} on {DeskId} ({Host}, {Kind}) from {Started:u} to {Ended:u}: {Outcome}.",
            entry.UserName, entry.DeskId, entry.HostName, entry.HostKind, entry.Started, entry.Ended, entry.Outcome);
    }

    // The answer of the host decides: accepted -> the screen opens; anything else ends the session after the viewer has been told.
    private async Task OpenWhenAcceptedAsync(AgentLink link, DeskScreenRequest request, ViewerQueue queue, Decision decision, CancellationTokenSource reading, Func<int> markOpen, CancellationToken cancellationToken)
    {
        var outcome = await decision.Outcome;
        if (outcome == "none")
        {
            // The viewer left before there was an answer: nothing to end.
            return;
        }

        if (outcome != Accepted)
        {
            await EndAsync(queue, reading);
            return;
        }

        try
        {
            if (!link.Hello.Plugins.Any(plugin => plugin.Kind == "screen"))
            {
                throw new InvalidOperationException("This host does not share its screen.");
            }

            var answer = await link.RequestAsync("screen.open", new JsonObject
            {
                ["session"] = request.Session,
                ["picture"] = request.Picture,
                ["monitor"] = request.Monitor,
                ["maxWidth"] = request.MaxWidth,
                ["quality"] = request.Quality,
                ["resolution"] = request.Resolution,
                ["fitWidth"] = request.FitWidth,
                ["fitHeight"] = request.FitHeight,
            }, cancellationToken: cancellationToken);
            markOpen();
            queue.Post(new AgentFrame { Kind = "evt", Op = "screen.ready", Data = answer.Data });
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
        {
            queue.Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = exception is InvalidOperationException ? exception.Message : "Cancelled." } });
            await EndAsync(queue, reading);
        }
    }

    // The server's side of the socket ends: what was posted goes out, the close frame follows, and the viewer answers it (which ends the read
    // loop). A viewer that does not is cut off after the grace time.
    private async Task EndAsync(ViewerQueue queue, CancellationTokenSource reading)
    {
        await queue.CloseAsync();
        try
        {
            await Task.Delay(CloseGrace, CancellationToken.None);
            reading.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // A viewer that never says hello is let go.
    private async Task HelloDeadlineAsync(Func<bool> greeted, ViewerQueue queue, CancellationTokenSource reading, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(HelloTimeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!greeted())
        {
            await EndAsync(queue, reading);
        }
    }

    // Nobody at the host answered in time.
    private static async Task AnswerDeadlineAsync(string session, Decision decision, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await decision.Outcome.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            decision.TryDecide(DeskDeniedReasons.Timeout, Denied(session, DeskDeniedReasons.Timeout));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static JsonObject ToData<T>(T message) => JsonSerializer.SerializeToNode(message, DeskApi.Json)!.AsObject();

    private static AgentFrame Message<T>(string op, T message) => new() { Kind = "evt", Op = op, Data = ToData(message) };

    private static AgentFrame Denied(string session, string reason) => Message(DeskOps.Denied, new DeskDenied(session, reason));

    // How a session was decided - once: what the viewer is told goes out first, then the outcome is set (the one who waits for it may close
    // the socket at once, and what was posted must be out before that).
    private sealed class Decision(ViewerQueue queue)
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<string> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Outcome => _outcome.Task;

        public bool IsDecided => _outcome.Task.IsCompleted;

        public string? Result => _outcome.Task.IsCompletedSuccessfully ? _outcome.Task.Result : null;

        public bool TryDecide(string outcome, AgentFrame? tell)
        {
            lock (_gate)
            {
                if (_outcome.Task.IsCompleted)
                {
                    return false;
                }

                if (tell is not null)
                {
                    queue.Post(tell);
                }

                _outcome.TrySetResult(outcome);
                return true;
            }
        }
    }

    // What the host says about this session: the handshake and, once accepted, the screen. The viewer sees the handshake as the host said it
    // (the server adds nothing); the host's picture is held back until it has said yes.
    private sealed class HostListener(string session, ViewerQueue queue, Decision decision) : IAgentScreenListener
    {
        public Task OnFrameAsync(AgentFrame frame)
        {
            switch (frame.Op)
            {
                case DeskOps.Auth:
                    if (!decision.IsDecided)
                    {
                        queue.Post(frame);
                    }

                    break;
                case DeskOps.Accepted:
                    decision.TryDecide(Accepted, frame);
                    break;
                case DeskOps.Denied:
                    var reason = frame.Text("reason");
                    reason = reason is DeskDeniedReasons.Password or DeskDeniedReasons.Declined or DeskDeniedReasons.Busy ? reason : DeskDeniedReasons.Declined;
                    decision.TryDecide(reason, Denied(session, reason));
                    break;
                default:
                    if (frame.Op.StartsWith("screen.", StringComparison.Ordinal) && decision.Result == Accepted)
                    {
                        queue.Post(frame);
                    }

                    break;
            }

            return Task.CompletedTask;
        }

        public Task OnClosedAsync()
        {
            if (!decision.TryDecide(DeskDeniedReasons.Gone, Denied(session, DeskDeniedReasons.Gone)))
            {
                // The host went away while the screen was on: the viewer is told, and its socket closes.
                queue.Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = "The connection to the host was lost." } });
                _ = queue.CloseAsync();
            }

            return Task.CompletedTask;
        }
    }

    // The viewer's side of a screen: frames are queued and sent by one writer, so a slow viewer holds up neither the host's connection nor
    // the host. If the queue grows, sound and pointer moves give way (as for the browser's screen).
    private sealed class ViewerQueue : IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly Channel<AgentFrame> _queue = Channel.CreateUnbounded<AgentFrame>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _writer;
        private int _queued;

        public ViewerQueue(WebSocket socket)
        {
            _socket = socket;
            _writer = Task.Run(WriteAsync);
        }

        public void Post(AgentFrame frame)
        {
            if (Volatile.Read(ref _queued) > 400 && frame.Op is "screen.audio" or "screen.pointer")
            {
                return;
            }

            Interlocked.Increment(ref _queued);
            _queue.Writer.TryWrite(frame);
        }

        private async Task WriteAsync()
        {
            await foreach (var frame in _queue.Reader.ReadAllAsync())
            {
                Interlocked.Decrement(ref _queued);
                if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                {
                    continue;
                }

                try
                {
                    await _socket.SendAsync(AgentWire.Encode(frame), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
                }
                catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException)
                {
                }
            }
        }

        // What is queued goes out, then the close frame. Does not wait for the viewer's answer to it (a viewer that never answers must not hold
        // the session up).
        public async Task CloseAsync()
        {
            _queue.Writer.TryComplete();
            await _writer;
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel.Token);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        public ValueTask DisposeAsync() => new(CloseAsync());
    }
}
