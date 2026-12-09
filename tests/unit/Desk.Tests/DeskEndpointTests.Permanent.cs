using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Mat.Desk.Server;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Xunit;

namespace Matgate.Desk.Tests;

// Step 11 (docs/thixdesk-plan.md), Matgate's part: what a device keeps of where it came from, the limit of the account as a setting, the administrator's overview, the agent's last
// time, the two new settings in desk-settings.json - and the offer from QuickDesk against Matgate's own users and rights.
public sealed partial class DeskEndpointTests
{
    private async Task<MatgateUser> AddAdminAsync(string name = "admin")
    {
        var user = new MatgateUser { UserName = name, DisplayName = "Admin " + name, IsAdmin = true };
        await _store.UpdateUsersAsync(users => users.Add(user));
        return user;
    }

    [Fact]
    public async Task A_device_made_for_an_app_keeps_its_origin_and_the_name_of_the_person_who_set_it_up()
    {
        var device = await RegisterOkAsync(Token(_anna), "BUERO-PC");

        var server = Assert.Single(await _store.GetServersAsync());
        Assert.Equal((DeviceOrigins.ThixDesk, "Anna Meier"), (server.DeskOrigin, server.DeskSupporter));
        var listed = Assert.Single(await DevicesAsync(Token(_anna)));
        Assert.Equal((device.DeskId, DeviceOrigins.ThixDesk, "Anna Meier"), (listed.DeskId, listed.Origin, listed.Supporter));
        Assert.NotNull(listed.Created);
        Assert.Null(listed.Owner);
    }

    [Fact]
    public async Task The_limit_of_the_account_is_the_setting_and_a_renewal_does_not_count()
    {
        _settings.Save(new DeskSettings { MaxDevicesPerAccount = 2 });
        var anna = Token(_anna);
        var first = await RegisterOkAsync(anna, "PC 1");
        await RegisterOkAsync(anna, "PC 2");

        var third = await RegisterDeviceAsync(anna, new DeviceRequest("PC 3", "windows", null, null, null));
        Assert.Equal((HttpStatusCode.Conflict, "too_many_devices"), (third.StatusCode, await ErrorOfAsync(third)));

        // The same device again (new token) is no new device.
        var renewed = await RegisterOkAsync(anna, "PC 1", replace: first.DeskId);
        Assert.NotEqual(first.AgentToken, renewed.AgentToken);
        Assert.Equal(2, (await DevicesAsync(anna)).Length);

        // A higher limit makes room.
        _settings.Save(new DeskSettings { MaxDevicesPerAccount = 3 });
        await RegisterOkAsync(anna, "PC 3");
    }

