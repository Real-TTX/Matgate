extern alias MatgateServer;

using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using ServerAgents = MatgateServer::Matgate.Agent;
using ServerDesk = MatgateServer::Mat.Desk.Server;
using ServerModels = MatgateServer::Matgate.Models;
using ServerServices = MatgateServer::Matgate.Services;
using ServerWeb = MatgateServer::Matgate.Web;

namespace Matgate.DeskHost.Tests;

// A desk host (the agent's code) against Matgate's own server side - DeskRelay and the endpoints on a real listener - with a fake viewer.
public sealed partial class DeskHostEndToEndTests : IAsyncLifetime
{
    private const string Redirect = "http://127.0.0.1:50123/callback";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-deskhost-" + Guid.NewGuid().ToString("N"));
    private readonly List<CancellationTokenSource> _stops = [];
    private readonly List<Func<Task>> _cleanups = [];
    private WebApplication _app = null!;
    private ServerServices.JsonDataStore _store = null!;
    private ServerDesk.AppDeviceStore _devices = null!;
    private ServerDesk.DeskSettingsStore _settings = null!;
    private ServerDesk.IDeskAudit _journal = null!;
    private ServerDesk.DeskRegistry _registry = null!;
    private Uri _base = null!;
    private ServerModels.MatgateUser _anna = null!;
    private DateTimeOffset _serverNow = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _folder, EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["Matgate:DataDirectory"] = _folder;
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ServerServices.SecretProtector>();
        builder.Services.AddSingleton<ServerServices.JsonDataStore>();
        builder.Services.AddSingleton<ServerAgents.AgentClientPool>();
        // The registry runs on the clock of the test; the rest of the desk side is Matgate's.
        builder.Services.AddSingleton(_ => new ServerDesk.DeskRegistry(new ServerServices.DeskJsonStore(_folder), () => _serverNow));
        ServerServices.MatgateDesk.AddMatgateDesk(builder.Services);
        _app = builder.Build();
        _app.UseWebSockets();
        ServerWeb.EndpointMapping.MapDeskEndpoints(_app);
        await _app.StartAsync();
        _base = new Uri(_app.Urls.First());
        _store = _app.Services.GetRequiredService<ServerServices.JsonDataStore>();
        _devices = _app.Services.GetRequiredService<ServerDesk.AppDeviceStore>();
        _settings = _app.Services.GetRequiredService<ServerDesk.DeskSettingsStore>();
        _journal = _app.Services.GetRequiredService<ServerDesk.IDeskAudit>();
        _registry = _app.Services.GetRequiredService<ServerDesk.DeskRegistry>();
        _anna = new ServerModels.MatgateUser { UserName = "anna", DisplayName = "Anna Meier" };
        await _store.UpdateUsersAsync(users => users.Add(_anna));
    }

    public async Task DisposeAsync()
    {
        foreach (var stop in _stops)
        {
            stop.Cancel();
        }

        // What a test started next to Matgate (a relay node) goes first.
        foreach (var cleanup in _cleanups)
        {
            await cleanup();
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
        if (Directory.Exists(_folder))
        {
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // ---- the pieces of a test

    private sealed class Questions
    {
        public List<DeskRequest> Asked { get; } = [];

        public TaskCompletionSource<bool> Answer { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> Ask(DeskRequest request)
        {
            Asked.Add(request);
            Answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return Answer.Task;
        }
    }

    private sealed record Running(Matgate.Agent.Desk.DeskHost Host, Task Task, Questions Questions);

    // anonymous: the program shows anonymous connections as such (DeskHostOptions.AllowAnonymous), as QuickDesk does once its window has the label.
    private async Task<Running> StartHostAsync(string? invite = null, Func<DateTimeOffset>? clock = null, bool waitOnline = true, TimeSpan? retry = null, string? downloads = null, string? pcKey = null, TimeSpan? controlTimeout = null,
        bool anonymous = true, TimeSpan? relayConnectTimeout = null)
    {
        var questions = new Questions();
        var host = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions
        {
            Server = _base,
            Confirm = questions.Ask,
            Name = "KUNDE-PC",
            Version = "test",
            Invite = invite,
            RetryDelay = retry ?? TimeSpan.FromMilliseconds(100),
            Clock = clock,
            NewPassword = () => "Abc234",
            DownloadsFolder = downloads is null ? null : () => downloads,
            PcKeyProvider = pcKey is null ? null : _ => pcKey,
            ControlRequestTimeout = controlTimeout ?? TimeSpan.FromSeconds(60),
            AllowAnonymous = anonymous,
            RelayConnectTimeout = relayConnectTimeout ?? TimeSpan.FromSeconds(15),
        });
        var stop = new CancellationTokenSource();
        _stops.Add(stop);
        var task = host.RunAsync(stop.Token);
        if (waitOnline)
        {
            await Until(() => host.State == DeskState.Online && _registry.Find(host.DeskId)?.IsConnected == true);
        }

        return new Running(host, task, questions);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not come true.");
            }

            await Task.Delay(10);
        }
    }

    private string Token()
    {
        var verifier = ServerDesk.AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = ServerDesk.AppDeviceStore.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var now = DateTimeOffset.UtcNow;
        var code = _devices.CreateCode(_anna.Id, "thixdesk", "TEST-PC", Redirect, challenge, now);
        var pending = _devices.RedeemCode(code, verifier, Redirect, now)!;
        return _devices.AddDevice(pending, "127.0.0.1", now).Token;
    }

    private string InviteCode() => _registry.CreateInvite(_anna.Id, "Frau Mueller").Code;

    // The viewer's socket as ThixDesk opens it.
    private sealed class Viewer(ClientWebSocket socket)
    {
        private Task<AgentFrame?>? _pending;

        public ClientWebSocket Socket { get; } = socket;

        public Task SendAsync(string op, JsonObject? data = null, byte[]? payload = null) =>
            AgentWire.SendAsync(Socket, new AgentFrame { Kind = "evt", Op = op, Data = data, Payload = payload ?? [] }, CancellationToken.None);

        // Reads on until a frame with one of these ops.
        public async Task<AgentFrame> ExpectAnyAsync(CancellationToken cancellationToken, params string[] ops)
        {
            while (true)
            {
                _pending ??= ReadAsync();
                var frame = await _pending.WaitAsync(cancellationToken) ?? throw new InvalidOperationException($"The socket closed while waiting for {string.Join(" or ", ops)}.");
                _pending = null;
                if (ops.Contains(frame.Op))
                {
                    return frame;
                }
            }
        }

        // Reads on until the host's frame with this op (whatever else comes before - pictures, sound - is skipped).
        public async Task<AgentFrame> ExpectAnyAsync(string op)
        {
            // Each frame must come within Wait and the wanted one within a minute: a host that keeps sending pictures but never this frame must fail the test, not hang the run.
            using var overall = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            while (true)
            {
                _pending ??= ReadAsync();
                var frame = await _pending.WaitAsync(Wait, overall.Token) ?? throw new InvalidOperationException($"The socket closed while waiting for {op}.");
                _pending = null;
                if (frame.Op == op)
                {
                    return frame;
                }
            }
        }

        public async Task<AgentFrame> ExpectAsync(string op)
        {
            var frame = await NextAsync() ?? throw new InvalidOperationException($"The socket closed while waiting for {op}.");
            Assert.Equal(op, frame.Op);
            return frame;
        }

        // The next frame that is not statistics or a pointer; null when the socket closed.
        public async Task<AgentFrame?> NextAsync()
        {
            while (true)
            {
                _pending ??= ReadAsync();
                var frame = await _pending.WaitAsync(Wait);
                _pending = null;
                if (frame is null || !frame.Op.StartsWith("screen.", StringComparison.Ordinal) || frame.Op is "screen.ready" or ScreenTiles.Op or "screen.error")
                {
                    return frame;
                }
            }
        }

        // The next frame of any kind (the pictures too); null when the socket closed.
        public async Task<AgentFrame?> NextRawAsync()
        {
            _pending ??= ReadAsync();
            var frame = await _pending.WaitAsync(Wait);
            _pending = null;
            return frame;
        }

        private async Task<AgentFrame?> ReadAsync()
        {
            try
            {
                return await AgentWire.ReceiveAsync(Socket, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                return null;
            }
        }
    }

    private async Task<Viewer> OpenViewerAsync(string deskId, string session = "viewer-session-1", string picture = DeskApi.PictureTiles)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + Token());
        var uri = new UriBuilder(_base) { Scheme = "ws", Path = DeskApi.ScreenPath(deskId), Query = $"session={session}&picture={picture}" };
        using var cancel = new CancellationTokenSource(Wait);
        await socket.ConnectAsync(uri.Uri, cancel.Token);
        return new Viewer(socket);
    }

    // ---- the tests

    [Fact]
    public async Task A_host_asks_for_an_id_connects_and_a_viewer_with_the_right_password_and_a_yes_gets_the_screen_as_tiles()
    {
        var running = await StartHostAsync();
        var host = running.Host;
        Assert.Equal(DeskApi.IdLength, host.DeskId!.Length);
        Assert.Equal("Abc234", host.Password);

        var viewer = await OpenViewerAsync(host.DeskId);
        await viewer.SendAsync(DeskOps.Hello);
        var auth = await viewer.ExpectAsync(DeskOps.Auth);
        Assert.Equal((true, 3), (auth.Bool("passwordRequired"), auth.Int("attemptsLeft")));

        // A wrong password is asked again; the right one makes the person at the machine be asked - by name and by server.
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "wrong1" });
        Assert.Equal(2, (await viewer.ExpectAsync(DeskOps.Auth)).Int("attemptsLeft"));
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "Abc234" });
        await Until(() => running.Questions.Asked.Count == 1);
        var question = running.Questions.Asked.Single();
        Assert.Equal(("Anna Meier", "Matgate", false), (question.Viewer, question.Server, question.Invited));
        Assert.Equal("Anna Meier", host.Viewer);

        running.Questions.Answer.SetResult(true);
        await viewer.ExpectAsync(DeskOps.Accepted);
        var ready = await viewer.ExpectAsync("screen.ready");
        var (width, height) = (ready.Int("width"), ready.Int("height"));
        Assert.True(width > 0 && height > 0);

        var first = await viewer.ExpectAsync(ScreenTiles.Op);
        Assert.True(first.Bool("key"));
        Assert.Equal(width * height * 4, ScreenTiles.Unpack(first.Payload.Span, first.Int("width"), first.Int("height")).Length);
        await viewer.SendAsync("screen.ack", new JsonObject { ["seq"] = first.Long("seq") });
        var second = await viewer.ExpectAsync(ScreenTiles.Op);
        Assert.False(second.Bool("key"));
        Assert.True(second.Int("width") < width);

        // The viewer goes: the host is free again for the next one, and the journal has the session.
        await viewer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => host.Viewer is null);
        await Until(() => _journal.Recent(5).Any(entry => entry.Outcome == "accepted"));
    }

    // Reads on, acknowledging every picture on the way (the host waits for that), until the host's event with this op; null after a while.
    private static async Task<AgentFrame> AckUntilAsync(Viewer viewer, string op)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while (true)
        {
            var frame = await viewer.ExpectAnyAsync(deadline.Token, "screen.video", ScreenTiles.Op, op);
            if (frame.Op == op)
            {
                return frame;
            }

            await viewer.SendAsync("screen.ack", new JsonObject { ["seq"] = frame.Long("seq") });
        }
    }

    [Fact]
    public async Task A_viewer_that_asks_for_h264_gets_video_the_decoder_takes_and_can_go_back_to_tiles()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!, picture: DeskApi.PictureH264);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => running.Questions.Asked.Count == 1);
        running.Questions.Answer.SetResult(true);
        await viewer.ExpectAsync(DeskOps.Accepted);
        var ready = await viewer.ExpectAsync("screen.ready");

        // The host says which picture it makes (the monitor event), then the first video is a key frame with the parameter sets.
        var monitor = await AckUntilAsync(viewer, "screen.monitor");
        Assert.Equal(DeskApi.PictureH264, monitor.Text("picture"));
        var (videoWidth, videoHeight) = (monitor.Int("videoWidth"), monitor.Int("videoHeight"));
        Assert.True(videoWidth > 0 && videoHeight > 0);
        var first = await viewer.ExpectAnyAsync("screen.video");
        Assert.True(first.Bool("key"));
        Assert.Equal((videoWidth, videoHeight), (first.Int("width"), first.Int("height")));
        var types = NalTypes(first.Payload.Span);
        Assert.Contains(7, types);
        Assert.Contains(8, types);
        Assert.Contains(5, types);

        // The decoder of the viewer takes it - where Cisco's library can be had (Windows, macOS: fetched; elsewhere an installed one).
        var library = await TryGetDecoderLibraryAsync();
        if (library is not null)
        {
            using var decoder = Matgate.Display.Video.OpenH264Decoder.Open(library);
            var picture = new Matgate.Display.Video.BgrxPicture();
            Assert.Equal(Matgate.Display.Video.H264Result.Picture, decoder.Decode(first.Payload.Span, picture));
            Assert.Equal((videoWidth, videoHeight), (picture.Width, picture.Height));
            Assert.Contains(picture.Pixels.Where((_, index) => index % 4 != 3), value => value != 0);
        }

        // The viewer's decoder failed (or it wants tiles again): the host starts a new encoder, the monitor event says tiles, tiles follow.
        await viewer.SendAsync("screen.ack", new JsonObject { ["seq"] = first.Long("seq") });
        await viewer.SendAsync("screen.config", new JsonObject { ["picture"] = DeskApi.PictureTiles });
        var again = await AckUntilAsync(viewer, "screen.monitor");
        Assert.Equal(DeskApi.PictureTiles, again.Text("picture"));
        var tile = await viewer.ExpectAnyAsync(ScreenTiles.Op);
        Assert.True(tile.Bool("key"));
        Assert.Equal(ready.Int("width") * ready.Int("height") * 4, ScreenTiles.Unpack(tile.Payload.Span, tile.Int("width"), tile.Int("height")).Length);
    }

    [Fact]
    public async Task A_host_without_an_H264_encoder_sends_tiles_to_a_viewer_that_asked_for_h264_and_says_so()
    {
        Environment.SetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST_NO_H264", "1");
        try
        {
            var running = await StartHostAsync(invite: InviteCode());
            var viewer = await OpenViewerAsync(running.Host.DeskId!, picture: DeskApi.PictureH264);
            await viewer.SendAsync(DeskOps.Hello);
            await Until(() => running.Questions.Asked.Count == 1);
            running.Questions.Answer.SetResult(true);
            await viewer.ExpectAsync(DeskOps.Accepted);

            // No wait for screen.ready first: the host says which picture it makes (screen.monitor) as soon as its screen runs, and on a machine where the code is warm that can come before
            // the ready of the server - ExpectAsync skips a monitor event on its way, and the test then waited for it for ever (it failed in a run of all the tests, not on its own).
            var monitor = await AckUntilAsync(viewer, "screen.monitor");
            Assert.Equal(DeskApi.PictureTiles, monitor.Text("picture"));
            var tile = await viewer.ExpectAnyAsync(ScreenTiles.Op);
            Assert.True(tile.Bool("key"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST_NO_H264", null);
        }
    }

    // The types of the NAL units (the five low bits of the byte after a start code).
    private static List<int> NalTypes(ReadOnlySpan<byte> stream)
    {
        var types = new List<int>();
        for (var index = 0; index + 3 < stream.Length; index++)
        {
            if (stream[index] == 0 && stream[index + 1] == 0 && stream[index + 2] == 1)
            {
                types.Add(stream[index + 3] & 0x1F);
            }
        }

        return types;
    }

    private static async Task<string?> TryGetDecoderLibraryAsync()
    {
        if (Environment.GetEnvironmentVariable("MATGATE_OPENH264_DECODER") is { Length: > 0 } given)
        {
            return given;
        }

        if (Matgate.Display.Video.OpenH264Binary.ForThisSystem is null)
        {
            return null;
        }

        try
        {
            return await Matgate.Display.Video.OpenH264Binary.EnsureAsync(Path.Combine(Path.GetTempPath(), "matgate-openh264-tests"));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
        {
            return null;
        }
    }

    [Fact]
    public async Task The_person_ending_the_session_stops_the_screen_tells_the_viewer_and_leaves_the_host_free_for_the_next()
    {
        var running = await StartHostAsync();
        var host = running.Host;
        var viewer = await OpenViewerAsync(host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await viewer.ExpectAsync(DeskOps.Auth);
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "Abc234" });
        await Until(() => running.Questions.Asked.Count == 1);
        running.Questions.Answer.SetResult(true);
        await viewer.ExpectAsync(DeskOps.Accepted);
        await viewer.ExpectAsync("screen.ready");
        Assert.Equal("Anna Meier", host.Viewer);

        await host.EndSessionAsync();

        Assert.Null(host.Viewer);
        // The viewer is told that the screen ended (the pictures that were on their way may come first).
        AgentFrame? frame;
        do
        {
            frame = await viewer.NextRawAsync();
        }
        while (frame is not null && frame.Op != "screen.ended");
        Assert.NotNull(frame);
        // Free again: the viewer that was sent away leaves, and the next one (or the same, asking anew) is greeted and asked about again.
        await viewer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() =>
        {
            // free again once the server has noticed that the viewer left
            if (!_registry.TryBeginViewer(host.DeskId!))
            {
                return false;
            }

            _registry.EndViewer(host.DeskId!);
            return true;
        });
        var next = await OpenViewerAsync(host.DeskId!, "viewer-session-2");
        await next.SendAsync(DeskOps.Hello);
        Assert.True((await next.ExpectAsync(DeskOps.Auth)).Bool("passwordRequired"));
    }

    [Fact]
    public async Task The_supporter_with_the_invitation_is_asked_no_password_but_the_person_is_asked()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!);

        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => running.Questions.Asked.Count == 1);
        Assert.True(running.Questions.Asked.Single().Invited);

        running.Questions.Answer.SetResult(true);
        await viewer.ExpectAsync(DeskOps.Accepted);
        await viewer.ExpectAsync("screen.ready");
    }

    [Fact]
    public async Task The_person_at_the_machine_saying_no_is_what_the_viewer_hears_and_nothing_opens()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => running.Questions.Asked.Count == 1);

        running.Questions.Answer.SetResult(false);

        var denied = await viewer.ExpectAsync(DeskOps.Denied);
        Assert.Equal(DeskDeniedReasons.Declined, denied.Text("reason"));
        Assert.Null(await viewer.NextAsync());
        Assert.Null(running.Host.Viewer);
    }

    [Fact]
    public async Task Three_wrong_passwords_are_denied_and_the_next_viewer_waits_out_the_lock()
    {
        var running = await StartHostAsync();
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await viewer.ExpectAsync(DeskOps.Auth);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "wrong" + attempt });
            await viewer.ExpectAsync(DeskOps.Auth);
        }

        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "wrong3" });
        Assert.Equal(DeskDeniedReasons.Password, (await viewer.ExpectAsync(DeskOps.Denied)).Text("reason"));
        Assert.Empty(running.Questions.Asked);

        // Thirty seconds of lock: even the right password does not get a try.
        await Until(() => _registry.TryBeginViewer(running.Host.DeskId!));
        _registry.EndViewer(running.Host.DeskId!);
        var second = await OpenViewerAsync(running.Host.DeskId!, "viewer-session-2");
        await second.SendAsync(DeskOps.Hello);
        Assert.Equal(DeskDeniedReasons.Password, (await second.ExpectAsync(DeskOps.Denied)).Text("reason"));
    }

    [Fact]
    public async Task A_viewer_that_leaves_during_the_question_closes_the_question_at_the_machine()
    {
        var running = await StartHostAsync(invite: InviteCode());
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => running.Questions.Asked.Count == 1);
        var question = running.Questions.Asked.Single();

        await viewer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);

        await Until(() => question.Cancelled.IsCancellationRequested);
        Assert.Null(running.Host.Viewer);
    }

    [Fact]
    public async Task A_host_whose_connection_broke_comes_back_with_the_same_id()
    {
        var running = await StartHostAsync(retry: TimeSpan.FromMilliseconds(200));
        var id = running.Host.DeskId;
        var first = _registry.Find(id)!.Link!;

        first.Dispose();

        await Until(() => _registry.Find(id) is { IsConnected: true } found && !ReferenceEquals(found.Link, first));
        Assert.Equal(id, running.Host.DeskId);
        Assert.Equal(DeskState.Online, running.Host.State);
    }

    [Fact]
    public async Task A_host_whose_id_ran_out_on_the_server_asks_for_a_new_one()
    {
        var running = await StartHostAsync(retry: TimeSpan.FromMilliseconds(400));
        var id = running.Host.DeskId;

        _registry.Find(id)!.Link!.Dispose();
        // The server has noticed that the socket ended (the id's two minutes start then, by the clock of the server) ...
        await Until(() => _registry.Find(id)!.Link is null);
        // ... and before the host tries again, three minutes pass for the server: the id is gone.
        _serverNow = _serverNow.AddMinutes(3);

        await Until(() => running.Host.DeskId is { } now && now != id && running.Host.State == DeskState.Online);
        Assert.Null(_registry.Find(id));
        Assert.True(_registry.Find(running.Host.DeskId)!.IsConnected);
    }

    [Theory]
    [InlineData(DeskApi.QuickOff, null, "quickdesk_off")]
    [InlineData(DeskApi.QuickInvite, null, "invite_required")]
    [InlineData(DeskApi.QuickOn, "ZZZZ", "invite_unknown")]
    public async Task A_server_that_turns_the_host_away_leaves_it_failed_with_the_servers_reason(string mode, string? invite, string reason)
    {
        _settings.Save(mode, null);

        var running = await StartHostAsync(invite: invite, waitOnline: false);

        await running.Task.WaitAsync(Wait);
        Assert.Equal((DeskState.Failed, reason, null), (running.Host.State, running.Host.Problem, running.Host.DeskId));
    }

    [Theory]
    [InlineData("https://desk.example.com", true)]
    [InlineData("https://desk.example.com/desk", true)]
    [InlineData("http://127.0.0.1:7093", true)]
    [InlineData("http://localhost:7093", true)]
    [InlineData("http://desk.example.com", false)]
    [InlineData("http://192.168.1.5:7093", false)]
    [InlineData("https://user:secret@desk.example.com", false)]
    [InlineData("ftp://desk.example.com", false)]
    public void A_server_is_reached_over_https_and_http_only_on_this_machine(string server, bool allowed)
    {
        if (allowed)
        {
            Matgate.Agent.Desk.DeskHost.CheckServer(new Uri(server));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => Matgate.Agent.Desk.DeskHost.CheckServer(new Uri(server)));
        }
    }

    // ---- clipboard, sound and files (step 9.2 and 9.5)

    private async Task<(Running Running, Viewer Viewer)> AcceptedViewerAsync(string? downloads = null)
    {
        var running = await StartHostAsync(invite: InviteCode(), downloads: downloads);
        var viewer = await OpenViewerAsync(running.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => running.Questions.Asked.Count == 1);
        running.Questions.Answer.SetResult(true);
        await viewer.ExpectAsync(DeskOps.Accepted);
        return (running, viewer);
    }

    [Fact]
    public async Task The_viewer_is_told_what_the_host_allows_and_a_file_it_sends_lands_in_the_downloads_folder_through_the_server()
    {
        var downloads = Path.Combine(_folder, "Downloads");
        var (running, viewer) = await AcceptedViewerAsync(downloads);
        var notices = new List<DeskNotice>();
        running.Host.Notice += notice =>
        {
            lock (notices)
            {
                notices.Add(notice);
            }
        };

        var features = await viewer.ExpectAnyAsync(DeskSessionOps.Features);
        Assert.Equal((true, true, true), (features.Bool("clipboard"), features.Bool("files"), features.Bool("audio")));

        var bytes = Encoding.UTF8.GetBytes("Installer from the support.");
        await viewer.SendAsync("screen.clip.begin", new JsonObject
        {
            ["id"] = "t1",
            ["to"] = DeskSessionOps.ToDownloads,
            ["files"] = new JsonArray(new JsonObject { ["name"] = "..\\setup.txt", ["size"] = (double)bytes.Length }),
        });
        await viewer.SendAsync("screen.clip.chunk", new JsonObject { ["id"] = "t1", ["index"] = 0.0, ["offset"] = 0.0 }, bytes);
        await viewer.SendAsync("screen.clip.end", new JsonObject { ["id"] = "t1" });

        var done = await viewer.ExpectAnyAsync(DeskSessionOps.FileDone);
        Assert.Equal("setup.txt", done.Data!["files"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(downloads, "setup.txt")));
        lock (notices)
        {
            Assert.Contains(notices, notice => notice.Kind == DeskNoticeKind.FileReceived && notice.Path == Path.Combine(downloads, "setup.txt"));
        }
    }

    [Fact]
    public async Task A_host_that_does_not_take_files_says_so_and_a_viewer_that_sends_one_anyway_is_refused()
    {
        var downloads = Path.Combine(_folder, "Downloads");
        var (running, viewer) = await AcceptedViewerAsync(downloads);
        await viewer.ExpectAnyAsync(DeskSessionOps.Features);

        running.Host.Policy.Set(files: false);
        var changed = await viewer.ExpectAnyAsync(DeskSessionOps.Features);
        Assert.Equal((true, false, true), (changed.Bool("clipboard"), changed.Bool("files"), changed.Bool("audio")));

        await viewer.SendAsync("screen.clip.begin", new JsonObject { ["id"] = "t1", ["to"] = DeskSessionOps.ToDownloads, ["files"] = new JsonArray(new JsonObject { ["name"] = "x.txt", ["size"] = 1 }) });

        Assert.Equal(DeskFileRefusals.Off, (await viewer.ExpectAnyAsync(DeskSessionOps.FileFailed)).Text("reason"));
        Assert.False(Directory.Exists(downloads));
    }

    [Fact]
    public async Task The_machines_sound_comes_when_asked_for_and_stops_when_the_person_switches_it_off()
    {
        var (running, viewer) = await AcceptedViewerAsync();
        await viewer.ExpectAnyAsync("screen.ready");

        await viewer.SendAsync("screen.audio", new JsonObject { ["on"] = true, ["codec"] = "pcm" });
        var packet = await viewer.ExpectAnyAsync("screen.audio");
        Assert.Equal("pcm", packet.Text("codec"));
        Assert.NotEmpty(packet.Payload.ToArray());

        running.Host.Policy.Set(audio: false);
        var changed = await viewer.ExpectAnyAsync(DeskSessionOps.Features);
        Assert.False(changed.Bool("audio"));
    }

    // ---- the console ("matgate-agent desk")

    // The console's input: what a test types.
    private sealed class Typed : TextReader
    {
        private readonly System.Threading.Channels.Channel<string?> _lines = System.Threading.Channels.Channel.CreateUnbounded<string?>();

        public void Type(string? line) => _lines.Writer.TryWrite(line);

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.ReadAsync(cancellationToken);

        public override string? ReadLine() => _lines.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class Shown : StringWriter
    {
        public string Text
        {
            get
            {
                lock (this)
                {
                    return ToString();
                }
            }
        }
    }

    private (Typed Input, Shown Output, Task<int> Run) StartConsole(string? invite = null, params string[] passwords)
    {
        var input = new Typed();
        var output = new Shown();
        var queue = new Queue<string>(passwords.Length > 0 ? passwords : ["Abc234"]);
        var stop = new CancellationTokenSource();
        _stops.Add(stop);
        var run = new DeskConsole(input, output).RunAsync(_base, invite, "KUNDE-PC", "test", stop.Token, () => queue.Dequeue());
        return (input, output, run);
    }

    private static string Line(string text, string start) =>
        text.Split('\n').Select(line => line.TrimEnd('\r')).First(line => line.StartsWith(start, StringComparison.Ordinal));

    [Fact]
    public async Task The_console_shows_id_and_password_asks_on_the_console_and_lets_the_viewer_in_on_a_yes()
    {
        var (input, output, _) = StartConsole(InviteCode());
        await Until(() => output.Text.Contains("Online.  ID: "));
        var id = Line(output.Text, "Online.").Split("ID: ")[1].Split("   ")[0].Replace(" ", "");
        Assert.Contains("Password: Abc234", output.Text);

        var viewer = await OpenViewerAsync(id);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => output.Text.Contains("Allow? [y/N]"));
        Assert.Contains("Anna Meier from Matgate wants to control this PC (with the invitation of this program)", output.Text);

        input.Type("y");
        await viewer.ExpectAsync(DeskOps.Accepted);
        await viewer.ExpectAsync("screen.ready");
    }

    [Fact]
    public async Task Anything_but_yes_on_the_console_is_a_no()
    {
        var (input, output, _) = StartConsole(InviteCode());
        await Until(() => output.Text.Contains("Online.  ID: "));
        var id = Line(output.Text, "Online.").Split("ID: ")[1].Split("   ")[0].Replace(" ", "");

        var viewer = await OpenViewerAsync(id);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => output.Text.Contains("Allow? [y/N]"));
        input.Type("");

        Assert.Equal(DeskDeniedReasons.Declined, (await viewer.ExpectAsync(DeskOps.Denied)).Text("reason"));
    }

    [Fact]
    public async Task The_console_rolls_a_new_password_on_new_and_says_when_a_question_is_withdrawn()
    {
        var invite = InviteCode();
        var (input, output, _) = StartConsole(invite, "First1", "Second");
        await Until(() => output.Text.Contains("Password: First1"));

        input.Type("new");
        await Until(() => output.Text.Contains("Password: Second"));

        var id = Line(output.Text, "Online.").Split("ID: ")[1].Split("   ")[0].Replace(" ", "");
        var viewer = await OpenViewerAsync(id);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => output.Text.Contains("Allow? [y/N]"));
        await viewer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => output.Text.Contains("The question is withdrawn."));
    }

    [Fact]
    public async Task The_console_of_a_server_that_turns_it_away_ends_with_the_reason_and_status_1()
    {
        _settings.Save(DeskApi.QuickOff, null);
        var (_, output, run) = StartConsole();

        Assert.Equal(1, await run.WaitAsync(Wait));
        Assert.Contains("QuickDesk is switched off on this server.", output.Text);
    }

    [Fact]
    public async Task Typing_quit_stops_the_console_host()
    {
        var (input, output, run) = StartConsole();
        await Until(() => output.Text.Contains("Online.  ID: "));

        input.Type("quit");

        Assert.Equal(0, await run.WaitAsync(Wait));
    }
    [Fact]
    public async Task A_host_with_a_new_password_does_not_let_the_old_one_in()
    {
        var passwords = new Queue<string>(["Abc234", "Xyz789"]);
        var questions = new Questions();
        var host = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions
        {
            Server = _base,
            Confirm = questions.Ask,
            RetryDelay = TimeSpan.FromMilliseconds(100),
            NewPassword = () => passwords.Dequeue(),
        });
        var stop = new CancellationTokenSource();
        _stops.Add(stop);
        _ = host.RunAsync(stop.Token);
        await Until(() => host.State == DeskState.Online);
        Assert.Equal("Xyz789", host.NewPassword());

        var viewer = await OpenViewerAsync(host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await viewer.ExpectAsync(DeskOps.Auth);
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "Abc234" });
        Assert.Equal(2, (await viewer.ExpectAsync(DeskOps.Auth)).Int("attemptsLeft"));
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "Xyz789" });
        await Until(() => questions.Asked.Count == 1);
    }
}
