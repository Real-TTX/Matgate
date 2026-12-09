using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Mat.Desk.Server.Tests;

// The library alone, as a server that is not Matgate would use it: AddDeskServer with its own store, journal and people, and MapDeskApi.
public sealed partial class DeskServerTests : IAsyncLifetime
{
    private const string Redirect = "http://127.0.0.1:50123/callback";
    private const string DeviceToken = "device-token-of-the-host-program";
    private readonly MemoryDesk _memory = new();
    private readonly MemoryDirectory _directory = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private Uri _base = null!;
    private int _attachCalls;
    // The clock of the permits (step 11): a test moves it to let a permit run out or a pause end.
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IDeskStore>(_memory);
        builder.Services.AddSingleton<IDeskAudit>(_memory);
        builder.Services.AddSingleton<IDeskDirectory>(_directory);
        builder.Services.AddSingleton(new DeskPermits(() => _now));
        builder.Services.AddDeskServer(options =>
        {
            options.PermanentAnswerTime = TimeSpan.FromMilliseconds(900);
            options.Kind = DeskApi.KindMatDesk;
            options.DefaultName = "MatDesk";
            options.Version = () => "9.9.9";
            options.AttachAgent = async context =>
            {
                Interlocked.Increment(ref _attachCalls);
                if (context.Request.Headers.Authorization.ToString() != "Bearer " + DeviceToken || !context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status418ImATeapot;
                    return;
                }

                // An installed device, the way a host program takes it in: its connection is the directory's from then on, until it ends.
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var link = await AgentLink.AttachAsync(socket, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, context.RequestAborted);
                _directory.Device = link;
                try
                {
                    await link.Completion.WaitAsync(context.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }
            };
        });
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapDeskApi();
        _app.MapDeskAppSignIn();
        await _app.StartAsync();
        _base = new Uri(_app.Urls.First());
        _http = new HttpClient { BaseAddress = _base };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    // The token an app has after its sign-in (the sign-in itself, the page that asks the person, is the host program's).
    private string Token(DeskPerson person, string app = DeskService.App)
    {
        var devices = _app.Services.GetRequiredService<AppDeviceStore>();
        var verifier = AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = AppDeviceStore.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var now = DateTimeOffset.UtcNow;
        var code = devices.CreateCode(person.Id, app, "TEST-PC", Redirect, challenge, now);
        return devices.AddDevice(devices.RedeemCode(code, verifier, Redirect, now)!, "127.0.0.1", now).Token;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? token = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: DeskApi.Json);
        }

