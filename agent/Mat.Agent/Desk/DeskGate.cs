using System.Text.Json;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// The screen of a desk host, behind the handshake: what the screen plugin offers, but nothing of it reaches a viewer whom the person at the machine
// has not let in. `screen.open` is refused without a yes, and the viewer's mouse, keyboard and clipboard events are dropped unless they are those
// of the session that was accepted - the server keeps to this as well (DeskRelay), the host does not rely on it. The desk.* events are the
// handshake itself (DeskHandshake).
//
// Beyond the picture the gate also holds what a session may do with the machine's clipboard, its sound and its Downloads folder (DeskPolicy):
//  - the clipboard, text and pictures, both ways - what the machine copies goes to the viewer, what the viewer pastes lands on the clipboard; files
//    of the machine's clipboard never go (the desk wire has no way to read them), and a viewer cannot put files on the clipboard either;
//  - the machine's sound, when the viewer asks for it;
//  - files the viewer sends: into the Downloads folder (DeskFiles), never anywhere else, never replacing a file.
// The mode of the session (step 10): in "view" the gate drops everything that would reach the machine - mouse, keys, Ctrl+Alt+Del, clipboard, files, controller, microphone, windows, and
// the fields of a screen.config that change the machine's resolution (ViewOnly) -, whatever the viewer shows and whatever the server lets through. Picture and sound go. A request for
// control and taking it back are the handshake's (DeskHandshake); when control is taken back what the viewer held down is released.
//
// Each of these is only done when the person at the machine allows it (DeskPolicy, changeable at any time), is shown to that person as a notice
// (DeskNotice) and is told to the viewer (DeskSessionFeatures), so the viewer's switches follow what the host really does.
//
// Step 13: one gate serves more than one connection - the attach socket and, for a session the server put on a relay node, that session's relay leg (DeskHost). A session belongs to the
// connection its hello came on (DeskHandshake.SenderOf): its screen opens and its input counts only there, and whatever the host tells it (the features, the end of the screen, "revoked")
// goes out there. A connection that goes ends only its own session. desk.relay (the server's order to open a relay leg) goes to the host's relay callback.
public sealed class DeskGate : IAgentPlugin
{
    private readonly IAgentPlugin _screen;
    private readonly DeskHandshake _handshake;
    private readonly DeskPolicy _policy;
    private readonly DeskFiles _files;
    private readonly Action<DeskNotice> _notice;
    private readonly DeskPermanentHost? _permanent;
    private readonly Func<DeskRelayOrder, Task>? _relay;
    private readonly Dictionary<string, ImageUpload> _imageUploads = [];
    // The connection's sender as the screen plugin gets it, one wrapper per connection (Guard).
    private readonly Dictionary<Func<AgentFrame, Task>, Func<AgentFrame, Task>> _guards = [];
    private bool _audio;
    private bool _inputPaused;

    // relay (step 13): what the host does with the server's desk.relay (open the session's relay leg; it returns at once, and tells a failure on the attach socket the host has at that moment).
    // Without it the host does not say it can ("relay" in its hello).
    public DeskGate(IAgentPlugin screen, DeskHandshake handshake, DeskPolicy? policy = null, DeskFiles? files = null, Action<DeskNotice>? notice = null, DeskPermanentHost? permanent = null,
        Func<DeskRelayOrder, Task>? relay = null)
    {
        _permanent = permanent;
        _relay = relay;
        if (permanent is not null)
        {
            permanent.Changed += PermanentChanged;
        }

        _screen = screen;
        _handshake = handshake;
        _policy = policy ?? new DeskPolicy();
        _files = files ?? new DeskFiles();
        _notice = notice ?? (_ => { });
        // A session that was accepted has ended (bye, lost connection, its time ran out): the screen of that viewer stops and tells it why (screen.ended "closed" / "time_limit") - on the
        // connection the session ran on.
        _handshake.AcceptedEnded = async end =>
        {
            _permanent?.SessionEnded(end.Session);
            _files.DiscardAll();
            lock (_imageUploads)
            {
                _imageUploads.Clear();
            }

            StopSound();
            if (end.Send is { } send)
            {
                var close = new JsonObject { ["session"] = end.Session, ["reason"] = end.Reason };
                await _screen.EventAsync(new AgentFrame { Kind = "evt", Op = "screen.close", Data = close }, Guard(send));
            }
        };
        _policy.Changed += () => _ = PolicyChangedAsync();
        // Control taken back: what the viewer held down (a key, a mouse button) is released, uploads in progress are dropped.
        _handshake.ControlRevoked = ControlRevokedAsync;
    }

