using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Mat.Desk.Server;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Matgate.Desk.Tests;

// A WebSocket pair over a socket pair: the one end plays the host or the viewer, the other is handed to Matgate.
internal sealed class SocketPair : IDisposable
{
    private readonly TcpClient _a;
    private readonly TcpClient _b;

    private SocketPair(TcpClient a, TcpClient b)
    {
        _a = a;
        _b = b;
        Client = WebSocket.CreateFromStream(a.GetStream(), isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        Server = WebSocket.CreateFromStream(b.GetStream(), isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
    }

    public WebSocket Client { get; }

    public WebSocket Server { get; }

    public static async Task<SocketPair> CreateAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var a = new TcpClient { NoDelay = true };
            await a.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var b = await listener.AcceptTcpClientAsync();
            b.NoDelay = true;
            return new SocketPair(a, b);
        }
        finally
        {
            listener.Stop();
        }
    }

    public void Dispose()
    {
        Client.Dispose();
        Server.Dispose();
        _a.Dispose();
        _b.Dispose();
    }
}

// One end of a screen or agent wire, as a test sees it: frames in, frames out - with a timeout, so that a frame that never comes fails the test
// instead of hanging it.
internal sealed class Peer(WebSocket socket)
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);

    public WebSocket Socket { get; } = socket;

    public Task SendAsync(string op, JsonObject? data = null, string kind = "evt", long id = 0) =>
        AgentWire.SendAsync(Socket, new AgentFrame { Kind = kind, Op = op, Id = id, Data = data }, CancellationToken.None);

    // One read at a time stays under way: a read that is given up (the wait ran out) would abort the socket, so it is kept for the next ask.
    private Task<AgentFrame?>? _pending;

    // The next frame; null when the socket was closed. Fails the test when none comes in time.
    public async Task<AgentFrame?> NextAsync(TimeSpan? timeout = null)
    {
        _pending ??= ReadAsync();
        var frame = await _pending.WaitAsync(timeout ?? Wait);
        _pending = null;
        return frame;
    }

    private async Task<AgentFrame?> ReadAsync()
    {
        try
        {
            var frame = await AgentWire.ReceiveAsync(Socket, CancellationToken.None);
            if (frame is null && Socket.State == WebSocketState.CloseReceived)
            {
                // The server closed: answer, as a client does.
                await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }

            return frame;
        }
        catch (WebSocketException)
        {
            return null;
        }
    }

    // The next frame, which must be this one.
    public async Task<AgentFrame> ExpectAsync(string op)
    {
        var frame = await NextAsync() ?? throw new InvalidOperationException($"The socket closed while waiting for {op}.");
        Assert.Equal(op, frame.Op);
        return frame;
    }

    // True when nothing arrives within the time (or the socket closes).
    public async Task<bool> QuietAsync(TimeSpan time)
    {
        try
        {
            return await NextAsync(time) is null;
        }
        catch (TimeoutException)
        {
            return true;
        }
    }

    public async Task<bool> ClosedAsync()
    {
        while (true)
        {
            var frame = await NextAsync();
            if (frame is null)
            {
                return true;
            }
        }
    }

    // What a host says first: its name and the plugins it offers.
    public Task HelloAsync(string name = "KUNDE-PC", bool screen = true)
    {
        var plugins = new JsonArray();
        if (screen)
        {
            plugins.Add(new JsonObject { ["id"] = "screen", ["kind"] = "screen", ["title"] = "Screen" });
        }

        return SendAsync("hello", new JsonObject
        {
            ["name"] = name,
            ["version"] = "test",
            ["machine"] = name,
            ["user"] = "kunde",
            ["os"] = "windows",
            ["plugins"] = plugins,
        });
    }

    public static JsonObject Data(string session, params (string Key, JsonNode? Value)[] more)
    {
        var data = new JsonObject { ["session"] = session };
        foreach (var (key, value) in more)
        {
            data[key] = value;
        }

        return data;
    }
}

