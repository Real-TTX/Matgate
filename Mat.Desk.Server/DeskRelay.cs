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
// Address (step 11): where the viewer came from, for the journal of permanent access.
public sealed record DeskViewer(Guid UserId, string UserName, string DisplayName, string Address = "");

// WatchOnly: the viewer may only watch whatever it asks for (its rights on the device). SupportsViewMode: the host can be asked for the mode "view" (a device always: the server
// holds it to it, and the agent too; a QuickDesk host when its program says so in its hello).
public sealed record DeskTarget(string DeskId, string HostName, string Kind, AgentLink Link, Guid? InviteOwnerId, bool WatchOnly, bool SupportsViewMode = true);

// What the viewer asked for with its address: ?session=...&picture=tiles&quality=...&mode=view. The mode in the viewer's desk.hello counts before the one here (a viewer that
// sends none and no mode here is a viewer from before the modes: control).
// Monitor: a negative one is none asked for (the host shows its primary monitor). SelfMark: the mark the viewer put into its window's title (ScreenFrames.SelfMark), "" for none.
public sealed record DeskScreenRequest(string Session, string Picture, string Quality, string Resolution, int Monitor, int MaxWidth, int FitWidth, int FitHeight, string Mode = DeskModes.Control, bool ModeGiven = false, string SelfMark = "");

// The two sockets of a desk session: the host's (/api/desk/attach) and the viewer's (/app/api/desk/{id}/screen). The host is an agent
// connection like any other (AgentLink); the viewer speaks the screen wire of the browser's agent screen. In between the server passes the
// handshake on and does not look into it: the password is the host's to check, and so is asking the person at the machine. Only after
// the host said "desk.accepted" does the server open the screen - until then no input of the viewer reaches the host.
public sealed class DeskRelay(DeskRegistry registry, DeskSettingsStore settings, IDeskAudit audit, DeskServerOptions options, ILogger<DeskRelay> logger, DeskPermanentAccess? permanent = null)
{
    private const string Accepted = "accepted";

    // A session password has six characters; whatever is much longer is no try at it.
    private const int MaxPasswordLength = 100;

    // A viewer that opens the socket must say hello within this; a person at the host has this long to answer.
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromMinutes(3);

    // After the server has closed its end, a viewer has this long to close its own before the socket is cut - and what is still queued for it this long to go out (a viewer that
    // stopped reading is cut off then, so the time limit and an administrator's end always end a session).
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

        if (!registry.Attach(host, link))
        {
            // Not the host registered for this id any more (a newer registration of the same PC replaced it, or its two minutes ran out): it must not hold a socket nobody uses.
            link.Dispose();
            return;
        }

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
    public Task ServeViewerAsync(WebSocket socket, DeskViewer viewer, DeskTarget target, DeskScreenRequest request, CancellationToken cancellationToken) =>
        ServeViewerAsync(socket, viewer, target, request, DeskSessionTerms.Default, cancellationToken);