    public DeskPolicy Policy => _policy;

    // Watching, or the person at the PC is being asked about permanent access: then nothing of the viewer reaches the machine (step 11 B). Otherwise a supporter in control mode could click
    // "Erlauben" in the person's dialog himself, and the question the person must answer would be answered by the one who asks.
    private bool HeldToView(string? session) => _handshake.IsViewOnly(session) || _permanent is { InputPaused: true };

    // The question about permanent access has opened: what the viewer held down at that moment (a key, a mouse button) is let go; from then on the input is dropped (HeldToView).
    private void PermanentChanged()
    {
        var paused = _permanent is { InputPaused: true };
        bool opened;
        lock (_imageUploads)
        {
            opened = paused && !_inputPaused;
            _inputPaused = paused;
        }

        if (opened && _handshake.AcceptedSession is { } session && _handshake.SenderOf(session) is { } send)
        {
            _ = ReleaseHeldAsync(session, send);
        }
    }

    private async Task ReleaseHeldAsync(string session, Func<AgentFrame, Task> send)
    {
        try
        {
            await _screen.EventAsync(new AgentFrame { Kind = "evt", Op = "screen.input", Data = new JsonObject { ["session"] = session, ["t"] = "r" } }, Guard(send));
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
        }
    }

    public void Describe(JsonArray plugins, JsonObject hello)
    {
        _screen.Describe(plugins, hello);
        // A server asks this host for the mode "view" only when it says it knows it (an older host would let a watcher steer). Step 13: it sends an anonymous viewer only to a host that names
        // the connection so and ends it after the limit - the handshake ends it, the program's window names it, so only a program that opted in says so (DeskHandshake.AllowAnonymous) -,
        // and a relay order only to a host that opens relay legs.
        var features = new JsonArray(DeskApi.HostFeatureViewMode);
        if (_handshake.AllowAnonymous)
        {
            features.Add(DeskApi.HostFeatureAnonymous);
        }

        if (_relay is not null)
        {
            features.Add(DeskApi.HostFeatureRelay);
        }

        if (_permanent is not null)
        {
            features.Add(DeskApi.HostFeaturePermanent);
        }

        hello["deskFeatures"] = features;
    }

    public bool Answers(string op) => _screen.Answers(op);

    public async Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
    {
        var session = request.Text("session");
        if (!_handshake.IsAccepted(session, send))
        {
            throw new InvalidOperationException("The person at this machine has not allowed it.");
        }

        if (request.Op == "screen.open" && request.Data is { } open)
        {
            // The gate holds the session to its mode itself; the screen is not told (it would hold it to "view" for good, also after control is granted).
            if (HeldToView(session))
            {
                ViewOnly.TameOpen(open);
            }

            open.Remove("viewOnly");
        }

        var answer = await _screen.AnswerAsync(request, Guard(send), cancellationToken);
        if (request.Op == "screen.open" && session is not null)
        {
            await SendFeaturesAsync(session, send);
        }

        return answer;
    }

    public bool TakesEvent(string op) => DeskHandshake.TakesEvent(op) || _screen.TakesEvent(op);

    public async Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        if (frame.Op == DeskOps.Relay)
        {
            // Step 13: the server puts a session on a relay node. Not a viewer's word: the host opens the leg (on its own task) and serves that one session there.
            if (_relay is not null && frame.Data is { } data && data.Deserialize<DeskRelayOrder>(DeskApi.Json) is { } order)
            {
                await _relay(order);
            }

            return;
        }

        if (_permanent is not null && DeskPermanentHost.TakesEvent(frame.Op))
        {
            // Step 11 B: the question about permanent access and the permit. Outside the handshake: the person's yes is asked for here, and only here. Never for a viewer without an account
            // (step 13; the server refuses it as well).
            if (frame.Op == DeskOps.OfferPermanent && _handshake.IsAnonymous(frame.Text("session")))
            {
                return;
            }

            await _permanent.EventAsync(frame, send);
            return;
        }

        if (frame.Op == DeskOps.Bye)
        {
            _permanent?.SessionEnded(frame.Text("session"));
        }

