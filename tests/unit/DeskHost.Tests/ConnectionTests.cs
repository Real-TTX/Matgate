using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Matgate.Agent;
using Xunit;

namespace Matgate.DeskHost.Tests;

// One event that is not what it should be must not end the connection (and with it every session on it): a viewer that sends a field of the wrong type is dropped, not followed by a restart.
public sealed class ConnectionTests
{
    // A plugin that takes events and fails on the one called "x.boom" the way a read of a wrongly typed field does.
    private sealed class FailingPlugin : IAgentPlugin
    {
        public List<string> Seen { get; } = [];

        public void Describe(JsonArray plugins, JsonObject hello)
        {
        }

        public bool Answers(string op) => false;

        public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public bool TakesEvent(string op) => op.StartsWith("x.", StringComparison.Ordinal);

        public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
        {
            lock (Seen)
            {
                Seen.Add(frame.Op);
            }

            return frame.Op switch
            {
                "x.boom" => throw new InvalidOperationException("An element of type 'String' cannot be converted to a 'System.Int64'."),
                "x.format" => throw new FormatException(),
                "x.cast" => throw new InvalidCastException(),
                "x.json" => throw new System.Text.Json.JsonException(),
                _ => Task.CompletedTask,
            };
        }

        public void Detached(Func<AgentFrame, Task> send)
        {
        }
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    [Fact]
    public async Task An_event_that_throws_because_of_its_content_is_dropped_and_the_connection_goes_on()
    {
        // Two ends of a loopback connection (a kernel buffer between them: a write does not wait for the other side to read).
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        var accepting = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await accepting;
        using var agentSocket = WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true });
        using var peer = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false });

        var plugin = new FailingPlugin();
        var lines = new List<string>();
        var sink = AgentLog.Sink;
        AgentLog.Sink = line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }
        };
        using var restore = new Restore(() => AgentLog.Sink = sink);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // The peer reads what the agent says (its hello).
        _ = Task.Run(async () =>
        {
            try
            {
                while (await AgentWire.ReceiveAsync(peer, stop.Token) is not null)
                {
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        });
        var running = new Connection(agentSocket, new AgentCoreConfig { Name = "t" }, "1", [plugin]).RunAsync(stop.Token);

        foreach (var op in new[] { "x.boom", "x.format", "x.cast", "x.json", "x.fine" })
        {
            await AgentWire.SendAsync(peer, new AgentFrame { Kind = "evt", Op = op, Data = new JsonObject { ["seq"] = "abc" } }, stop.Token);
        }

        // The event after the broken ones still arrives, and the connection has not ended.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (plugin.Seen)
            {
                if (plugin.Seen.Contains("x.fine"))
                {
                    break;
                }
            }

            await Task.Delay(20);
        }

        lock (plugin.Seen)
        {
            Assert.Equal(["x.boom", "x.format", "x.cast", "x.json", "x.fine"], plugin.Seen);
        }

        // Dropped, but not silently: the log says which event and why (a mistake of the plugin looks the same as a wrong field).
        lock (lines)
        {
            Assert.Contains(lines, line => line.Contains("Event x.boom dropped: InvalidOperationException"));
            Assert.Contains(lines, line => line.Contains("Event x.format dropped: FormatException"));
        }

        Assert.False(running.IsCompleted);
        await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", stop.Token);
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
