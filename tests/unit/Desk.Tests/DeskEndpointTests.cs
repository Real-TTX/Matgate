using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Mat.Desk.Server;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Matgate.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Matgate.Desk.Tests;

// The Desk-API on a real listener: what an app, QuickDesk or a stranger sees at each address - no token, a wrong token, another app's token.
public sealed partial class DeskEndpointTests : IAsyncLifetime
{
    private const string Redirect = "http://127.0.0.1:50123/callback";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-desk-http-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private JsonDataStore _store = null!;
    private AppDeviceStore _devices = null!;
    private DeskSettingsStore _settings = null!;
    private Uri _base = null!;
    private MatgateUser _anna = null!;
    private MatgateUser _bernd = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _folder, EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["Matgate:DataDirectory"] = _folder;
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<SecretProtector>();
        builder.Services.AddSingleton<JsonDataStore>();
        builder.Services.AddSingleton<AgentClientPool>();
        builder.Services.AddMatgateDesk();
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapDeskEndpoints();
        await _app.StartAsync();
        _base = new Uri(_app.Urls.First());
        _http = new HttpClient { BaseAddress = _base };
        _store = _app.Services.GetRequiredService<JsonDataStore>();
        _devices = _app.Services.GetRequiredService<AppDeviceStore>();
        _settings = _app.Services.GetRequiredService<DeskSettingsStore>();

        _anna = new MatgateUser { UserName = "anna", DisplayName = "Anna Meier", CanCreateServers = true, CanManageServers = true };
        _bernd = new MatgateUser { UserName = "bernd", DisplayName = "Bernd", CanCreateServers = true };
        await _store.UpdateUsersAsync(users =>
        {
            users.Add(_anna);
            users.Add(_bernd);
        });
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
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

    private string Token(MatgateUser user, string app = "thixdesk")
    {
        var verifier = AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = AppDeviceStore.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var now = DateTimeOffset.UtcNow;
        var code = _devices.CreateCode(user.Id, app, "TEST-PC", Redirect, challenge, now);
        var pending = _devices.RedeemCode(code, verifier, Redirect, now)!;
        return _devices.AddDevice(pending, "127.0.0.1", now).Token;
    }

    private HttpRequestMessage Get(string path, string? token) => Request(HttpMethod.Get, path, token);

    private HttpRequestMessage Request(HttpMethod method, string path, string? token, object? body = null)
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

    private async Task<HttpResponseMessage> QuickAsync(string? invite = null, string name = "KUNDE-PC") =>
        await _http.SendAsync(Request(HttpMethod.Post, DeskApi.QuickPath, null, new QuickRequest(name, "windows", "1.0", invite)));

