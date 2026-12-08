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
// Each of these is only done when the person at the machine allows it (DeskPolicy, changeable at any time), is shown to that person as a notice
// (DeskNotice) and is told to the viewer (DeskSessionFeatures), so the viewer's switches follow what the host really does.
public sealed class DeskGate : IAgentPlugin
{
    private readonly IAgentPlugin _screen;
    private readonly DeskHandshake _handshake;
    private readonly DeskPolicy _policy;
    private readonly DeskFiles _files;
    private readonly Action<DeskNotice> _notice;
    private readonly HashSet<string> _imageUploads = [];
    private Func<AgentFrame, Task>? _send;
    private Func<AgentFrame, Task>? _guardOf;
    private Func<AgentFrame, Task>? _guard;
    private bool _audio;

    public DeskGate(IAgentPlugin screen, DeskHandshake handshake, DeskPolicy? policy = null, DeskFiles? files = null, Action<DeskNotice>? notice = null)
    {
        _screen = screen;
        _handshake = handshake;
        _policy = policy ?? new DeskPolicy();
        _files = files ?? new DeskFiles();
        _notice = notice ?? (_ => { });
        // A session that was accepted has ended (bye, lost connection): the screen of that viewer stops.
        _handshake.AcceptedEnded = async session =>
        {
            _files.DiscardAll();
            lock (_imageUploads)
            {
                _imageUploads.Clear();
            }

            StopSound();
            if (_send is { } send)
            {
                await _screen.EventAsync(new AgentFrame { Kind = "evt", Op = "screen.close", Data = new JsonObject { ["session"] = session } }, Guard(send));
            }
        };
        _policy.Changed += () => _ = PolicyChangedAsync();
    }

    public DeskPolicy Policy => _policy;

    public void Describe(JsonArray plugins, JsonObject hello) => _screen.Describe(plugins, hello);

    public bool Answers(string op) => _screen.Answers(op);

    public async Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
    {
        var session = request.Text("session");
        if (!_handshake.IsAccepted(session))
        {
            throw new InvalidOperationException("The person at this machine has not allowed it.");
        }

        _send = send;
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
        _send = send;
        if (DeskHandshake.TakesEvent(frame.Op))
        {
            await _handshake.EventAsync(frame, send);
            return;
        }

        var session = frame.Text("session");
        if (!_handshake.IsAccepted(session))
        {
            return;
        }

        try
        {
            if (!await FromViewerAsync(frame, session!, send))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or JsonException or InvalidCastException)
        {
            // A viewer's event that is not what it should be (a number where a flag belongs): dropped, never a reason to stop the agent.
            return;
        }

        await _screen.EventAsync(frame, Guard(send));
    }

    public void Detached(Func<AgentFrame, Task> send)
    {
        _handshake.AbortAsync().GetAwaiter().GetResult();
        _files.DiscardAll();
        StopSound();
        _screen.Detached(Guard(send));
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

                // Pictures only: files on the clipboard would be files in a folder of the machine that the person did not ask for.
                if (frame.Text("kind") != "image" || !_policy.Clipboard || id.Length is 0 or > 64)
                {
                    return false;
                }

                lock (_imageUploads)
                {
                    if (_imageUploads.Count >= 4)
                    {
                        return false;
                    }

                    _imageUploads.Add(id);
                }

                _notice(new DeskNotice(DeskNoticeKind.ClipboardFromViewer, "image"));
                return true;

            case "screen.clip.chunk":
                id = frame.Text("id") ?? "";
                if (_files.Owns(id))
                {
                    await ReceiveChunkAsync(frame, id, session, send);
                    return false;
                }

                lock (_imageUploads)
                {
                    return _policy.Clipboard && _imageUploads.Contains(id);
                }

            case "screen.clip.end":
                id = frame.Text("id") ?? "";
                if (_files.Owns(id))
                {
                    await EndFilesAsync(id, session, send);
                    return false;
                }

                lock (_imageUploads)
                {
                    return _imageUploads.Remove(id) && _policy.Clipboard;
                }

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
    // (and the clipboard only as text or picture). The same wrapper for the same sender - the screen plugin finds its sessions by it.
    private Func<AgentFrame, Task> Guard(Func<AgentFrame, Task> send)
    {
        if (_guard is not null && Equals(_guardOf, send))
        {
            return _guard;
        }

        _guardOf = send;
        _guard = frame => FromMachine(frame, send);
        return _guard;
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
            if (_handshake.AcceptedSession is not { } session || _send is not { } send)
            {
                return;
            }

            if (!_policy.Files)
            {
                _files.DiscardAll();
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
