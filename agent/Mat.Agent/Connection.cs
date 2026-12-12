using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Matgate.Agent;

// One connection from Matgate (or to it). Requests are answered concurrently (a file copy must not hold up a
// terminal); every send goes through one lock, because a WebSocket takes one message at a time.
//
// What the agent offers is the list of plugins it is given (IAgentPlugin): the connection itself only says hello and
// passes on what comes in. The plugins belong to this connection - one with state per connection (the tunnel) is made
// anew for every connection.
public sealed class Connection(WebSocket socket, AgentCoreConfig config, string version, IReadOnlyList<IAgentPlugin> plugins)
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Told once the hello is out: the sender of this connection (the same one the plugins get), for a program that sends on it by itself - the desk host's desk.relayFailed (step 13).
    public Action<Func<AgentFrame, Task>>? Opened { get; init; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(Hello());
            Opened?.Invoke(SendAsync);
            while (socket.State == WebSocketState.Open)
            {
                var frame = await AgentWire.ReceiveAsync(socket, cancellationToken);
                if (frame is null)
                {
                    break;
                }

                switch (frame.Kind)
                {
                    case "req":
                        _ = Task.Run(() => AnswerAsync(frame, cancellationToken), cancellationToken);
                        break;
                    case "evt":
                        // In order, as it came: a stream must not be reordered.
                        if (plugins.FirstOrDefault(plugin => plugin.TakesEvent(frame.Op)) is { } taker)
                        {
                            try
                            {
                                await taker.EventAsync(frame, SendAsync);
                            }
                            catch (Exception exception) when (exception is InvalidOperationException or FormatException or System.Text.Json.JsonException or InvalidCastException
                                or ArgumentException or OverflowException && exception is not ObjectDisposedException)
                            {
                                // One event that is not what it should be (a field of the wrong type) is dropped; it must not end the connection and with it every session on it.
                                // A mistake of the plugin itself looks the same from here, so it is written down (rarely): there is something to find it by.
                                AgentLog.WriteLimited("event-dropped:" + frame.Op + ":" + exception.GetType().Name,
                                    $"Event {frame.Op} dropped: {exception.GetType().Name}: {exception.Message}");
                            }
                        }

                        break;
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or InvalidDataException)
        {
            // Gone - the sessions keep running for the next connection.
        }
        finally
        {
            foreach (var plugin in plugins)
            {
                plugin.Detached(SendAsync);
            }
        }
    }

    private async Task AnswerAsync(AgentFrame request, CancellationToken cancellationToken)
    {
        AgentFrame response;
        try
        {
            if (request.Op == "hello")
            {
                response = Hello(request.Id);
            }
            else if (plugins.FirstOrDefault(plugin => plugin.Answers(request.Op)) is { } answering)
            {
                response = await answering.AnswerAsync(request, SendAsync, cancellationToken);
            }
            else
            {
                throw new InvalidOperationException("The agent does not offer this.");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            response = new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Error = Explain(exception) };
        }

        try
        {
            await SendAsync(response);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException)
        {
        }
    }

    private AgentFrame Hello(long id = 0)
    {
        var offered = new JsonArray();
        var data = new JsonObject
        {
            ["protocol"] = AgentWire.ProtocolVersion,
            ["version"] = version,
            ["name"] = string.IsNullOrWhiteSpace(config.Name) ? Environment.MachineName : config.Name,
            ["machine"] = Environment.MachineName,
            ["user"] = Environment.UserName,
            ["os"] = RuntimeInformation.OSDescription,
            ["plugins"] = offered,
            // Whether Matgate may push updates without being asked, and whether this agent can take them: the updates plugin says.
            ["autoUpdate"] = false,
            ["canUpdate"] = false,
            // Which build this is - an update has to be the one for this system.
            ["platform"] = AgentPlatform.Id,
        };
        foreach (var plugin in plugins)
        {
            plugin.Describe(offered, data);
        }

        return new AgentFrame { Id = id, Kind = id == 0 ? "evt" : "res", Op = "hello", Data = data };
    }

    private async Task SendAsync(AgentFrame frame)
    {
        await _sendLock.WaitAsync();
        try
        {
            await AgentWire.SendAsync(socket, frame, CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // The sentence a person sees in Matgate. The machine's own messages may name local paths, so only
    // the kinds of failure that are the user's to fix are passed on as they are.
    private static string Explain(Exception exception) => exception switch
    {
        InvalidOperationException => exception.Message,
        FileNotFoundException or DirectoryNotFoundException => "This path does not exist.",
        UnauthorizedAccessException => "No permission for this path on the machine.",
        IOException => "The file is in use or could not be written.",
        _ => "The agent could not do this.",
    };
}
