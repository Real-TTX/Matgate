using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Mat.Desk.Server;
using Mat.Remote.Contracts.Desk;
using Matgate.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Matgate.Desk.Tests;

// "Unbeaufsichtigter Zugriff" (docs/thixdesk-plan.md step 9.3), the server's part: an app registers the device it is about to install the agent on - for the signed-in person
// or one of their groups -, the agent attaches with the token it got, and the device shows in the Desk-API's list of exactly those who may use it.
public sealed partial class DeskEndpointTests
{
    private async Task<MatgateUser> AddUserAsync(string name, bool manageServers = false)
    {
        var user = new MatgateUser { UserName = name, DisplayName = name, CanManageServers = manageServers };
        await _store.UpdateUsersAsync(users => users.Add(user));
        return user;
    }

    private async Task<UserGroup> AddGroupAsync(string name, params MatgateUser[] members)
    {
        var group = new UserGroup { Name = name, MemberIds = members.Select(member => member.Id).ToList() };
        await _store.UpdateGroupsAsync(groups => groups.Add(group));
        return group;
    }

    private Task<HttpResponseMessage> RegisterDeviceAsync(string? token, DeviceRequest? body) =>
        _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, token, body));

    private async Task<DeviceResponse> RegisterOkAsync(string token, string name = "BUERO-PC", Guid? group = null, string? replace = null)
    {
        var response = await RegisterDeviceAsync(token, new DeviceRequest(name, "windows", "0.1.0", group, replace));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        return (await response.Content.ReadFromJsonAsync<DeviceResponse>(DeskApi.Json))!;
    }

    private static async Task<string> ErrorOfAsync(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>();

    private async Task<DeviceEntry[]> DevicesAsync(string token)
    {
        var response = await _http.SendAsync(Get(DeskApi.DevicesPath, token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!;
    }

    private async Task<DeskGroupEntry[]> GroupsAsync(string token)
    {
        var response = await _http.SendAsync(Get(DeskApi.GroupsPath, token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeskGroupEntry[]>(DeskApi.Json))!;
    }

    // The agent on the machine, attaching itself to the server with the token it was given (the same way as an installed agent with a server address does).
    private async Task<Peer> AttachDeviceAsync(DeviceResponse device, string name = "BUERO-PC")
    {
        var (socket, refused) = await ConnectAsync(DeskApi.AttachPath, device.AgentToken);
        Assert.Null(refused);
        var peer = new Peer(socket!);
        await peer.HelloAsync(name);
        return peer;
    }

    private async Task<DeskSessionEntry[]> WaitForSessionsAsync(string token)
    {
        await Rig.Until(() => SessionsAsync(token).GetAwaiter().GetResult().Length > 0);
        return await SessionsAsync(token);
    }

    [Fact]
    public async Task A_server_that_takes_devices_says_so_in_its_info()
    {
        var info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);

        Assert.Contains(DeskApi.FeatureScreen, info!.Features);
        Assert.Contains(DeskApi.FeatureUnattended, info.Features);
    }

    [Fact]
    public async Task Registering_a_device_needs_the_sign_in_of_ThixDesk_and_a_name()
    {
        var body = new DeviceRequest("BUERO-PC", "windows", "0.1.0", null, null);
        foreach (var token in new string?[] { null, "", "mgd_wrong", Token(_anna, "thixgate") })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await RegisterDeviceAsync(token, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get(DeskApi.DevicesPath, token))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get(DeskApi.GroupsPath, token))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath("123456789"), token))).StatusCode);
        }

        var anna = Token(_anna);
        foreach (var name in new string?[] { null, "", "   ", "\u0007\u0001" })
        {
            var response = await RegisterDeviceAsync(anna, new DeviceRequest(name, "windows", null, null, null));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("bad_request", await ErrorOfAsync(response));
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await RegisterDeviceAsync(anna, null)).StatusCode);
        Assert.Empty(await DevicesAsync(anna));
    }

    [Fact]
    public async Task A_device_is_assigned_to_the_person_who_registered_it_and_nobody_else_sees_it()
    {
        var anna = Token(_anna);
        var bernd = Token(_bernd);

        var device = await RegisterOkAsync(anna, "Büro-PC");

        Assert.Equal(DeskApi.IdLength, device.DeskId.Length);
        Assert.True(device.AgentToken.Length >= 32, "the agent's token is long enough to attach with");
        Assert.DoesNotContain(DeskApi.QuickTokenPrefix, device.AgentToken);
        Assert.Equal((DeviceAssignment.User, null), (device.Assigned, device.GroupName));

        // It is an ordinary agent connection of Matgate: the person's own, without an address (the agent connects to Matgate itself).
        var server = Assert.Single(await _store.GetServersAsync());
        Assert.Equal((ServerProtocol.Agent, "Büro-PC", _anna.Id, _anna.Id, "", device.AgentToken), (server.Protocol, server.Name, server.OwnerUserId, server.DeskRegisteredById, server.Host, server.Password));

        var own = Assert.Single(await DevicesAsync(anna));
        Assert.Equal((device.DeskId, "Büro-PC", "windows", false, DeviceAssignment.User), (own.DeskId, own.Name, own.Os, own.Online, own.Assigned));
        Assert.Empty(await DevicesAsync(bernd));

        // Offline it is in nobody's list of sessions; once the agent attaches, in Anna's alone - Bernd may not even see that there is one.
        Assert.Empty(await SessionsAsync(anna));
        using var agent = (await AttachDeviceAsync(device, "Büro-PC")).Socket;
        var entry = Assert.Single(await WaitForSessionsAsync(anna));
        Assert.Equal((device.DeskId, "device", "Büro-PC", false), (entry.DeskId, entry.Kind, entry.Name, entry.Busy));
        Assert.Empty(await SessionsAsync(bernd));
        Assert.True((await DevicesAsync(anna)).Single().Online);

        // Bernd who knows the id still reaches nothing: the same answer as for an id that does not exist.
        var (viewer, refused) = await ConnectAsync(DeskApi.ScreenPath(device.DeskId), bernd);
        Assert.Null(viewer);
        Assert.Equal(HttpStatusCode.NotFound, refused);
        // Anna reaches it - without a question at the machine, because for a device Matgate's rights are what counts.
        var (own2, refusedOwn) = await ConnectAsync(DeskApi.ScreenPath(device.DeskId) + "?session=http-session-dev1", anna);
        Assert.Null(refusedOwn);
        own2!.Dispose();
    }

    [Fact]
    public async Task A_device_for_a_group_is_for_its_members_and_the_person_who_made_it_may_take_it_away()
    {
        var cara = await AddUserAsync("cara");
        var dora = await AddUserAsync("dora");
        var group = await AddGroupAsync("Büro", _anna, _bernd);
        await AddGroupAsync("Geschäftsleitung", cara);
        var anna = Token(_anna);
        var bernd = Token(_bernd);

        Assert.Equal([("Büro", group.Id)], (await GroupsAsync(anna)).Select(entry => (entry.Name, entry.Id)));
        Assert.Equal(["Geschäftsleitung"], (await GroupsAsync(Token(cara))).Select(entry => entry.Name));
        Assert.Empty(await GroupsAsync(Token(dora)));

        var device = await RegisterOkAsync(anna, "Empfang", group.Id);

        Assert.Equal((DeviceAssignment.Group, "Büro"), (device.Assigned, device.GroupName));
        var server = Assert.Single(await _store.GetServersAsync());
        Assert.Null(server.OwnerUserId);
        Assert.Equal(_anna.Id, server.DeskRegisteredById);
        var grant = Assert.Single(await _store.GetGrantsAsync());
        Assert.Equal((AccessTargetKind.Server, server.Id, AccessPrincipalKind.Group, group.Id, AccessLevel.Connect), (grant.TargetKind, grant.TargetId, grant.PrincipalKind, grant.PrincipalId, grant.Level));
        Assert.Equal("Büro", (await DevicesAsync(anna)).Single().GroupName);
        // Only who registered it lists it as theirs, also when a colleague may use it.
        Assert.Empty(await DevicesAsync(bernd));

        using var agent = (await AttachDeviceAsync(device, "Empfang")).Socket;
        Assert.Single(await WaitForSessionsAsync(anna));
        Assert.Single(await WaitForSessionsAsync(bernd));
        // Not a member of the group: nothing.
        Assert.Empty(await SessionsAsync(Token(cara)));
        Assert.Empty(await SessionsAsync(Token(dora)));

        // A colleague may not take it away; the person who made it may.
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(device.DeskId), bernd))).StatusCode);
        Assert.Single(await _store.GetServersAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(device.DeskId), anna))).StatusCode);
        Assert.Empty(await _store.GetServersAsync());
        Assert.Empty(await _store.GetGrantsAsync());
    }

    [Fact]
    public async Task A_group_that_does_not_exist_or_that_the_person_is_not_in_is_refused_the_same_way()
    {
        var cara = await AddUserAsync("cara");
        var others = await AddGroupAsync("Geschäftsleitung", cara);
        var anna = Token(_anna);

        foreach (var id in new[] { others.Id, Guid.NewGuid() })
        {
            var response = await RegisterDeviceAsync(anna, new DeviceRequest("PC", "windows", null, id, null));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("unknown_group", await ErrorOfAsync(response));
        }

        Assert.Empty(await _store.GetServersAsync());
    }

    [Fact]
    public async Task A_device_that_is_registered_again_keeps_its_id_and_gets_a_new_token_and_the_old_one_stops_working()
    {
        var anna = Token(_anna);
        var first = await RegisterOkAsync(anna, "Büro-PC");
        using var firstAgent = (await AttachDeviceAsync(first)).Socket;

        var second = await RegisterOkAsync(anna, "Büro-PC neu", replace: first.DeskId);

        Assert.Equal(first.DeskId, second.DeskId);
        Assert.NotEqual(first.AgentToken, second.AgentToken);
        Assert.Equal("Büro-PC neu", Assert.Single(await DevicesAsync(anna)).Name);
        Assert.Single(await _store.GetServersAsync());

        var (stale, refused) = await ConnectAsync(DeskApi.AttachPath, first.AgentToken);
        Assert.Null(stale);
        Assert.Equal(HttpStatusCode.Unauthorized, refused);
        using var agent = (await AttachDeviceAsync(second, "Büro-PC neu")).Socket;
        Assert.Single(await WaitForSessionsAsync(anna));

        // Somebody else's device, or none: not found, and nothing changes.
        foreach (var (token, id) in new[] { (Token(_bernd), first.DeskId), (anna, "999999999") })
        {
            var response = await RegisterDeviceAsync(token, new DeviceRequest("x", "windows", null, null, id));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("unknown_device", await ErrorOfAsync(response));
        }

        Assert.Equal(second.AgentToken, Assert.Single(await _store.GetServersAsync()).Password);
    }

    [Fact]
    public async Task Taking_a_device_away_removes_its_connection_its_id_and_its_token()
    {
        var anna = Token(_anna);
        var device = await RegisterOkAsync(anna);
        var agent = await AttachDeviceAsync(device);
        Assert.Single(await WaitForSessionsAsync(anna));

        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(device.DeskId), anna))).StatusCode);

        Assert.Empty(await _store.GetServersAsync());
        Assert.Empty(await DevicesAsync(anna));
        Assert.True(await agent.ClosedAsync(), "the agent's connection is let go");
        agent.Socket.Dispose();
        var (stale, refused) = await ConnectAsync(DeskApi.AttachPath, device.AgentToken);
        Assert.Null(stale);
        Assert.Equal(HttpStatusCode.Unauthorized, refused);
        Assert.Empty(await SessionsAsync(anna));
        // Gone is gone: the same call again, an id that was never one, something that is no id.
        foreach (var id in new[] { device.DeskId, "999999999", "abc" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(id), anna))).StatusCode);
        }
    }

    [Fact]
    public async Task One_person_may_have_ten_devices_and_not_an_eleventh()
    {
        var anna = Token(_anna);
        for (var count = 0; count < DeskDeviceLimits.PerPerson; count++)
        {
            await RegisterOkAsync(anna, "PC " + count);
        }

        var response = await RegisterDeviceAsync(anna, new DeviceRequest("PC 11", "windows", null, null, null));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("too_many_devices", await ErrorOfAsync(response));
        Assert.Equal(DeskDeviceLimits.PerPerson, (await DevicesAsync(anna)).Length);
        // The limit is the person's own: another person is not held up by it.
        await RegisterOkAsync(Token(_bernd));
    }

    [Fact]
    public async Task Registering_and_removing_a_device_are_in_the_journal_and_the_names_are_cleaned()
    {
        var anna = Token(_anna);

        var device = await RegisterOkAsync(anna, "  Büro\u0007-PC ");
        await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(device.DeskId), anna));

        var journal = _app.Services.GetRequiredService<IDeskAudit>().Recent(10);
        Assert.Equal(["Desk device removed", "Desk device registered"], journal.Select(entry => entry.Kind));
        Assert.All(journal, entry => Assert.Equal(("anna", device.DeskId, "device"), (entry.UserName, entry.DeskId, entry.HostKind)));
        Assert.Equal("Büro-PC", device.Name);
    }

    [Fact]
    public async Task A_group_device_is_for_the_members_alone_not_for_server_managers_and_not_for_entries_on_all_connections()
    {
        var eve = await AddUserAsync("eve", manageServers: true);
        var frank = await AddUserAsync("frank");
        var helpdesk = await AddGroupAsync("Helpdesk", frank);
        await _store.UpdateGrantsAsync(grants => grants.Add(new AccessGrant
        {
            TargetKind = AccessTargetKind.All,
            PrincipalKind = AccessPrincipalKind.Group,
            PrincipalId = helpdesk.Id,
            Level = AccessLevel.Connect,
        }));
        var group = await AddGroupAsync("Büro", _anna, _bernd);
        var device = await RegisterOkAsync(Token(_anna), "Empfang", group.Id);
        using var agent = (await AttachDeviceAsync(device, "Empfang")).Socket;

        Assert.Single(await WaitForSessionsAsync(Token(_anna)));
        Assert.Single(await WaitForSessionsAsync(Token(_bernd)));
        foreach (var outsider in new[] { eve, frank })
        {
            Assert.Empty(await SessionsAsync(Token(outsider)));
            var (viewer, refused) = await ConnectAsync(DeskApi.ScreenPath(device.DeskId), Token(outsider));
            Assert.Null(viewer);
            Assert.Equal(HttpStatusCode.NotFound, refused);
        }
    }

    [Fact]
    public async Task A_device_needs_the_rights_to_make_a_connection_of_that_kind()
    {
        var group = await AddGroupAsync("Büro", _anna, _bernd);
        var nobody = await AddUserAsync("dora");
        var manager = await AddUserAsync("mara", manageServers: true);
        var leitung = await AddGroupAsync("Leitung", nobody, manager);

        // Without "create connections" no device of one's own, without "manage connections" none for a group.
        foreach (var (user, groupId) in new (MatgateUser, Guid?)[] { (nobody, null), (nobody, leitung.Id), (manager, null), (_bernd, group.Id) })
        {
            var response = await RegisterDeviceAsync(Token(user), new DeviceRequest("PC", "windows", null, groupId, null));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("not_allowed", await ErrorOfAsync(response));
        }

        Assert.Empty(await _store.GetServersAsync());
        // The group device of someone who may manage connections, the own device of someone who may create them.
        await RegisterOkAsync(Token(manager), "Leitung-PC", leitung.Id);
        await RegisterOkAsync(Token(_bernd), "Bernds PC");
    }

    [Fact]
    public async Task A_device_that_is_registered_again_gets_the_assignment_that_was_chosen_now()
    {
        var anna = Token(_anna);
        var bernd = Token(_bernd);
        var group = await AddGroupAsync("Büro", _anna, _bernd);

        // Shared first, then "only mine": the colleague loses it, nothing of the group is left.
        var shared = await RegisterOkAsync(anna, "PC", group.Id);
        using (var agent = (await AttachDeviceAsync(shared, "PC")).Socket)
        {
            Assert.Single(await WaitForSessionsAsync(bernd));
        }

        var own = await RegisterOkAsync(anna, "PC", replace: shared.DeskId);
        Assert.Equal((DeviceAssignment.User, null), (own.Assigned, own.GroupName));
        var server = Assert.Single(await _store.GetServersAsync());
        Assert.Equal(_anna.Id, server.OwnerUserId);
        Assert.Empty(await _store.GetGrantsAsync());
        using (var agent = (await AttachDeviceAsync(own, "PC")).Socket)
        {
            Assert.Single(await WaitForSessionsAsync(anna));
            Assert.Empty(await SessionsAsync(bernd));
        }

        // And back: shared with the group again.
        var again = await RegisterOkAsync(anna, "PC", group.Id, replace: shared.DeskId);
        Assert.Equal((DeviceAssignment.Group, "Büro"), (again.Assigned, again.GroupName));
        Assert.Null(Assert.Single(await _store.GetServersAsync()).OwnerUserId);
        Assert.Equal(group.Id, Assert.Single(await _store.GetGrantsAsync()).PrincipalId);
        using var last = (await AttachDeviceAsync(again, "PC")).Socket;
        Assert.Single(await WaitForSessionsAsync(bernd));
    }

    [Fact]
    public async Task The_install_id_tells_two_computers_of_the_same_name_apart_and_comes_back_in_the_list()
    {
        var anna = Token(_anna);

        var first = await RegisterDeviceAsync(anna, new DeviceRequest("MacBook-Pro", "macos", null, null, null, " AB12-cd34 ef "));
        var second = await RegisterDeviceAsync(anna, new DeviceRequest("MacBook-Pro", "macos", null, null, null, new string('f', 100)));
        var plain = await RegisterDeviceAsync(anna, new DeviceRequest("MacBook-Pro", "macos", null, null, null));
        Assert.All(new[] { first, second, plain }, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        var devices = await DevicesAsync(anna);
        Assert.Equal(3, devices.Length);
        Assert.Equal([new string('f', 64), "ab12cd34ef", null], devices.Select(device => device.InstallId).OrderByDescending(id => id?.Length ?? -1).ThenBy(id => id));
        Assert.Equal("ab12cd34ef", (await _store.GetServersAsync()).Single(server => server.DeskInstallId.Length == 10).DeskInstallId);
    }
}