        return request;
    }

    private async Task<QuickResponse> RegisterAsync(string? invite = null)
    {
        var response = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("KUNDE-PC", "windows", "1.0", invite), DeskApi.Json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
    }

    // A host on the wire: connected with its quick token, saying hello the way an agent does.
    private async Task<ClientWebSocket> ConnectHostAsync(string token, bool knowsModes = false, bool permanent = false)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.AttachPath}"), CancellationToken.None);
        await AgentWire.SendAsync(socket, new AgentFrame
        {
            Kind = "evt",
            Op = "hello",
            Data = new JsonObject
            {
                ["name"] = "KUNDE-PC",
                ["version"] = "test",
                ["machine"] = "KUNDE-PC",
                ["user"] = "kunde",
                ["os"] = "windows",
                ["plugins"] = new JsonArray(new JsonObject { ["id"] = "screen", ["kind"] = "screen", ["title"] = "Screen" }),
                // A program from this version says it knows the modes; an older one says nothing.
                // ... and one that can ask about permanent access (step 11) says so too.
                ["deskFeatures"] = permanent ? new JsonArray(DeskApi.HostFeatureViewMode, DeskApi.HostFeaturePermanent) : knowsModes ? new JsonArray(DeskApi.HostFeatureViewMode) : null,
            },
        }, CancellationToken.None);
        return socket;
    }

    private async Task<List<DeskSessionEntry>> SessionsAsync(string token)
    {
        var response = await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath, token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<DeskSessionEntry>>(DeskApi.Json))!;
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_host_program_that_cannot_make_devices_does_not_offer_them()
    {
        // MemoryDirectory leaves the device calls of IDeskDirectory at their defaults: this server shows the screen of quick hosts and takes no installed devices from apps.
        var info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.Contains(DeskApi.FeatureScreen, info!.Features);
        Assert.DoesNotContain(DeskApi.FeatureUnattended, info.Features);

        var token = Token(MemoryDirectory.Supporter);
        var register = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, token, new DeviceRequest("PC", "windows", null, null, null)));
        var list = await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath, token));
        var groups = await _http.SendAsync(Request(HttpMethod.Get, DeskApi.GroupsPath, token));

        Assert.Equal(HttpStatusCode.NotImplemented, register.StatusCode);
        Assert.Equal("not_supported", (await register.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotImplemented, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, groups.StatusCode);
        Assert.Empty((await groups.Content.ReadFromJsonAsync<DeskGroupEntry[]>(DeskApi.Json))!);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath("123456789"), token))).StatusCode);
    }

    [Fact]
    public async Task The_server_tells_what_it_calls_itself_and_which_kind_it_is()
    {
        var info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);

        Assert.Equal((DeskApi.Version, DeskApi.KindMatDesk, "MatDesk", "9.9.9", true), (info!.Api, info.Kind, info.Name, info.Version, info.QuickDesk));

        // The administrator's name wins over the default one.
        _app.Services.GetRequiredService<DeskSettingsStore>().Save(DeskApi.QuickInvite, "Support Schmoldt IT");
        info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.Equal(("Support Schmoldt IT", DeskApi.QuickInvite), (info!.Name, info.QuickDeskMode));
        // ... and it was kept in the host program's store.
        Assert.Equal(("invite", "Support Schmoldt IT"), (_memory.Settings.QuickDesk, _memory.Settings.DisplayName));
    }

    [Fact]
    public async Task A_host_gets_an_id_and_a_token_and_is_listed_for_the_supporter_whose_invitation_it_carries()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        var other = Token(MemoryDirectory.Pat);

        var invite = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, sue, new InviteRequest("Frau Müller")));
        Assert.Equal(HttpStatusCode.OK, invite.StatusCode);
        var created = (await invite.Content.ReadFromJsonAsync<InviteResponse>(DeskApi.Json))!;
        Assert.Equal(DeskApi.InviteLength, created.Code.Length);
        Assert.Equal([QuickDeskFiles.Windows, QuickDeskFiles.MacArm, QuickDeskFiles.MacIntel], created.Downloads.Keys.ToArray());
        // The invitation is in the host program's store.
        Assert.Equal(created.Code, Assert.Single(_memory.Invites).Code);

        var registered = await RegisterAsync(created.Code);
        Assert.Equal(DeskApi.IdLength, registered.DeskId.Length);
        Assert.StartsWith(DeskApi.QuickTokenPrefix, registered.AttachToken);
        using var socket = await ConnectHostAsync(registered.AttachToken);

        var seen = await EventuallyAsync(() => SessionsAsync(sue), list => list.Count > 0);
        var entry = Assert.Single(seen);
        Assert.Equal((registered.DeskId, "KUNDE-PC", "windows", "quick", created.Code, false), (entry.DeskId, entry.Name, entry.Os, entry.Kind, entry.Invite, entry.Busy));
        // Whoever has the right to see all sessions sees it too, another supporter does not.
        Assert.Single(await SessionsAsync(boss));
        Assert.Empty(await SessionsAsync(other));
    }

    [Fact]
    public async Task Without_a_token_or_with_the_token_of_a_person_who_is_gone_or_of_another_app_there_is_no_access()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath, "mgd_wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath, Token(MemoryDirectory.Supporter, app: "thixgate")))).StatusCode);
        // A person that is switched off.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath, Token(MemoryDirectory.Gone)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, null, new InviteRequest("x")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync(DeskApi.ScreenPath("123456789"))).StatusCode);
    }

    [Fact]
    public async Task A_screen_is_only_for_a_WebSocket()
    {
        var response = await _http.SendAsync(Request(HttpMethod.Get, DeskApi.ScreenPath("123456789"), Token(MemoryDirectory.Supporter)));

        // Not a WebSocket request: refused before anything is looked up.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task QuickDesk_can_be_switched_off_or_limited_to_invitations_and_the_asking_is_slowed()
    {
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();

        settings.Save(DeskApi.QuickOff, null);
        var off = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("PC", "windows", "1", null), DeskApi.Json);
        Assert.Equal((HttpStatusCode.Forbidden, "quickdesk_off"), (off.StatusCode, (await off.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>()));

        settings.Save(DeskApi.QuickInvite, null);
        var without = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("PC", "windows", "1", null), DeskApi.Json);
        Assert.Equal("invite_required", (await without.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        var unknown = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("PC", "windows", "1", "ZZZZ"), DeskApi.Json);
        Assert.Equal("invite_unknown", (await unknown.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());

        // Three have been counted; the tenth is the last that is let through, the eleventh is turned away.
        settings.Save(DeskApi.QuickOn, null);
        for (var count = 3; count < DeskQuickLimiter.PerMinute; count++)
        {
            Assert.Equal(HttpStatusCode.OK, (await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("PC", "windows", "1", null), DeskApi.Json)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("PC", "windows", "1", null), DeskApi.Json)).StatusCode);
    }

    [Fact]
    public async Task A_token_that_is_no_quick_token_is_the_host_programs_to_judge_and_a_wrong_quick_token_is_refused()
    {
        using var agent = new ClientWebSocket();
        agent.Options.SetRequestHeader("Authorization", "Bearer some-agent-token");
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => agent.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.AttachPath}"), CancellationToken.None));
        Assert.Contains("418", refused.Message + refused.InnerException?.Message);
        Assert.Equal(1, _attachCalls);

        using var wrong = new ClientWebSocket();
        wrong.Options.SetRequestHeader("Authorization", "Bearer " + DeskApi.QuickTokenPrefix + "unknown");
        var unauthorized = await Assert.ThrowsAsync<WebSocketException>(() => wrong.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.AttachPath}"), CancellationToken.None));
        Assert.Contains("401", unauthorized.Message + unauthorized.InnerException?.Message);
        Assert.Equal(1, _attachCalls);

        // Not a WebSocket request at all.
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync(DeskApi.AttachPath)).StatusCode);
    }

    [Fact]
    public async Task The_download_of_QuickDesk_is_open_but_slowed_and_an_unknown_invitation_is_not_found()
    {
        var unknown = await _http.GetAsync("/desk/quick/ZZZZ/windows");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("no-store", unknown.Headers.CacheControl?.ToString());

        // Every request counts, good code or not: the eleventh from one address is turned away.
        for (var count = 1; count < DeskDownloadLimiter.PerMinute; count++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/desk/quick/ZZZZ/windows")).StatusCode);
        }

        var tooMany = await _http.GetAsync("/desk/quick/ZZZZ/windows");
        Assert.Equal(HttpStatusCode.TooManyRequests, tooMany.StatusCode);
        Assert.Equal("60", tooMany.Headers.RetryAfter?.Delta?.TotalSeconds.ToString());
    }

    [Fact]
    public async Task An_invitation_is_refused_when_the_address_of_the_server_cannot_go_into_a_file_name()
    {
        // The default of the public address is the address of the request - here plain http on this computer, which is allowed; a long one or http elsewhere is not.
        var service = _app.Services.GetRequiredService<DeskService>();

        Assert.Equal(QuickDeskFiles.Problem.NotHttps, service.CreateInvite(MemoryDirectory.Supporter.Id, null, new Uri("http://desk.example.com")).Problem);
        Assert.Equal(QuickDeskFiles.Problem.NameTooLong, service.CreateInvite(MemoryDirectory.Supporter.Id, null, new Uri("https://" + new string('a', 180) + ".example.com")).Problem);
        Assert.Empty(_memory.Invites);
        Assert.Equal(QuickDeskFiles.Problem.None, service.CreateInvite(MemoryDirectory.Supporter.Id, null, new Uri("https://desk.example.com")).Problem);
        Assert.Single(_memory.Invites);
    }

    [Fact]
    public void An_id_is_nine_digits_and_the_registry_keeps_what_it_is_told_to_in_the_store()
    {
        var registry = new DeskRegistry(_memory);
        var invite = registry.CreateInvite(MemoryDirectory.Supporter.Id, "  Note\n");
        var device = Guid.NewGuid();
        var deviceId = registry.DeviceId(device);

        Assert.Equal("Note", invite.Note);
        Assert.Equal(DeskApi.IdLength, deviceId.Length);
        Assert.Equal(deviceId, _memory.DeviceIds[device]);
        Assert.Equal(device, new DeskRegistry(_memory).DeviceOf(deviceId));
        Assert.Contains(_memory.Invites, stored => stored.Code == invite.Code);
        Assert.True(new DeskRegistry(_memory).IsInviteValid(invite.Code.ToLowerInvariant()));
    }

    // ---- sign-in of the apps (MapDeskAppSignIn)

    private (string Code, string Verifier) Code(DeskPerson person, string app = DeskService.App)
    {
        var devices = _app.Services.GetRequiredService<AppDeviceStore>();
        var verifier = AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = AppDeviceStore.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (devices.CreateCode(person.Id, app, "TEST-PC", Redirect, challenge, DateTimeOffset.UtcNow), verifier);
    }

    [Fact]
    public async Task An_app_trades_its_code_for_a_token_in_the_format_the_apps_read_and_signs_itself_out()
    {
        var (code, verifier) = Code(MemoryDirectory.Boss);
        var response = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath, null, new AppTokenRequest(code, verifier, Redirect)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The format of the JSON, as ThixDesk and ThixGate read it (not only as the library's own type reads it back).
        var json = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var token = json["token"]!.GetValue<string>();
        Assert.StartsWith(AppDeviceStore.TokenPrefix, token);
        Assert.Equal(_memory.AppDevices.Single().Id, json["deviceId"]!.GetValue<Guid>());
        Assert.Equal((MemoryDirectory.Boss.Id, "boss", "boss"), (json["user"]!["id"]!.GetValue<Guid>(), json["user"]!["userName"]!.GetValue<string>(), json["user"]!["displayName"]!.GetValue<string>()));

        // The token works for the Desk-API ...
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath, token))).StatusCode);
        // ... the code does not work twice ...
        var again = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath, null, new AppTokenRequest(code, verifier, Redirect)));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), (again.StatusCode, (await again.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>()));

        // ... and signing out takes the device and its token away.
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.LogoutPath, token))).StatusCode);
        Assert.Empty(_memory.AppDevices);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.SessionsPath, token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.LogoutPath, token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.LogoutPath))).StatusCode);
    }

    [Fact]
    public async Task A_wrong_code_a_wrong_verifier_another_address_or_a_person_who_is_switched_off_get_no_token_and_any_app_can_sign_out()
    {
        var (code, verifier) = Code(MemoryDirectory.Supporter);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath, null, new AppTokenRequest(code, "wrong-verifier", Redirect)))).StatusCode);
        // The code is used up by a wrong try, as it is in the host program.
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath, null, new AppTokenRequest(code, verifier, Redirect)))).StatusCode);

        (code, verifier) = Code(MemoryDirectory.Supporter);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath, null, new AppTokenRequest(code, verifier, "http://127.0.0.1:1/other")))).StatusCode);
        (code, verifier) = Code(MemoryDirectory.Gone);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath, null, new AppTokenRequest(code, verifier, Redirect)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.TokenPath))).StatusCode);
        Assert.Empty(_memory.AppDevices);

        // A token of another app (ThixGate's) signs itself out too: logout is for every app.
        var gate = Token(MemoryDirectory.Supporter, app: "thixgate");
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.LogoutPath, gate))).StatusCode);
        Assert.Empty(_memory.AppDevices);
    }

    // ---- the way from a viewer to a host

    // A receive that was started by AssertSilentAsync and has not got anything yet: the next read goes on with it (a receive that is cancelled aborts the socket, so it is never cancelled).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClientWebSocket, Task<AgentFrame?>> PendingReads = new();

    private static async Task<AgentFrame> NextAsync(ClientWebSocket socket)
    {
        var receive = PendingReads.TryGetValue(socket, out var waiting) ? waiting : AgentWire.ReceiveAsync(socket, CancellationToken.None);
        PendingReads.Remove(socket);
        if (await Task.WhenAny(receive, Task.Delay(TimeSpan.FromSeconds(8))) != receive)
        {
            throw new TimeoutException("Nothing came on the socket in eight seconds.");
        }

        return await receive ?? throw new InvalidOperationException("The socket was closed.");
    }

    private static async Task<AgentFrame> ExpectAsync(ClientWebSocket socket, string op)
    {
        var frame = await NextAsync(socket);
        Assert.Equal(op, frame.Op);
        return frame;
    }

    private static Task SendAsync(ClientWebSocket socket, string op, JsonObject? data = null, string kind = "evt", long id = 0) =>
        AgentWire.SendAsync(socket, new AgentFrame { Kind = kind, Op = op, Id = id, Data = data }, CancellationToken.None);

    private async Task<ClientWebSocket> ConnectViewerAsync(string token, string deskId, string session, string extraQuery = "")
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.ScreenPath(deskId)}?session={session}{extraQuery}"), CancellationToken.None);
        return socket;
    }

    [Fact]
    public async Task A_viewer_reaches_a_QuickDesk_host_through_the_handshake_and_the_session_is_in_the_journal()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var registered = await RegisterAsync();
        using var host = await ConnectHostAsync(registered.AttachToken);
        await EventuallyAsync(() => SessionsAsync(sue), list => list.Count > 0);
        using var viewer = await ConnectViewerAsync(sue, registered.DeskId, "session-1");

        // The viewer greets; the host hears it with what only the server can say.
        await SendAsync(viewer, DeskOps.Hello);
        var hello = await ExpectAsync(host, DeskOps.Hello);
        Assert.Equal(("session-1", "Sue Support"), (hello.Data!["session"]!.GetValue<string>(), hello.Data["viewer"]!.GetValue<string>()));
        Assert.Equal("MatDesk", hello.Data["server"]!.GetValue<string>());

        // The host's answer reaches the viewer, and only then does the screen open.
        await SendAsync(host, DeskOps.Accepted, new JsonObject { ["session"] = "session-1" });
        await ExpectAsync(viewer, DeskOps.Accepted);
        var open = await ExpectAsync(host, "screen.open");
        Assert.Equal("req", open.Kind);
        await SendAsync(host, "screen.open", new JsonObject { ["width"] = 1280, ["height"] = 720 }, kind: "res", id: open.Id);
        Assert.Equal(1280, (await ExpectAsync(viewer, "screen.ready")).Data!["width"]!.GetValue<int>());

        await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await ExpectAsync(host, "screen.close");
        var log = await EventuallyAsync(() => Task.FromResult(_memory.Recent(5)), entries => entries.Any(item => item.Ended is not null));
        var entry = Assert.Single(log);
        Assert.Equal(("accepted", registered.DeskId, "sue", "quick"), (entry.Outcome, entry.DeskId, entry.UserName, entry.HostKind));
    }

    [Fact]
    public async Task An_installed_device_the_host_program_took_in_is_listed_and_opened_for_the_person_with_the_rights_the_directory_gave()
    {
        var sue = Token(MemoryDirectory.Supporter);
        var pat = Token(MemoryDirectory.Pat);
        using var device = await ConnectHostAsync(DeviceToken);
        var offered = await EventuallyAsync(() => SessionsAsync(sue), list => list.Count > 0);
        var entry = Assert.Single(offered);
        Assert.Equal(("device", "Buchhaltung", DeskApi.IdLength), (entry.Kind, entry.Name, entry.DeskId.Length));
        Assert.Equal(entry.DeskId, Assert.Single(await SessionsAsync(pat)).DeskId);
        Assert.Equal(1, _attachCalls);

        // No question to anybody at the machine: the server answers for it, and the screen opens at once.
        using var viewer = await ConnectViewerAsync(pat, entry.DeskId, "session-2");
        await SendAsync(viewer, DeskOps.Hello);
        await ExpectAsync(viewer, DeskOps.Accepted);
        var open = await ExpectAsync(device, "screen.open");
        await SendAsync(device, "screen.open", new JsonObject { ["width"] = 800 }, kind: "res", id: open.Id);
        await ExpectAsync(viewer, "screen.ready");

        // The directory said Pat may only watch: the input does not reach the device, the acknowledgement of the picture does.
        await SendAsync(viewer, "screen.input", new JsonObject { ["session"] = "session-2", ["x"] = 1 });
        await SendAsync(viewer, "screen.ack", new JsonObject { ["session"] = "session-2", ["seq"] = 7 });
        Assert.Equal(7, (await ExpectAsync(device, "screen.ack")).Data!["seq"]!.GetValue<int>());

        // A device that is not there is not found.
        using var unknown = new ClientWebSocket();
        unknown.Options.SetRequestHeader("Authorization", "Bearer " + pat);
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => unknown.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.ScreenPath("999999999")}"), CancellationToken.None));
        Assert.Contains("404", refused.Message + refused.InnerException?.Message);
    }
}