    // A WebSocket to Matgate with a token: the socket, or the status Matgate refused with.
    private async Task<(ClientWebSocket? Socket, HttpStatusCode? Refused)> ConnectAsync(string path, string? token)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (token is not null)
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        }

        var split = path.Split('?', 2);
        var uri = new UriBuilder(_base) { Scheme = "ws", Path = split[0], Query = split.Length > 1 ? split[1] : "" };
        using var cancel = new CancellationTokenSource(Peer.Wait);
        try
        {
            await socket.ConnectAsync(uri.Uri, cancel.Token);
            return (socket, null);
        }
        catch (WebSocketException)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            return (null, status);
        }
    }

    private async Task<DeskSessionEntry[]> SessionsAsync(string? token)
    {
        var response = await _http.SendAsync(Get(DeskApi.SessionsPath, token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<DeskSessionEntry[]>(DeskApi.Json) ?? [];
    }

    [Fact]
    public async Task The_info_is_open_to_everybody_and_says_what_the_server_is()
    {
        var info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);

        Assert.NotNull(info);
        Assert.Equal((1, "matgate", "Matgate", true, DeskApi.QuickOn), (info.Api, info.Kind, info.Name, info.QuickDesk, info.QuickDeskMode));
        Assert.Equal(["screen", "clipboard", "audio", "files", "h264", "viewmode", "pcid", "unattended", "quickdesk-unattended"], info.Features);
        Assert.False(string.IsNullOrEmpty(info.Version));

        _settings.Save(DeskApi.QuickOff, "Support Schmoldt IT");
        info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.Equal(("Support Schmoldt IT", false, DeskApi.QuickOff), (info!.Name, info.QuickDesk, info.QuickDeskMode));
    }

    [Fact]
    public async Task A_host_gets_an_id_a_token_and_the_time_the_id_lives_without_a_connection()
    {
        var response = await QuickAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var quick = await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json);

        Assert.Equal(DeskApi.IdLength, quick!.DeskId.Length);
        Assert.StartsWith(DeskApi.QuickTokenPrefix, quick.AttachToken);
        Assert.Equal(120, quick.ExpiresIfIdle);
    }

    [Fact]
    public async Task A_request_that_is_no_request_is_refused()
    {
        var empty = await _http.PostAsync(DeskApi.QuickPath, new StringContent("", Encoding.UTF8, "application/json"));
        var garbage = await _http.PostAsync(DeskApi.QuickPath, new StringContent("{ not json", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
    }

    [Fact]
    public async Task The_eleventh_request_of_a_minute_from_one_address_is_turned_away()
    {
        for (var count = 0; count < DeskQuickLimiter.PerMinute; count++)
        {
            Assert.Equal(HttpStatusCode.OK, (await QuickAsync()).StatusCode);
        }

        var response = await QuickAsync();
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("too_many_requests", (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task QuickDesk_off_gives_no_ids_and_only_with_an_invitation_asks_for_one()
    {
        _settings.Save(DeskApi.QuickOff, null);
        var off = await QuickAsync();
        Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
        Assert.Equal("quickdesk_off", (await off.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());

        _settings.Save(DeskApi.QuickInvite, null);
        var without = await QuickAsync();
        Assert.Equal(HttpStatusCode.Forbidden, without.StatusCode);
        Assert.Equal("invite_required", (await without.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        var unknown = await QuickAsync("ZZZZ");
        Assert.Equal("invite_unknown", (await unknown.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());

        var invite = await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, Token(_anna), new InviteRequest("Frau Müller")))).Content.ReadFromJsonAsync<InviteResponse>(DeskApi.Json);
        Assert.Equal(HttpStatusCode.OK, (await QuickAsync(invite!.Code)).StatusCode);
    }

    [Fact]
    public async Task Invitations_and_the_list_need_the_sign_in_of_an_app_and_a_users_own_invitation_is_theirs()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get(DeskApi.SessionsPath, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get(DeskApi.SessionsPath, "mgd_wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, null, new InviteRequest("x")))).StatusCode);
        // The other app's token is not for this (its sign-in question did not say so).
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get(DeskApi.SessionsPath, Token(_anna, "thixgate")))).StatusCode);

        var response = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, Token(_anna), new InviteRequest("Frau Müller")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var invite = (await response.Content.ReadFromJsonAsync<InviteResponse>(DeskApi.Json))!;
        Assert.Equal(DeskApi.InviteLength, invite.Code.Length);
        Assert.Equal("Frau Müller", invite.Note);
        Assert.Equal($"/desk/quick/{invite.Code}/windows", invite.Downloads["windows"]);
        Assert.True(invite.Expires > DateTimeOffset.UtcNow.AddDays(6));
    }

    [Fact]
    public async Task A_host_connects_with_its_token_and_only_the_supporter_with_the_invitation_sees_it()
    {
        var annaToken = Token(_anna);
        var berndToken = Token(_bernd);
        var invite = (await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, annaToken, new InviteRequest(null)))).Content.ReadFromJsonAsync<InviteResponse>(DeskApi.Json))!;
        var quick = (await (await QuickAsync(invite.Code)).Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;

        // Not connected yet: not in anybody's list.
        Assert.Empty(await SessionsAsync(annaToken));

        var (host, refused) = await ConnectAsync(DeskApi.AttachPath, quick.AttachToken);
        Assert.Null(refused);
        using var hostSocket = host!;
        var hostPeer = new Peer(hostSocket);
        await hostPeer.HelloAsync();

        await Rig.Until(() => SessionsAsync(annaToken).GetAwaiter().GetResult().Length == 1);
        var entry = Assert.Single(await SessionsAsync(annaToken));
        Assert.Equal((quick.DeskId, "quick", "KUNDE-PC", invite.Code, false), (entry.DeskId, entry.Kind, entry.Name, entry.Invite, entry.Busy));
        // Someone else's invitation is invisible.
        Assert.Empty(await SessionsAsync(berndToken));
    }

    [Fact]
    public async Task The_host_socket_wants_a_websocket_and_a_token_that_is_one()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Get(DeskApi.AttachPath, "mdq_whatever"))).StatusCode);

        var (none, refusedNone) = await ConnectAsync(DeskApi.AttachPath, "mdq_not-a-token-of-a-host");
        Assert.Null(none);
        Assert.Equal(HttpStatusCode.Unauthorized, refusedNone);

        // Neither a viewer's token nor a stranger's gets in as a host.
        var (viewer, refusedViewer) = await ConnectAsync(DeskApi.AttachPath, Token(_anna));
        Assert.Null(viewer);
        Assert.Equal(HttpStatusCode.Unauthorized, refusedViewer);
        var (nothing, refusedNothing) = await ConnectAsync(DeskApi.AttachPath, null);
        Assert.Null(nothing);
        Assert.Equal(HttpStatusCode.Unauthorized, refusedNothing);
    }

    [Fact]
    public async Task The_screen_socket_refuses_without_a_token_with_a_wrong_one_and_with_another_apps()
    {
        var quick = (await (await QuickAsync()).Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        var path = DeskApi.ScreenPath(quick.DeskId);

        foreach (var token in new string?[] { null, "", "mgd_wrong", "mdq_" + quick.AttachToken[4..], quick.AttachToken, Token(_anna, "thixgate") })
        {
            var (socket, refused) = await ConnectAsync(path, token);
            Assert.Null(socket);
            Assert.Equal(HttpStatusCode.Unauthorized, refused);
        }

        // A token that is right, but no host with this id: nothing there (and nothing said about which ids exist).
        var (unknown, refusedUnknown) = await ConnectAsync(DeskApi.ScreenPath("999999999"), Token(_anna));
        Assert.Null(unknown);
        Assert.Equal(HttpStatusCode.NotFound, refusedUnknown);
        var (notAnId, refusedNotAnId) = await ConnectAsync(DeskApi.ScreenPath("abc"), Token(_anna));
        Assert.Null(notAnId);
        Assert.Equal(HttpStatusCode.NotFound, refusedNotAnId);
        // The id of a host that has not connected (yet) is no host either.
        var (idle, refusedIdle) = await ConnectAsync(path, Token(_anna));
        Assert.Null(idle);
        Assert.Equal(HttpStatusCode.NotFound, refusedIdle);
    }

    [Fact]
    public async Task A_viewer_with_a_token_reaches_the_host_through_the_handshake_from_end_to_end()
    {
        var invite = (await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.InvitesPath, Token(_anna), new InviteRequest(null)))).Content.ReadFromJsonAsync<InviteResponse>(DeskApi.Json))!;
        var quick = (await (await QuickAsync(invite.Code)).Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        var (hostSocket, _) = await ConnectAsync(DeskApi.AttachPath, quick.AttachToken);
        using var hostOwner = hostSocket!;
        var host = new Peer(hostSocket!);
        await host.HelloAsync();
        await Rig.Until(() => SessionsAsync(Token(_anna)).GetAwaiter().GetResult().Length == 1);

        // The id may be typed as a person writes it.
        var (viewerSocket, refused) = await ConnectAsync(DeskApi.ScreenPath(quick.DeskId) + "?session=http-session-1&picture=tiles", Token(_anna));
        Assert.Null(refused);
        using var viewerOwner = viewerSocket!;
        var viewer = new Peer(viewerSocket!);

        await viewer.SendAsync(DeskOps.Hello);
        var hello = await host.ExpectAsync(DeskOps.Hello);
        Assert.Equal(("http-session-1", "Anna Meier", true), (hello.Text("session"), hello.Text("viewer"), hello.Bool("inviteOwner")));

        await host.SendAsync(DeskOps.Accepted, Peer.Data("http-session-1"));
        await viewer.ExpectAsync(DeskOps.Accepted);
        var open = await host.ExpectAsync("screen.open");
        await host.SendAsync("screen.open", new JsonObject { ["width"] = 640 }, kind: "res", id: open.Id);
        Assert.Equal(640, (await viewer.ExpectAsync("screen.ready")).Int("width"));

        // While a viewer has the host, the list says so.
        Assert.True((await SessionsAsync(Token(_anna))).Single().Busy);

        // A bad session name or picture is not served.
        var (badPicture, refusedPicture) = await ConnectAsync(DeskApi.ScreenPath(quick.DeskId) + "?picture=jpeg", Token(_anna));
        Assert.Null(badPicture);
        Assert.Equal(HttpStatusCode.BadRequest, refusedPicture);
    }

    [Fact]
    public void ThixDesk_is_an_app_that_may_sign_in_and_the_consent_of_the_other_app_is_unchanged()
    {
        Assert.True(AppClients.Allowed.ContainsKey("thixdesk"));
        Assert.True(AppClients.Allowed.ContainsKey("thixgate"));
        Assert.StartsWith(AppDeviceStore.TokenPrefix, Token(_anna));
    }

    // A reader of what an application's JSON is, for the shape of the answers.
    [Fact]
    public void The_shapes_on_the_wire_are_the_ones_of_the_plan()
    {
        var info = JsonSerializer.Serialize(new DeskInfo(1, "matgate", "M", "0.66.0", true, ["screen"]), DeskApi.Json);
        Assert.Contains("\"api\":1", info);
        Assert.Contains("\"quickDesk\":true", info);
        Assert.Contains("\"features\":[\"screen\"]", info);

        var quick = JsonSerializer.Serialize(new QuickResponse("123456789", "mdq_x", 120), DeskApi.Json);
        Assert.Equal("{\"deskId\":\"123456789\",\"attachToken\":\"mdq_x\",\"expiresIfIdle\":120}", quick);
        // The fixed id of a PC adds two fields, and only then.
        Assert.Equal("{\"deskId\":\"123456789\",\"attachToken\":\"mdq_x\",\"expiresIfIdle\":120,\"pcId\":true,\"keptDays\":90}", JsonSerializer.Serialize(new QuickResponse("123456789", "mdq_x", 120) { PcId = true, KeptDays = 90 }, DeskApi.Json));

        var entry = JsonSerializer.Serialize(new DeskSessionEntry("1", "n", "windows", "quick", DateTimeOffset.UnixEpoch, null, false), DeskApi.Json);
        Assert.Contains("\"deskId\":\"1\"", entry);
        Assert.DoesNotContain("invite", entry);
    }
}