    // The same with what the caller already knows about the session (step 13: an anonymous viewer, a session on a relay node - DeskSessionTerms).
    public async Task ServeViewerAsync(WebSocket socket, DeskViewer viewer, DeskTarget target, DeskScreenRequest request, DeskSessionTerms terms, CancellationToken cancellationToken)
    {
        var entry = new DeskLogEntry
        {
            Started = DateTimeOffset.UtcNow,
            UserId = viewer.UserId,
            UserName = viewer.UserName,
            DeskId = target.DeskId,
            HostName = target.HostName,
            HostKind = target.Kind,
            Anonymous = terms.Anonymous,
            Node = terms.Node,
            // Somebody without an account is known by nothing else.
            Address = terms.Anonymous && viewer.Address.Length > 0 ? viewer.Address : null,
        };

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A viewer that is cut off (it fell too far behind, or did not take the end in time) stops the read loop as well.
        await using var queue = new ViewerQueue(socket, CloseGrace, () => CancelQuietly(reading));
        var active = terms.Reservation ?? registry.BeginSession(target.DeskId, target.HostName, viewer.DisplayName, viewer.UserId, request.Session, terms.Anonymous, terms.Node);
        if (active is null)
        {
            queue.Post(Denied(request.Session, DeskDeniedReasons.Busy));
            entry.Outcome = DeskDeniedReasons.Busy;
            entry.Mode = DeskModes.Normalize(request.Mode);
            Finish(entry, terms);
            return;
        }

        var link = target.Link;
        var state = new SessionState(registry, target, DeskModes.Normalize(request.Mode), request.ModeGiven) { Limit = terms.Limit, Clock = terms.Clock, Active = active, OnUntil = terms.Accepted, Anonymous = terms.Anonymous };
        var decision = new Decision(queue);
        var opened = 0;
        var greeted = 0;
        using var deadlines = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var listener = new HostListener(request.Session, queue, decision, state, permanent is null || terms.Anonymous ? null : frame => permanent.OnHostFrameAsync(request.Session, frame, link));
        link.ListenScreen(request.Session, listener);
        try
        {
            _ = HelloDeadlineAsync(() => Volatile.Read(ref greeted) == 1, queue, reading, deadlines.Token);
            _ = OpenWhenAcceptedAsync(link, request, state, queue, decision, reading, () => Interlocked.Exchange(ref opened, 1), viewer.DisplayName, cancellationToken);
            if (terms.Limit is { } limit)
            {
                _ = LimitAsync(request.Session, limit, state, queue, decision, reading, deadlines.Token);
            }

            if (terms.Stop is { } stop)
            {
                _ = StoppedAsync(request.Session, stop, state, queue, decision, reading, deadlines.Token);
            }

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
                    // What the viewer wants: its hello says (an older viewer: nothing - then the address, then control).
                    var named = SafeText(frame, "mode");
                    var wanted = DeskModes.Normalize(named ?? request.Mode);
                    state.Request(wanted, named is not null);
                    if (target.Kind == "device")
                    {
                        // An installed agent: the host program's own rights stand for the password and the question - and for the mode: a person who may only watch gets "view", whatever they asked.
                        var mode = state.Start(DeskModes.Control);
                        decision.TryDecide(Accepted, Message(DeskOps.Accepted, new DeskAccepted(request.Session, mode)), state.StartFrame(request.Session));
                    }
                    else if (wanted == DeskModes.View && !target.SupportsViewMode)
                    {
                        // A host from before the modes would let a watcher steer: it is not asked.
                        decision.TryDecide(DeskDeniedReasons.ViewUnsupported, Denied(request.Session, DeskDeniedReasons.ViewUnsupported));
                    }
                    else
                    {
                        // An anonymous viewer is "Anonym" to the host whatever it calls itself, and never the one whose invitation the host started with (the password is always asked).
                        await link.SendEventAsync(DeskOps.Hello, ToData(new DeskHello(
                            request.Session,
                            terms.Anonymous ? DeskApi.AnonymousViewer : viewer.DisplayName,
                            terms.Server ?? (settings.Current.DisplayName is { Length: > 0 } name ? name : options.DefaultName),
                            !terms.Anonymous && target.InviteOwnerId == viewer.UserId,
                            request.Picture,
                            request.Quality,
                            wanted)
                        {
                            Anonymous = terms.Anonymous,
                            Limit = terms.Limit is { } seconds ? LimitSeconds(seconds) : null,
                        }));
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

                if (frame.Op == DeskOps.RequestControl)
                {
                    if (decision.Result == Accepted && state.Mode == DeskModes.View)
                    {
                        await RequestControlAsync(link, target, state, request.Session, queue);
                    }

                    continue;
                }

                if (frame.Op == DeskOps.OfferPermanent)
                {
                    // Step 11 B: the supporter offers permanent access. Only in an accepted session; what is checked and what is asked is DeskPermanentAccess's.
                    // Never for somebody without an account (step 13): there is nobody the device could belong to. Not journaled - a stranger could repeat it as often as they like.
                    if (terms.Anonymous)
                    {
                        queue.Post(Message(DeskOps.Permanent, new DeskPermanentState(request.Session, DeskPermanentStates.Refused, DeskPermanentRefusals.NotAllowed)));
                    }
                    else if (permanent is null)
                    {
                        queue.Post(Message(DeskOps.Permanent, new DeskPermanentState(request.Session, DeskPermanentStates.Refused, DeskPermanentRefusals.NotSupported)));
                    }
                    else if (decision.Result != Accepted)
                    {
                        queue.Post(Message(DeskOps.Permanent, new DeskPermanentState(request.Session, DeskPermanentStates.Refused, DeskPermanentRefusals.NotAccepted)));
                    }
                    else
                    {
                        await permanent.OfferAsync(viewer, target, link, request.Session, () => !reading.IsCancellationRequested && socket.State == WebSocketState.Open && link.IsOpen, queue.Post, cancellationToken);
                    }

                    continue;
                }

                var watching = target.WatchOnly || state.Mode == DeskModes.View;
                if (Volatile.Read(ref opened) == 1 && ScreenOps.Allowed(frame.Op, watching) && ScreenOps.SizeAllowed(frame))
                {
                    // Whatever the viewer says, it speaks for its own session only.
                    var data = frame.Data ?? [];
                    data["session"] = request.Session;
                    if (watching)
                    {
                        // Watching leaves the machine as it is: no change of its resolution either.
                        ViewOnly.Tame(data);
                    }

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
            if (permanent is not null && !terms.Anonymous)
            {
                await permanent.ViewerLeftAsync(request.Session, link);
            }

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

            entry.Outcome = decision.Result ?? "none";
            entry.Mode = state.StartMode ?? state.Requested;
            entry.ControlGranted = state.ControlGranted;
            // Why it ended is written where it matters (anonymous sessions, those of a node) or when the server ended it; a line of a signed-in viewer looks as it always did.
            var reason = state.EndReason ?? state.HostEndReason ?? (entry.Outcome != Accepted ? entry.Outcome : state.HostGone ? DeskDeniedReasons.Gone : "closed");
            if (terms.Anonymous || terms.Node is not null || state.EndReason is not null)
            {
                entry.EndReason = reason;
            }

            registry.EndSession(target.DeskId, active);
            decision.TryDecide("none", null);
            Finish(entry, terms);
        }
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // How a limit goes into desk.hello: whole seconds, at least one.
    private static int LimitSeconds(TimeSpan limit) => Math.Max(1, (int)Math.Ceiling(limit.TotalSeconds));

    // A limited session (an anonymous viewer) ends when its time from desk.accepted is up - here, whatever the host does: the viewer is told why, and both sides end.
    private async Task LimitAsync(string session, TimeSpan limit, SessionState state, ViewerQueue queue, Decision decision, CancellationTokenSource reading, CancellationToken cancellationToken)
    {
        try
        {
            if (await decision.Outcome.WaitAsync(cancellationToken) != Accepted)
            {
                return;
            }

            await Task.Delay(limit, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await EndForAsync(session, ScreenEnded.TimeLimit, state, queue, reading);
    }

    // An administrator ended the session (DeskSessionStop).
    private async Task StoppedAsync(string session, DeskSessionStop stop, SessionState state, ViewerQueue queue, Decision decision, CancellationTokenSource reading, CancellationToken cancellationToken)
    {
        string reason;
        try
        {
            reason = await stop.Requested.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Before an answer the viewer is told what it would be told for a host that went away; the outcome is "none" (nobody answered).
        decision.TryDecide("none", Denied(session, DeskDeniedReasons.Gone));
        await EndForAsync(session, reason, state, queue, reading);
    }

    private async Task EndForAsync(string session, string reason, SessionState state, ViewerQueue queue, CancellationTokenSource reading)
    {
        if (!state.TryEnd(reason))
        {
            return;
        }

        // The host counts the limit too and is usually a moment earlier: the viewer has its screen.ended already and is not told twice.
        if (reason != state.HostEndReason)
        {
            queue.Post(new AgentFrame { Kind = "evt", Op = ScreenEnded.Op, Data = new JsonObject { ["session"] = session, ["reason"] = reason } });
        }

        await EndAsync(queue, reading);
    }

    // The viewer of a session in "view" asks for control. A device does not ask anybody (nobody sits at it): the person's rights decide - one who may only watch is told no, anybody
    // else gets control at once (and the agent is told). A QuickDesk host is asked - the person at the machine decides; one from before the modes cannot ask, so the answer is no.
    private static async Task RequestControlAsync(AgentLink link, DeskTarget target, SessionState state, string session, ViewerQueue queue)
    {
        if (target.Kind == "device")
        {
            if (target.WatchOnly)
            {
                queue.Post(Message(DeskOps.Mode, new DeskModeChanged(session, DeskModes.View, DeskModeReasons.NotAllowed)));
                return;
            }

            state.Set(DeskModes.Control);
            queue.Post(Message(DeskOps.Mode, new DeskModeChanged(session, DeskModes.Control, DeskModeReasons.Granted)));
            await TellAgentAsync(link, session, viewOnly: false);
            return;
        }

        if (!target.SupportsViewMode)
        {
            queue.Post(Message(DeskOps.Mode, new DeskModeChanged(session, DeskModes.View, DeskModeReasons.Unsupported)));
            return;
        }

        await link.SendEventAsync(DeskOps.RequestControl, new JsonObject { ["session"] = session });
    }

    // The agent of a device is told the mode as well (screen.mode { viewOnly }): a new agent holds itself to it. An older one ignores the event; the server drops the input all the same.
    private static async Task TellAgentAsync(AgentLink link, string session, bool viewOnly)
    {
        try
        {
            await link.SendEventAsync(ViewOnly.ModeEvent, new JsonObject { ["session"] = session, ["viewOnly"] = viewOnly });
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string? SafeText(AgentFrame frame, string name) => frame.Data?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static DateTimeOffset? SafeTime(AgentFrame frame, string name) =>
        SafeText(frame, name) is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var time) ? time : null;

    private void Finish(DeskLogEntry entry, DeskSessionTerms terms)
    {
        entry.Ended = DateTimeOffset.UtcNow;
        if (terms.Journal)
        {
            audit.Record(entry);
        }

        try
        {
            terms.Finished?.Invoke(entry);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The end of desk session on {DeskId} could not be passed on.", entry.DeskId);
        }

        logger.LogInformation("Desk session: {User} on {DeskId} ({Host}, {Kind}) from {Started:u} to {Ended:u}: {Outcome}, mode {Mode}{Granted}{Anonymous}{Node}{Reason}.",
            entry.UserName, entry.DeskId, entry.HostName, entry.HostKind, entry.Started, entry.Ended, entry.Outcome, entry.Mode ?? "-", entry.ControlGranted ? " (control granted)" : "",
            entry.Anonymous ? ", anonymous from " + entry.Address : "", entry.Node is null ? "" : ", on node " + entry.Node, entry.EndReason is null ? "" : ", ended: " + entry.EndReason);
    }

    // The answer of the host decides: accepted -> the screen opens; anything else ends the session after the viewer has been told.
    private async Task OpenWhenAcceptedAsync(AgentLink link, DeskScreenRequest request, SessionState state, ViewerQueue queue, Decision decision, CancellationTokenSource reading, Func<int> markOpen, string viewerName, CancellationToken cancellationToken)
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

            // Watching leaves the machine as it is: its resolution stays, and the agent is told it is only watched (it holds itself to that as well).
            var viewing = state.Mode == DeskModes.View || state.Target.WatchOnly;
            var data = new JsonObject
            {
                ["session"] = request.Session,
                ["picture"] = request.Picture,
                ["maxWidth"] = request.MaxWidth,
                ["quality"] = request.Quality,
                ["resolution"] = request.Resolution,
                ["fitWidth"] = request.FitWidth,
                ["fitHeight"] = request.FitHeight,
            };
            if (request.Monitor >= 0)
            {
                data["monitor"] = request.Monitor;
            }

            if (ScreenFrames.IsMark(request.SelfMark))
            {
                data[ScreenFrames.SelfMark] = request.SelfMark;
            }
            if (state.Target.Kind == "device")
            {
                // Step 11: whoever sits at an installed device sees who looks (the agent's tray shows it: a red frame and "Name sieht diesen PC"). Names are cleaned: no control characters, 60 at most.
                data["viewer"] = DeskSettings.CleanName(viewerName);
            }

            if (viewing)
            {
                data["viewOnly"] = true;
                ViewOnly.TameOpen(data);
            }

            var answer = await link.RequestAsync("screen.open", data, cancellationToken: cancellationToken);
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

    // The mode of one session as the server holds it to it (what its input filter goes by), what the viewer asked for, and what goes into the journal. The host decides about it through
    // desk.accepted and desk.mode (it can give less than was asked for, and take control back); for a device the server's rule does (the viewer's rights).
    private sealed class SessionState(DeskRegistry registry, DeskTarget target, string requested, bool explicitMode)
    {
        private volatile string _mode = DeskModes.Control;
        private string? _endReason;
        private string? _hostEndReason;
        private volatile bool _hostGone;

        // Step 13: how long the session may run from desk.accepted (null: no limit), by which clock, the registry's entry of it (for its end on the pages) and who wants to know the end.
        public TimeSpan? Limit { get; init; }

        public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

        public DeskActiveSession? Active { get; init; }

        public Action<DateTimeOffset>? OnUntil { get; init; }

        // The viewer has no account (its session does not prove the PC's id).
        public bool Anonymous { get; init; }

        // Why the server ended the session (time_limit, admin); null when the viewer or the host did.
        public string? EndReason => Volatile.Read(ref _endReason);

        // The host's side went away while the session ran.
        public bool HostGone => _hostGone;

        public bool TryEnd(string reason) => Interlocked.CompareExchange(ref _endReason, reason, null) is null;

        // Step 13: the host ended a limited session itself (its screen.ended said time_limit) - the journal names that, not "closed", when the viewer leaves before the server's own end.
        public string? HostEndReason => Volatile.Read(ref _hostEndReason);

        public void HostEnded(string reason) => Interlocked.CompareExchange(ref _hostEndReason, reason, null);

        public void MarkHostGone() => _hostGone = true;

        // When a limited session ends, said when the host says yes: the host's own end (it counts its time itself and says until when) but never later than the server's - an older
        // host that says nothing gets the server's. Null for a session without a limit.
        public DateTimeOffset? Accept(DateTimeOffset? fromHost)
        {
            if (Limit is not { } limit)
            {
                return fromHost;
            }

            var own = Clock() + limit;
            var until = fromHost is { } given && given < own ? given : own;
            if (Active is { } active)
            {
                registry.UpdateSession(() => active.Until = until);
            }

            OnUntil?.Invoke(until);
            return until;
        }

        public DeskTarget Target { get; } = target;

        // What the viewer asked for when it connected.
        public string Requested { get; private set; } = requested;

        // The mode the session runs in; control until the host has said yes (nothing reaches the host before that anyway).
        public string Mode => _mode;

        // The mode the session was let in with; null before that.
        public string? StartMode { get; private set; }

        public bool ControlGranted { get; private set; }

        // Whether the viewer named a mode at all (in its hello or in the address): only then is it sent desk.mode at the start - a viewer from before the modes gets exactly what it always got.
        public bool Explicit { get; private set; } = explicitMode;

        public void Request(string wanted, bool named)
        {
            Requested = wanted;
            Explicit |= named;
        }

        // The session is let in: with what the viewer asked for at the most - the host may give less ("view" for control), never more - and with "view" whatever the viewer asked for when
        // its rights allow nothing else (a device it may only watch).
        public string Start(string grantedByHost)
        {
            var mode = Requested == DeskModes.View || grantedByHost == DeskModes.View || Target.WatchOnly ? DeskModes.View : DeskModes.Control;
            StartMode = mode;
            _mode = mode;
            registry.SetSessionMode(Target.DeskId, mode, prove: !Anonymous);
            return mode;
        }

        // The mode changed during the session (the host granted or took back control, the server granted it for a device).
        public void Set(string mode)
        {
            if (Target.WatchOnly)
            {
                mode = DeskModes.View;
            }

            ControlGranted |= mode == DeskModes.Control && StartMode == DeskModes.View;
            _mode = mode;
            registry.SetSessionMode(Target.DeskId, mode, prove: !Anonymous);
        }

        // The frame that tells the viewer the mode it starts in; none for a viewer that did not name one.
        public AgentFrame? StartFrame(string session) => Explicit ? Message(DeskOps.Mode, new DeskModeChanged(session, _mode, DeskModeReasons.Start)) : null;
    }

    // How a session was decided - once: what the viewer is told goes out first (in this order), then the outcome is set (the one who waits for it may close
    // the socket at once, and what was posted must be out before that).
    private sealed class Decision(ViewerQueue queue)
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<string> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Outcome => _outcome.Task;

        public bool IsDecided => _outcome.Task.IsCompleted;

        public string? Result => _outcome.Task.IsCompletedSuccessfully ? _outcome.Task.Result : null;

        public bool TryDecide(string outcome, AgentFrame? tell, params AgentFrame?[] andThen)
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

                foreach (var frame in andThen)
                {
                    if (frame is not null)
                    {
                        queue.Post(frame);
                    }
                }

                _outcome.TrySetResult(outcome);
                return true;
            }
        }
    }

    // What the host says about this session: the handshake and, once accepted, the screen. The viewer sees the handshake as the host said it - except the mode: the viewer is told the
    // one that counts; the host's picture is held back until it has said yes.
    private sealed class HostListener(string session, ViewerQueue queue, Decision decision, SessionState state, Func<AgentFrame, Task>? onPermanent = null) : IAgentScreenListener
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
                    if (!decision.IsDecided)
                    {
                        // The host sets the mode it let the viewer in with (one that knows modes always does; an older one says nothing, which is control, and was only asked for control).
                        var mode = state.Start(DeskModes.Normalize(SafeText(frame, "mode")));
                        // Step 13: a limited session says until when - the host's word, passed on (and set by the server for a host that says nothing).
                        var until = state.Accept(SafeTime(frame, "until"));
                        decision.TryDecide(Accepted, Message(DeskOps.Accepted, new DeskAccepted(session, mode) { Until = until }), state.StartFrame(session));
                    }

                    break;
                case DeskOps.Mode:
                    if (decision.Result == Accepted)
                    {
                        // The host decides about control during the session: it said yes to a request ("granted"), took control back ("revoked"), or said no or nothing ("declined", "timeout", "unsupported").
                        var mode = DeskModes.Normalize(SafeText(frame, "mode"));
                        var reason = SafeText(frame, "reason");
                        reason = reason is DeskModeReasons.Granted or DeskModeReasons.Revoked or DeskModeReasons.Declined or DeskModeReasons.Timeout or DeskModeReasons.Unsupported
                            ? reason
                            : mode == DeskModes.Control ? DeskModeReasons.Granted : DeskModeReasons.Revoked;
                        state.Set(mode);
                        queue.Post(Message(DeskOps.Mode, new DeskModeChanged(session, state.Mode, reason)));
                    }

                    break;
                case DeskOps.PermanentReply or DeskOps.PermitResult:
                    // Step 11 B: the host answers the question about permanent access, or says how the installation ended; the server (DeskPermanentAccess) acts on it, the viewer sees only its state.
                    return decision.Result == Accepted && onPermanent is not null ? onPermanent(frame) : Task.CompletedTask;
                case DeskOps.Denied:
                    var denied = frame.Text("reason");
                    denied = denied is DeskDeniedReasons.Password or DeskDeniedReasons.Declined or DeskDeniedReasons.Busy ? denied : DeskDeniedReasons.Declined;
                    decision.TryDecide(denied, Denied(session, denied));
                    break;
                default:
                    if (frame.Op.StartsWith("screen.", StringComparison.Ordinal) && decision.Result == Accepted)
                    {
                        if (frame.Op == ScreenEnded.Op && state.Limit is not null && SafeText(frame, "reason") == ScreenEnded.TimeLimit)
                        {
                            state.HostEnded(ScreenEnded.TimeLimit);
                        }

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
                state.MarkHostGone();
                // The host went away while the screen was on: the viewer is told, and its socket closes.
                queue.Post(new AgentFrame { Kind = "evt", Op = "screen.error", Data = new JsonObject { ["message"] = "The connection to the host was lost." } });
                _ = queue.CloseAsync();
            }

            return Task.CompletedTask;
        }
    }

    // The viewer's side of a screen: frames are queued and sent by one writer, so a slow viewer holds up neither the host's connection nor
    // the host. If the queue grows, sound and pointer moves give way (as for the browser's screen); a viewer that falls further behind than
    // MaxFrames or MaxBytes - one that stopped reading, while the host goes on sending - is cut off (aborted), and so is one that has not taken
    // what is left within the grace time when the session ends: nothing a viewer does can hold a session, its memory or the host.
    private sealed class ViewerQueue : IAsyncDisposable
    {
        // An honest host sends a few pictures ahead of the viewer's acknowledgements - far less than this.
        private const int MaxFrames = 2000;

        private const long MaxBytes = 32L * 1024 * 1024;

        private readonly WebSocket _socket;
        private readonly TimeSpan _grace;
        private readonly Action _aborted;
        private readonly Channel<byte[]> _queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _abort = new();
        private readonly object _gate = new();
        private readonly Task _writer;
        private int _queued;
        private long _bytes;
        private volatile bool _closed;
        private Task? _closing;

        // grace: how long what is left may take to go out when the queue is closed. aborted: told once when the viewer is cut off.
        public ViewerQueue(WebSocket socket, TimeSpan grace, Action aborted)
        {
            _socket = socket;
            _grace = grace;
            _aborted = aborted;
            _writer = Task.Run(WriteAsync);
        }

        // The viewer was cut off.
        public bool IsAborted => _abort.IsCancellationRequested;

        public void Post(AgentFrame frame)
        {
            if (_closed || IsAborted)
            {
                return;
            }

            if (Volatile.Read(ref _queued) > 400 && frame.Op is "screen.audio" or "screen.pointer")
            {
                return;
            }

            var message = AgentWire.Encode(frame);
            if (Interlocked.Increment(ref _queued) > MaxFrames | Interlocked.Add(ref _bytes, message.Length) > MaxBytes)
            {
                Abort();
                return;
            }

            _queue.Writer.TryWrite(message);
        }

        private async Task WriteAsync()
        {
            await foreach (var message in _queue.Reader.ReadAllAsync())
            {
                Interlocked.Decrement(ref _queued);
                Interlocked.Add(ref _bytes, -message.Length);
                if (IsAborted || _socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                {
                    continue;
                }

                try
                {
                    await _socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, _abort.Token);
                }
                catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
                {
                }
            }
        }

        // Cuts the viewer off: what is queued is dropped, a send that hangs is given up, the socket is aborted (its read ends too).
        private void Abort()
        {
            lock (_gate)
            {
                if (_abort.IsCancellationRequested)
                {
                    return;
                }

                _abort.Cancel();
            }

            try
            {
                _socket.Abort();
            }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException)
            {
            }

            _aborted();
        }

        // What is queued goes out - within the grace time, else the viewer is cut off - then the close frame. Does not wait for the viewer's answer
        // to it (a viewer that never answers must not hold the session up). Once: every later call waits for the same.
        public Task CloseAsync()
        {
            lock (_gate)
            {
                return _closing ??= CloseCoreAsync();
            }
        }

        private async Task CloseCoreAsync()
        {
            _closed = true;
            _queue.Writer.TryComplete();
            if (await Task.WhenAny(_writer, Task.Delay(_grace)) != _writer)
            {
                Abort();
                await _writer;
            }

            try
            {
                if (!IsAborted && _socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cancel = new CancellationTokenSource(_grace);
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel.Token);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                Abort();
            }
        }

        public ValueTask DisposeAsync() => new(CloseAsync());
    }
}
