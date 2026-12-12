using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Matgate.Agent;

// What the agent said about itself when the connection was made.
public sealed record AgentHello(string Name, string Version, string Machine, string User, string Os, IReadOnlyList<AgentPlugin> Plugins, bool AutoUpdate, bool CanUpdate)
{
    // Which build the agent is: win-x64, linux-x64, linux-arm64, osx-arm64, osx-x64. An agent from before
    // there were others does not say - it is the Windows one.
    public string Platform { get; init; } = "win-x64";

    // What the agent says about itself as a desk host (the hello key "deskFeatures", docs/thixdesk-plan.md step 10): DeskApi.HostFeatureViewMode. An agent that is no desk
    // host (or an older one) says nothing.
    public IReadOnlyList<string> DeskFeatures { get; init; } = [];
}

public sealed record AgentPlugin(string Id, string Kind, string Title, IReadOnlyList<AgentPluginVariant> Variants)
{
    // For the screen: whether the machine can take the browser's microphone and its game controllers
    // (it needs a virtual audio cable for the one and the ViGEmBus driver for the other).
    public bool Microphone { get; init; }

    public bool Gamepad { get; init; }
}

// Another way to start the same program - for Claude Code "continue the last conversation".
public sealed record AgentPluginVariant(string Id, string Title);

// Something on the gateway that shows a screen session (the browser's WebSocket): every screen.* event of it.
public interface IAgentScreenListener
{
    Task OnFrameAsync(AgentFrame frame);

    Task OnClosedAsync();
}

// One stream of the tunnel on the gateway: the bytes the machine behind the agent sends, and its end.
public interface IAgentTunnelListener
{
    Task OnDataAsync(ReadOnlyMemory<byte> data);

    void OnClosed();
}

// Something on the gateway that shows a terminal session (the browser's WebSocket).
public interface IAgentTerminalListener
{
    Task OnDataAsync(ReadOnlyMemory<byte> data);

    Task OnExitAsync(int? code);
}