    [Fact]
    public async Task An_administrator_sees_every_device_with_its_owner_and_removes_one_and_the_connection_goes_with_it()
    {
        var admin = await AddAdminAsync();
        var anna = Token(_anna);
        var bernd = Token(_bernd);
        var made = await RegisterOkAsync(anna, "ANNAS-PC");
        await RegisterOkAsync(bernd, "BERNDS-PC");

        var all = (await (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath + "?scope=all", Token(admin)))).Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!;
        Assert.Equal(["anna", "bernd"], all.Select(entry => entry.Owner ?? "").Order().ToArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath + "?scope=all", anna))).StatusCode);
        // The overview is not the person's own list.
        Assert.Empty(await DevicesAsync(Token(admin)));

        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId) + "?scope=all", bernd))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId) + "?scope=all", Token(admin)))).StatusCode);
        var left = Assert.Single(await _store.GetServersAsync());
        Assert.Equal("BERNDS-PC", left.Name);
        Assert.DoesNotContain(await _store.GetGrantsAsync(), grant => grant.TargetId != left.Id && grant.TargetKind == AccessTargetKind.Server);
        Assert.Empty(await DevicesAsync(anna));
    }

    [Fact]
    public async Task The_agent_of_a_device_is_told_to_remove_itself_when_the_device_is_taken_away()
    {
        var anna = Token(_anna);
        var device = await RegisterOkAsync(anna, "BUERO-PC");
        var agent = await AttachDeviceAsync(device);
        using var socket = agent.Socket;
        await WaitForSessionsAsync(anna);

        // The agent listens, as a real one does all the time (what is on its way to a program that is not reading can be lost when the connection is let go).
        var reading = agent.NextAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(device.DeskId), anna))).StatusCode);

        var seen = new List<string>();
        AgentFrame? instruction;
        while ((instruction = await reading) is not null && instruction.Op != DeskOps.Uninstall)
        {
            seen.Add(instruction.Op);
            reading = agent.NextAsync();
        }

        Assert.True(instruction is not null, "The socket closed without the instruction; saw: " + string.Join(", ", seen));
        Assert.Equal("removed", instruction!.Data!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_last_time_an_agent_was_connected_is_kept_and_shown()
    {
        var anna = Token(_anna);
        var device = await RegisterOkAsync(anna, "BUERO-PC");
        Assert.Null((await DevicesAsync(anna)).Single().LastSeen);

        var agent = await AttachDeviceAsync(device);
        await WaitForSessionsAsync(anna);
        var online = (await DevicesAsync(anna)).Single();
        Assert.True(online.Online);
        Assert.NotNull(online.LastSeen);

        // Gone: the last time is the moment it went, and it is written down (a server that restarts still says when).
        agent.Socket.Dispose();
        await Rig.Until(() => _store.GetServersAsync().GetAwaiter().GetResult().Single().DeskLastSeen is not null);
        await Rig.Until(() => !DevicesAsync(anna).GetAwaiter().GetResult().Single().Online);
        Assert.NotNull((await DevicesAsync(anna)).Single().LastSeen);
    }

    [Fact]
    public async Task The_new_settings_are_kept_in_the_file_only_when_they_are_not_the_defaults_and_an_old_file_reads_as_the_defaults()
    {
        var path = Path.Combine(_folder, "desk-settings.json");
        _settings.Save(DeskApi.QuickOn, "Support");
        // A settings file as it was written before step 11 stays as it is: nothing is added for what was not changed.
        var plain = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(["quickDesk", "displayName"], plain.Select(pair => pair.Key).ToArray());
        Assert.Equal((DeskApi.DefaultMaxDevicesPerAccount, true), (_settings.Current.MaxDevicesPerAccount, _settings.Current.QuickDeskUnattended));

        _settings.Save(new DeskSettings { DisplayName = "Support", MaxDevicesPerAccount = 5, QuickDeskUnattended = false });
        var written = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal((5, false), (written["maxDevicesPerAccount"]!.GetValue<int>(), written["quickDeskUnattended"]!.GetValue<bool>()));

        // A restart reads them back.
        var again = new DeskSettingsStore(new DeskJsonStore(_folder));
        Assert.Equal((5, false, "Support"), (again.Current.MaxDevicesPerAccount, again.Current.QuickDeskUnattended, again.Current.DisplayName));
        // A file from before the settings existed.
        File.WriteAllText(path, "{ \"quickDesk\": \"invite\", \"displayName\": \"X\", \"somethingNew\": [1, 2] }");
        var old = new DeskSettingsStore(new DeskJsonStore(_folder));
        Assert.Equal((DeskApi.QuickInvite, "X", DeskApi.DefaultMaxDevicesPerAccount, true), (old.Current.QuickDesk, old.Current.DisplayName, old.Current.MaxDevicesPerAccount, old.Current.QuickDeskUnattended));
    }

    [Fact]
    public async Task The_info_lists_the_QuickDesk_feature_only_while_the_setting_is_on()
    {
        Assert.Contains(DeskApi.FeatureQuickDeskUnattended, (await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json))!.Features);

        _settings.Save(new DeskSettings { QuickDeskUnattended = false });

        var info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.DoesNotContain(DeskApi.FeatureQuickDeskUnattended, info!.Features);
        Assert.Contains(DeskApi.FeatureUnattended, info.Features);
    }

    [Fact]
    public async Task Matgates_rights_decide_who_may_have_a_device_made_from_a_QuickDesk_session()
    {
        // The same right as for a connection of one's own in the browser: Anna may ("create connections"), a user without it may not.
        var dir = new MatgateDeskDirectory(_store, new AgentClientPool(Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentClientPool>.Instance));
        var without = await AddUserAsync("dora");
        without.CanCreateServers = false;
        await _store.UpdateUsersAsync(users => users.First(user => user.Id == without.Id).CanCreateServers = false);

        Assert.True(await dir.MayRegisterDeviceAsync(MatgateDeskDirectory.PersonOf(_anna), CancellationToken.None));
        Assert.False(await dir.MayRegisterDeviceAsync(MatgateDeskDirectory.PersonOf(without), CancellationToken.None));
        Assert.True(await dir.MayRegisterDeviceAsync(MatgateDeskDirectory.PersonOf(await AddAdminAsync("root")), CancellationToken.None));
        Assert.False(await dir.MayRegisterDeviceAsync(new DeskPerson(Guid.NewGuid(), "nobody", "", true, false), CancellationToken.None));
        // Administrators are told so (the overview), others are not.
        Assert.True(MatgateDeskDirectory.PersonOf(await AddAdminAsync("root2")).IsAdmin);
        Assert.False(MatgateDeskDirectory.PersonOf(_anna).IsAdmin);
    }
}