        if (DeskHandshake.TakesEvent(frame.Op))
        {
            await _handshake.EventAsync(frame, send);
            return;
        }

        var session = frame.Text("session");
        if (!_handshake.IsAccepted(session, send))
        {
            return;
        }

        if (frame.Op == "screen.close")
        {
            // Why a screen ends is the host's to say (DeskSessionEnd), not the viewer's.
            frame.Data?.Remove("reason");
        }

        try
        {
            if (HeldToView(session))
            {
                // Watching: only what leaves the machine as it is.
                if (!ViewOnly.Allows(frame.Op))
                {
                    return;
                }

                if (frame.Data is { } config)
                {
                    ViewOnly.Tame(config);
                }
            }

            if (!await FromViewerAsync(frame, session!, send))
            {
                return;
            }

            await _screen.EventAsync(frame, Guard(send));
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or JsonException or InvalidCastException or ArgumentException or OverflowException
            && exception is not ObjectDisposedException)
        {
            // A viewer's event that is not what it should be (a number where a flag belongs): dropped, never a reason to stop the agent - and written down, rarely, for the day it was a mistake of ours.
            AgentLog.WriteLimited("desk-event-dropped:" + frame.Op + ":" + exception.GetType().Name,
                $"Desk event {frame.Op} dropped: {exception.GetType().Name}: {exception.Message}");
        }
    }

    // A connection is gone: the session that came on it ends (and with it its screen); a session on another connection (step 13: a relay leg while the attach socket drops) goes on.
    public void Detached(Func<AgentFrame, Task> send)
    {
        _handshake.AbortAsync(send).GetAwaiter().GetResult();
        if (_handshake.Viewer is null)
        {
            _permanent?.SessionEnded(null);
            _files.DiscardAll();
            StopSound();
        }

        _screen.Detached(Guard(send));
        lock (_guards)
        {
            _guards.Remove(send);
        }
    }

    // The person took control back: whatever the viewer held down on the machine is let go, what it was sending (files, a picture for the clipboard) is dropped.
    private async Task ControlRevokedAsync(string session)
    {
        _files.DiscardAll();
        lock (_imageUploads)
        {
            _imageUploads.Clear();
        }

        if (_handshake.SenderOf(session) is { } send)
        {
            try
            {
                await _screen.EventAsync(new AgentFrame { Kind = "evt", Op = "screen.input", Data = new JsonObject { ["session"] = session, ["t"] = "r" } }, Guard(send));
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
            }
        }
    }

    // ---- what a viewer sends

    // Whether the screen plugin gets this event of the accepted session. The clipboard, sound and file events are decided here.
    private async Task<bool> FromViewerAsync(AgentFrame frame, string session, Func<AgentFrame, Task> send)
    {
        switch (frame.Op)
        {
            case "screen.clip.set":
                if (!_policy.Clipboard)
                {
                    return false;
                }

                _notice(new DeskNotice(DeskNoticeKind.ClipboardFromViewer, "text"));
                return true;

            case "screen.clip.begin":
                var id = frame.Text("id") ?? "";
                if (frame.Text("to") == DeskSessionOps.ToDownloads)
                {
                    await BeginFilesAsync(frame, id, session, send);
                    return false;
                }

                // Pictures only, and the gate keeps the picture itself: the viewer names no file and no place on the machine (the screen plugin
                // gets one finished PNG under a name of the gate's own), and the size is limited.
                if (frame.Text("kind") != "image" || !_policy.Clipboard || id.Length is 0 or > 64 || frame.Data?["files"] is not JsonArray { Count: 1 })
                {
                    return false;
                }

                lock (_imageUploads)
                {
                    if (_imageUploads.Count >= 4 && !_imageUploads.ContainsKey(id))
                    {
                        return false;
                    }

                    _imageUploads[id] = new ImageUpload(frame.Bool("paste"));
                }

                _notice(new DeskNotice(DeskNoticeKind.ClipboardFromViewer, "image"));
                return false;

            case "screen.clip.chunk":
                id = frame.Text("id") ?? "";
                if (_files.Owns(id))
                {
                    await ReceiveChunkAsync(frame, id, session, send);
                    return false;
                }

                ImageChunk(id, frame);
                return false;

            case "screen.clip.end":
                id = frame.Text("id") ?? "";
                if (_files.Owns(id))
                {
                    await EndFilesAsync(id, session, send);
                    return false;
                }

                await ImageEndAsync(id, session, send);
                return false;

            case "screen.audio":
                return Sound(frame.Bool("on"));
        }

        return true;
    }

    // The sound: only on when the person allows it; off always goes through.
    private bool Sound(bool on)
    {
        if (on && !_policy.Audio)
        {
            return false;
        }

        if (on != _audio)
        {
            _audio = on;
            _notice(new DeskNotice(on ? DeskNoticeKind.SoundStarted : DeskNoticeKind.SoundStopped));
        }

        return true;
    }

    private void StopSound()
    {
        if (_audio)
        {
            _audio = false;
            _notice(new DeskNotice(DeskNoticeKind.SoundStopped));
        }
    }

    // ---- pictures for the clipboard

    // The most a picture for the clipboard may be (the viewer sends at most 3 MB).
    private const int MaxImageBytes = 8 * 1024 * 1024;

    private sealed class ImageUpload(bool paste)
    {
        public bool Paste { get; } = paste;

        public MemoryStream Data { get; } = new();
    }

    // A piece of the picture: the one file, the next bytes in order, within the limit. Anything else ends the upload (nothing of it is kept).
    private void ImageChunk(string id, AgentFrame frame)
    {
        lock (_imageUploads)
        {
            if (!_policy.Clipboard || !_imageUploads.TryGetValue(id, out var upload))
            {
                return;
            }

            var payload = frame.Payload.Span;
            if (DeskFiles.WholeNumber(frame.Data?["index"]) != 0 || DeskFiles.WholeNumber(frame.Data?["offset"]) != upload.Data.Length || upload.Data.Length + payload.Length > MaxImageBytes)
            {
                _imageUploads.Remove(id);
                return;
            }

            upload.Data.Write(payload);
        }
    }

    // The picture is complete: the screen plugin gets it as one upload of one file of the gate's own naming, and puts it on the clipboard.
    private async Task ImageEndAsync(string id, string session, Func<AgentFrame, Task> send)
    {
        ImageUpload? upload;
        lock (_imageUploads)
        {
            if (!_imageUploads.Remove(id, out upload) || !_policy.Clipboard || upload.Data.Length == 0)
            {
                return;
            }
        }

        var guard = Guard(send);
        await _screen.EventAsync(Piece("screen.clip.begin", new JsonObject
        {
            ["kind"] = "image",
            ["paste"] = upload.Paste,
            ["files"] = new JsonArray(new JsonObject { ["name"] = "bild.png", ["size"] = upload.Data.Length }),
        }), guard);
        await _screen.EventAsync(Piece("screen.clip.chunk", new JsonObject { ["index"] = 0, ["offset"] = 0 }, upload.Data.ToArray()), guard);
        await _screen.EventAsync(Piece("screen.clip.end", new JsonObject()), guard);

        AgentFrame Piece(string op, JsonObject data, byte[]? payload = null)
        {
            data["session"] = session;
            data["id"] = id;
            return new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload ?? [] };
        }
    }

    // ---- files

    private async Task BeginFilesAsync(AgentFrame frame, string id, string session, Func<AgentFrame, Task> send)
    {
        if (!_policy.Files)
        {
            await RefuseAsync(session, id, new DeskFileException(DeskFileRefusals.Off, "The person at this machine does not take files."), send);
            return;
        }

        try
        {
            _files.Begin(id, session, frame.Data?["files"] as JsonArray);
        }
        catch (DeskFileException exception)
        {
            await RefuseAsync(session, id, exception, send);
            return;
        }

        var (name, size, count) = _files.Describe(id);
        _notice(new DeskNotice(DeskNoticeKind.FileIncoming, name, size, count));
    }

    private async Task ReceiveChunkAsync(AgentFrame frame, string id, string session, Func<AgentFrame, Task> send)
    {
        if (!_policy.Files)
        {
            _files.Discard(id);
            await RefuseAsync(session, id, new DeskFileException(DeskFileRefusals.Off, "The person at this machine does not take files."), send);
            return;
        }

        try
        {
            _files.Chunk(id, (int)Math.Clamp(DeskFiles.WholeNumber(frame.Data?["index"]), -1, int.MaxValue), DeskFiles.WholeNumber(frame.Data?["offset"]), frame.Payload.Span);
        }
        catch (DeskFileException exception)
        {
            await RefuseAsync(session, id, exception, send);
        }
    }

    private async Task EndFilesAsync(string id, string session, Func<AgentFrame, Task> send)
    {
        IReadOnlyList<DeskFiles.Saved> saved;
        try
        {
            saved = _files.End(id);
        }
        catch (DeskFileException exception)
        {
            await RefuseAsync(session, id, exception, send);
            return;
        }

        if (!_policy.Files)
        {
            // Switched off while the files were being put in place: they do not stay.
            foreach (var file in saved)
            {
                try
                {
                    File.Delete(file.Path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }

            await RefuseAsync(session, id, new DeskFileException(DeskFileRefusals.Off, "The person at this machine does not take files."), send);
            return;
        }

        var list = new JsonArray();
        foreach (var file in saved)
        {
            list.Add(new JsonObject { ["name"] = file.Name, ["size"] = file.Size });
            _notice(new DeskNotice(DeskNoticeKind.FileReceived, file.Name, file.Size, Path: file.Path));
        }

        await send(new AgentFrame { Kind = "evt", Op = DeskSessionOps.FileDone, Data = new JsonObject { ["session"] = session, ["id"] = id, ["files"] = list } });
    }

    private async Task RefuseAsync(string session, string id, DeskFileException exception, Func<AgentFrame, Task> send)
    {
        _notice(new DeskNotice(DeskNoticeKind.FileRefused, exception.Reason));
        await send(new AgentFrame
        {
            Kind = "evt",
            Op = DeskSessionOps.FileFailed,
            Data = new JsonObject { ["session"] = session, ["id"] = id, ["reason"] = exception.Reason, ["message"] = exception.Message },
        });
    }

    // ---- what the machine sends

    // The connection's sender as the screen plugin gets it: what the machine copies and plays goes to the viewer only when the person allows it
    // (and the clipboard only as text or picture). The same wrapper for the same sender, per connection - the screen plugin finds its sessions by it (step 13: the attach socket and a
    // relay leg each keep theirs; Detached lets go of it).
    private Func<AgentFrame, Task> Guard(Func<AgentFrame, Task> send)
    {
        lock (_guards)
        {
            if (!_guards.TryGetValue(send, out var guard))
            {
                guard = frame => FromMachine(frame, send);
                _guards[send] = guard;
            }

            return guard;
        }
    }

    private Task FromMachine(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        switch (frame.Op)
        {
            case "screen.clip":
                var kind = frame.Text("kind");
                if (kind is not ("text" or "image") || !_policy.Clipboard)
                {
                    return Task.CompletedTask;
                }

                _notice(new DeskNotice(DeskNoticeKind.ClipboardToViewer, kind));
                break;
            case "screen.audio" when !_policy.Audio:
                return Task.CompletedTask;
        }

        return send(frame);
    }

    // ---- the viewer learns what the host allows

    private Task SendFeaturesAsync(string session, Func<AgentFrame, Task> send)
    {
        var features = new DeskSessionFeatures(session, _policy.Clipboard, _policy.Files, _policy.Audio, DeskFiles.MaxFileBytes, DeskFiles.MaxFiles);
        return send(new AgentFrame
        {
            Kind = "evt",
            Op = DeskSessionOps.Features,
            Data = JsonSerializer.SerializeToNode(features, DeskApi.Json)!.AsObject(),
        });
    }

    // The person switched something: the viewer is told, and what is no longer allowed ends.
    private async Task PolicyChangedAsync()
    {
        try
        {
            if (_handshake.AcceptedSession is not { } session || _handshake.SenderOf(session) is not { } send)
            {
                return;
            }

            if (!_policy.Files)
            {
                // What was on its way stops, and the viewer is told - it would otherwise send the rest for nothing.
                foreach (var id in _files.DiscardAll())
                {
                    await RefuseAsync(session, id, new DeskFileException(DeskFileRefusals.Off, "The person at this machine does not take files."), send);
                }
            }

            if (!_policy.Clipboard)
            {
                lock (_imageUploads)
                {
                    _imageUploads.Clear();
                }
            }

            if (!_policy.Audio && _audio)
            {
                StopSound();
                await _screen.EventAsync(new AgentFrame { Kind = "evt", Op = "screen.audio", Data = new JsonObject { ["session"] = session, ["on"] = false } }, Guard(send));
            }

            await SendFeaturesAsync(session, send);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The connection is gone; the next session starts from the policy anyway.
        }
    }
}