public sealed class AgentLink : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly WebSocket _socket;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<AgentFrame>> _pending = new();
    private readonly ConcurrentDictionary<string, IAgentTerminalListener> _terminals = new();
    private readonly ConcurrentDictionary<string, IAgentScreenListener> _screens = new();
    private readonly ConcurrentDictionary<string, IAgentTunnelListener> _tunnels = new();
    private readonly TaskCompletionSource<AgentHello> _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _closed = new();
    private long _nextId;

    private AgentLink(WebSocket socket, string fingerprint, ILogger logger)
    {
        _socket = socket;
        Fingerprint = fingerprint;
        _logger = logger;
    }

    public string Fingerprint { get; }

    // When this connection was made.
    public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;

    public bool IsOpen => _socket.State == WebSocketState.Open && !_closed.IsCancellationRequested;

    public AgentHello Hello => _hello.Task.Result;

    // Matgate opens the connection to an agent it can reach (host, port, the agent's token): the pool of agents asks for it.
    public static async Task<AgentLink> ConnectAsync(string host, int port, string token, bool ignoreCertificate, string fingerprint, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException("The agent connection has no host.");
        }

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        // Trimmed: pasted tokens often bring a space or a line break along.
        socket.Options.SetRequestHeader("Authorization", "Bearer " + (token ?? "").Trim());
        if (ignoreCertificate)
        {
            socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        var address = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        var uri = new Uri($"wss://{address}:{(port is > 0 and <= 65535 ? port : 7488)}/matgate");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await socket.ConnectAsync(uri, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or System.Net.Http.HttpRequestException)
        {
            socket.Dispose();
            var text = exception.ToString();
            if (text.Contains("401", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The agent refused the token - check the connection password.");
            }

            if (text.Contains("RemoteCertificate", StringComparison.OrdinalIgnoreCase) || text.Contains("SSL", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The agent's certificate is not trusted - tick \"Ignore certificate\" for a self-signed one.");
            }

            throw new InvalidOperationException($"The agent at {host}:{port} cannot be reached.");
        }

        var link = new AgentLink(socket, fingerprint, logger);
        _ = Task.Run(link.ReceiveLoopAsync, CancellationToken.None);
        var hello = await link._hello.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        logger.LogInformation("Agent {Name} ({Os}, {Version}) connected with {Count} plugins.", hello.Name, hello.Os, hello.Version, hello.Plugins.Count);
        return link;
    }

    // A connection the agent opened itself (it knows Matgate's address): the same as one Matgate opens, once the
    // agent has introduced itself.
    public static async Task<AgentLink> AttachAsync(WebSocket socket, ILogger logger, CancellationToken cancellationToken)
    {
        var link = new AgentLink(socket, "attached", logger);
        _ = Task.Run(link.ReceiveLoopAsync, CancellationToken.None);
        var hello = await link._hello.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        logger.LogInformation("Agent {Name} ({Os}, {Version}) connected itself with {Count} plugins.", hello.Name, hello.Os, hello.Version, hello.Plugins.Count);
        return link;
    }

    // Ends when the connection does.
    public Task Completion => Task.Delay(Timeout.Infinite, _closed.Token).ContinueWith(_ => { }, TaskScheduler.Default);

    public void ListenTunnel(string id, IAgentTunnelListener listener) => _tunnels[id] = listener;

    public void StopListeningTunnel(string id) => _tunnels.TryRemove(id, out _);

    public async Task<AgentFrame> RequestAsync(string op, JsonObject? data = null, ReadOnlyMemory<byte> payload = default, CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<AgentFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            await SendAsync(new AgentFrame { Id = id, Kind = "req", Op = op, Data = data, Payload = payload }, cancellationToken);
            var response = await answer.Task.WaitAsync(RequestTimeout, cancellationToken);
            if (response.Error is not null)
            {
                throw new InvalidOperationException(response.Error);
            }

            return response;
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The agent did not answer in time.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task SendEventAsync(string op, JsonObject data, ReadOnlyMemory<byte> payload = default)
    {
        return SendAsync(new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload }, CancellationToken.None);
    }

    public void Listen(string session, IAgentTerminalListener listener) => _terminals[session] = listener;

    public void StopListening(string session, IAgentTerminalListener listener)
    {
        _terminals.TryRemove(new KeyValuePair<string, IAgentTerminalListener>(session, listener));
    }

    public void ListenScreen(string session, IAgentScreenListener listener) => _screens[session] = listener;

    public void StopListeningScreen(string session, IAgentScreenListener listener)
    {
        _screens.TryRemove(new KeyValuePair<string, IAgentScreenListener>(session, listener));
    }

    private async Task SendAsync(AgentFrame frame, CancellationToken cancellationToken)
    {
        if (!IsOpen)
        {
            throw new InvalidOperationException("The connection to the agent is closed.");
        }

        // The other side refuses a message over the limit and drops the whole connection with every session on it: what a viewer makes of a frame (the session field added, a text
        // that grows when it is escaped) is measured as it goes out, and only that frame fails - for the caller, who ends that viewer's session.
        var message = AgentWire.Encode(frame);
        if (message.Length > AgentWire.MaxMessageBytes)
        {
            throw new InvalidOperationException("The message is too large.");
        }

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
        }
        catch (WebSocketException)
        {
            throw new InvalidOperationException("The connection to the agent was lost.");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                var frame = await AgentWire.ReceiveAsync(_socket, _closed.Token);
                if (frame is null)
                {
                    break;
                }

                switch (frame.Kind)
                {
                    case "res" when _pending.TryGetValue(frame.Id, out var answer):
                        answer.TrySetResult(frame);
                        break;
                    case "evt" when frame.Op == "hello":
                        _hello.TrySetResult(ParseHello(frame));
                        break;
                    case "evt" when frame.Op == "pty.data" && _terminals.TryGetValue(frame.Text("session") ?? "", out var listener):
                        await listener.OnDataAsync(frame.Payload);
                        break;
                    case "evt" when frame.Op == "pty.exit" && _terminals.TryRemove(frame.Text("session") ?? "", out var ended):
                        await ended.OnExitAsync(frame.Data?["code"]?.GetValue<int>());
                        break;
                    case "evt" when frame.Op == "tcp.data" && _tunnels.TryGetValue(frame.Text("id") ?? "", out var stream):
                        await stream.OnDataAsync(frame.Payload);
                        break;
                    case "evt" when frame.Op == "tcp.close" && _tunnels.TryRemove(frame.Text("id") ?? "", out var gone):
                        gone.OnClosed();
                        break;
                    // desk.* is the handshake of a desk host (docs/thixdesk-plan.md): it goes to that session's viewer like the screen does.
                    case "evt" when (frame.Op.StartsWith("screen.", StringComparison.Ordinal) || frame.Op.StartsWith("desk.", StringComparison.Ordinal)) && _screens.TryGetValue(frame.Text("session") ?? "", out var screen):
                        // Queued by the listener: a slow browser must not hold up this connection.
                        await screen.OnFrameAsync(frame);
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or InvalidDataException)
        {
            _logger.LogInformation("Agent connection ended: {Message}", exception.Message);
        }
        finally
        {
            _closed.Cancel();
            _hello.TrySetException(new InvalidOperationException("The agent closed the connection before introducing itself."));
            foreach (var answer in _pending.Values)
            {
                answer.TrySetException(new InvalidOperationException("The connection to the agent was lost."));
            }

            foreach (var listener in _terminals.Values)
            {
                _ = listener.OnExitAsync(null);
            }

            _terminals.Clear();
            foreach (var screen in _screens.Values)
            {
                _ = screen.OnClosedAsync();
            }

            _screens.Clear();
            foreach (var stream in _tunnels.Values)
            {
                stream.OnClosed();
            }

            _tunnels.Clear();
        }
    }

    private static AgentHello ParseHello(AgentFrame frame)
    {
        var plugins = new List<AgentPlugin>();
        if (frame.Data?["plugins"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                var variants = (item["variants"] as JsonArray ?? [])
                    .OfType<JsonObject>()
                    .Select(variant => new AgentPluginVariant(variant["id"]?.GetValue<string>() ?? "", variant["title"]?.GetValue<string>() ?? ""))
                    .Where(variant => variant.Id.Length > 0)
                    .ToList();
                plugins.Add(new AgentPlugin(
                    item["id"]?.GetValue<string>() ?? "",
                    item["kind"]?.GetValue<string>() ?? "",
                    item["title"]?.GetValue<string>() ?? "",
                    variants)
                {
                    Microphone = item["microphone"]?.GetValue<bool>() ?? false,
                    Gamepad = item["gamepad"]?.GetValue<bool>() ?? false,
                });
            }
        }

        return new AgentHello(
            frame.Text("name") ?? "",
            frame.Text("version") ?? "",
            frame.Text("machine") ?? "",
            frame.Text("user") ?? "",
            frame.Text("os") ?? "",
            plugins,
            frame.Data?["autoUpdate"]?.GetValue<bool>() ?? false,
            frame.Data?["canUpdate"]?.GetValue<bool>() ?? false)
        {
            Platform = frame.Text("platform") is { Length: > 0 } platform ? platform : "win-x64",
            DeskFeatures = frame.Data?["deskFeatures"] is JsonArray features
                ? [.. features.Select(feature => feature is JsonValue value && value.TryGetValue<string>(out var text) ? text : "").Where(feature => feature.Length > 0).Distinct().Take(16)]
                : [],
        };
    }

    // Ends the connection the polite way (step 13: a relay node lets a host's session leg go when the session is over): what was sent before goes out, the close frame follows, and the
    // other side has "wait" to answer it before the socket is cut.
    public async Task CloseAsync(TimeSpan wait)
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var cancel = new CancellationTokenSource(wait);
                await _sendLock.WaitAsync(cancel.Token);
                try
                {
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel.Token);
                }
                finally
                {
                    _sendLock.Release();
                }
            }

            await Completion.WaitAsync(wait);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        _closed.Cancel();
        try
        {
            _socket.Abort();
        }
        catch (ObjectDisposedException)
        {
        }

        _socket.Dispose();
    }
}