// Matgate's desk side on a folder of its own, with a clock a test turns.
internal sealed class Rig : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly List<SocketPair> _pairs = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _running = [];

    public Rig(Func<string>? newId = null, TimeSpan? helloTimeout = null, TimeSpan? answerTimeout = null)
    {
        Folder = Path.Combine(Path.GetTempPath(), "matgate-desk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        Store = new DeskJsonStore(Folder);
        Registry = new DeskRegistry(Store, () => Now, newId);
        Settings = new DeskSettingsStore(Store);
        Relay = new DeskRelay(Registry, Settings, Store, new DeskServerOptions(), NullLogger<DeskRelay>.Instance)
        {
            HelloTimeout = helloTimeout ?? TimeSpan.FromSeconds(10),
            AnswerTimeout = answerTimeout ?? TimeSpan.FromSeconds(30),
        };
        Agents = new AgentClientPool(NullLogger<AgentClientPool>.Instance);
    }

    public string Folder { get; }

    public DateTimeOffset Now { get; set; } = Start;

    // Matgate's files for the desk side: the store and the journal are one object.
    public DeskJsonStore Store { get; }

    public DeskRegistry Registry { get; }

    public DeskSettingsStore Settings { get; }

    public DeskRelay Relay { get; }

    public AgentClientPool Agents { get; }

    public static MatgateUser User(string name, bool admin = false, bool seesAll = false) =>
        new() { UserName = name, DisplayName = name, IsAdmin = admin, CanSeeAllDesk = seesAll };

    // A host that registered and is connected: its fake end says hello.
    public async Task<(QuickHost Host, Peer Peer, Task Serving)> ConnectHostAsync(string? invite = null, string mode = DeskApi.QuickOn)
    {
        var registration = Registry.Register(new QuickRequest("KUNDE-PC", "windows", "1.0", invite), mode, "10.0.0.5");
        var host = registration.Host!;
        var pair = await SocketPair.CreateAsync();
        _pairs.Add(pair);
        var serving = Relay.ServeHostAsync(pair.Server, host, _stop.Token);
        _running.Add(serving);
        var peer = new Peer(pair.Client);
        await peer.HelloAsync();
        await Until(() => host.IsConnected);
        return (host, peer, serving);
    }

    public DeskTarget QuickTarget(QuickHost host) =>
        new(host.DeskId, host.Name, "quick", host.Link!, host.InviteOwnerId, WatchOnly: false);

    // A viewer's socket: Matgate's end is served by the relay, the fake viewer is the Peer.
    public async Task<(Peer Peer, Task Serving)> ConnectViewerAsync(DeskTarget target, DeskViewer viewer, string session = "viewer-session-1", string picture = "tiles", DeskScreenRequest? asked = null)
    {
        var pair = await SocketPair.CreateAsync();
        _pairs.Add(pair);
        var request = asked ?? new DeskScreenRequest(session, picture, "auto", "native", 0, 2560, 0, 0);
        var serving = Relay.ServeViewerAsync(pair.Server, viewer, target, request, _stop.Token);
        _running.Add(serving);
        return (new Peer(pair.Client), serving);
    }

    public static DeskViewer Viewer(MatgateUser user) => new(user.Id, user.UserName, user.DisplayName);

    public static DeskPerson Person(MatgateUser user) => MatgateDeskDirectory.PersonOf(user);

    public static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Peer.Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not come true.");
            }

            await Task.Delay(10);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var pair in _pairs)
        {
            pair.Dispose();
        }

        try
        {
            Task.WhenAll(_running).Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        if (Directory.Exists(Folder))
        {
            try
            {
                Directory.Delete(Folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

internal sealed class TestEnvironment(string root) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Test";

    public string ApplicationName { get; set; } = "Matgate.Desk.Tests";

    public string ContentRootPath { get; set; } = root;

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

internal static class Stores
{
    // Matgate's data store on a folder, as the server has it.
    public static JsonDataStore DataStore(string folder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matgate:DataDirectory"] = folder }).Build();
        return new JsonDataStore(configuration, new TestEnvironment(folder), NullLogger<JsonDataStore>.Instance, new SecretProtector(configuration, NullLogger<SecretProtector>.Instance));
    }
}
