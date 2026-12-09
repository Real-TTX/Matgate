using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mat.Desk.Server.Tests;

// Step 11 (docs/thixdesk-plan.md): devices through the library for every host program (limit per account, origin, the administrator's overview, the agent removes itself) and
// "Dauerhafter Zugriff aus QuickDesk" - the supporter's offer, the question at the PC, the one-time permit and the installer that trades it.
public sealed partial class DeskServerTests
{
    private const string PermanentSession = "perm-session-1";

    private string PcKeyHere => PcKey.Compute(MachineId, _base)!;

    private sealed record Rig(ClientWebSocket Host, ClientWebSocket Viewer, QuickResponse Registered, string Token, DeskPerson Person) : IDisposable
    {
        public void Dispose()
        {
            Host.Dispose();
            Viewer.Dispose();
        }
    }

    // A QuickDesk host of a PC with a key, a supporter's session that the person at the PC has accepted and whose screen is open - the state in which an offer can be made.
    private async Task<Rig> OpenQuickSessionAsync(DeskPerson? person = null, bool hostCanAsk = true, string? pcKey = "default")
    {
        _directory.Devices = true;
        person ??= MemoryDirectory.Supporter;
        var token = Token(person);
        var key = pcKey == "default" ? PcKeyHere : pcKey;
        var response = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("KUNDE-PC", "windows", "1.0", null, key), DeskApi.Json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var registered = (await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        var host = await ConnectHostAsync(registered.AttachToken, knowsModes: true, permanent: hostCanAsk);
        // This very host is connected (an earlier test host of the same test may still be on the way out).
        await EventuallyAsync(() => SessionsAsync(Token(MemoryDirectory.Boss)), list => list.Any(entry => entry.DeskId == registered.DeskId));
        var viewer = await ConnectViewerAsync(token, registered.DeskId, PermanentSession);
        await SendAsync(viewer, DeskOps.Hello);
        await ExpectAsync(host, DeskOps.Hello);
        await SendAsync(host, DeskOps.Accepted, new JsonObject { ["session"] = PermanentSession, ["mode"] = DeskModes.Control });
        await ExpectAsync(viewer, DeskOps.Accepted);
        await OpenScreenAsync(host, viewer);
        return new Rig(host, viewer, registered, token, person);
    }

    private static async Task<JsonObject> StateAsync(Rig rig, string expected)
    {
        var frame = await ExpectAsync(rig.Viewer, DeskOps.Permanent);
        Assert.Equal(expected, frame.Data!["state"]!.GetValue<string>());
        return frame.Data;
    }

    private static async Task<string> RefusedAsync(Rig rig)
    {
        var data = await StateAsync(rig, DeskPermanentStates.Refused);
        return data["reason"]!.GetValue<string>();
    }

    // The supporter offers; the host hears the question. Returns the offer's number.
    private static async Task<string> OfferAsync(Rig rig)
    {
        await SendAsync(rig.Viewer, DeskOps.OfferPermanent);
        var question = await ExpectAsync(rig.Host, DeskOps.OfferPermanent);
        await StateAsync(rig, DeskPermanentStates.Asked);
        Assert.Equal(PermanentSession, question.Data!["session"]!.GetValue<string>());
        return question.Data["offer"]!.GetValue<string>();
    }

    private static Task AnswerAsync(Rig rig, string offer, bool allow) =>
        SendAsync(rig.Host, DeskOps.PermanentReply, new JsonObject { ["session"] = PermanentSession, ["offer"] = offer, ["allow"] = allow });

    // The person said yes: the supporter hears "granted", the host gets the permit.
    private static async Task<string> GrantAsync(Rig rig, string offer)
    {
        await AnswerAsync(rig, offer, allow: true);
        await StateAsync(rig, DeskPermanentStates.Granted);
        var permit = await ExpectAsync(rig.Host, DeskOps.Permit);
        Assert.Equal(offer, permit.Data!["offer"]!.GetValue<string>());
        var value = permit.Data["permit"]!.GetValue<string>();
        Assert.StartsWith(DeskApi.PermitPrefix, value);
        return value;
    }

    private async Task<HttpResponseMessage> RedeemAsync(string permit, string? pcKey = "default", string installId = "install-1") =>
        await _http.PostAsJsonAsync(DeskApi.PermitPath, new PermitRequest(permit, "KUNDE-PC", "windows", "0.20.0", installId, pcKey == "default" ? PcKeyHere : pcKey), DeskApi.Json);

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]?.GetValue<string>();

    // Nothing comes within the time. The read that was started stays for the next NextAsync (cancelling it would abort the socket).
    private static async Task AssertSilentAsync(ClientWebSocket socket, int milliseconds = 350)
    {
        var receive = PendingReads.TryGetValue(socket, out var waiting) ? waiting : AgentWire.ReceiveAsync(socket, CancellationToken.None);
        PendingReads.Remove(socket);
        if (await Task.WhenAny(receive, Task.Delay(milliseconds)) == receive)
        {
            Assert.Fail("Nothing was to follow, but " + ((await receive)?.Op ?? "a close") + " came.");
        }

        PendingReads.Add(socket, receive);
    }

    // ---- info and settings

    [Fact]
    public async Task The_features_say_what_the_server_can_do_and_follow_the_setting_and_the_host_programs_devices()
    {
        // No devices in this host program: neither feature.
        var info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.DoesNotContain(DeskApi.FeatureUnattended, info!.Features);
        Assert.DoesNotContain(DeskApi.FeatureQuickDeskUnattended, info.Features);

        _directory.Devices = true;
        info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.Contains(DeskApi.FeatureUnattended, info!.Features);
        Assert.Contains(DeskApi.FeatureQuickDeskUnattended, info.Features);

        // The administrator switches permanent access from QuickDesk off: devices stay, the offer goes.
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();
        settings.Save(new DeskSettings { QuickDeskUnattended = false });
        info = await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json);
        Assert.Contains(DeskApi.FeatureUnattended, info!.Features);
        Assert.DoesNotContain(DeskApi.FeatureQuickDeskUnattended, info.Features);
        Assert.False(_memory.Settings.QuickDeskUnattended);

        // QuickDesk off altogether: nothing to offer it from.
        settings.Save(new DeskSettings { QuickDesk = DeskApi.QuickOff });
        Assert.DoesNotContain(DeskApi.FeatureQuickDeskUnattended, (await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json))!.Features);
    }

    [Fact]
    public void The_settings_are_whole_and_the_limit_stays_within_its_bounds()
    {
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();
        Assert.Equal((DeskApi.DefaultMaxDevicesPerAccount, true), (settings.Current.MaxDevicesPerAccount, settings.Current.QuickDeskUnattended));

        settings.Save(new DeskSettings { QuickDesk = DeskApi.QuickInvite, DisplayName = "  Support ", MaxDevicesPerAccount = 3, QuickDeskUnattended = false });
        Assert.Equal((DeskApi.QuickInvite, "Support", 3, false), (_memory.Settings.QuickDesk, _memory.Settings.DisplayName, _memory.Settings.MaxDevicesPerAccount, _memory.Settings.QuickDeskUnattended));

        // Nonsense is put right: nothing below one (the default), nothing above the bound.
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 0 });
        Assert.Equal(DeskApi.DefaultMaxDevicesPerAccount, settings.Current.MaxDevicesPerAccount);
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 99999 });
        Assert.Equal(DeskApi.MaxDevicesPerAccountLimit, settings.Current.MaxDevicesPerAccount);

        // The two-argument save of before leaves the newer settings as they are.
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 7, QuickDeskUnattended = false });
        settings.Save(DeskApi.QuickOn, "Name");
        Assert.Equal((7, false, "Name"), (settings.Current.MaxDevicesPerAccount, settings.Current.QuickDeskUnattended, settings.Current.DisplayName));
    }

    // ---- devices through the library

    [Fact]
    public async Task A_device_gets_its_origin_and_supporter_the_account_limit_comes_from_the_setting_and_the_journal_has_the_address()
    {
        _directory.Devices = true;
        var sue = Token(MemoryDirectory.Supporter);
        _app.Services.GetRequiredService<DeskSettingsStore>().Save(new DeskSettings { MaxDevicesPerAccount = 2 });

        for (var count = 0; count < 2; count++)
        {
            var made = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("PC " + count, "windows", null, null, null, "install-" + count)));
            Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        }

        var third = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("PC 3", "windows", null, null, null, "install-3")));
        Assert.Equal((HttpStatusCode.Conflict, "too_many_devices"), (third.StatusCode, await ErrorAsync(third)));

        var list = (await (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath, sue))).Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!;
        Assert.Equal(2, list.Length);
        Assert.All(list, entry => Assert.Equal((DeviceOrigins.ThixDesk, "Sue Support"), (entry.Origin, entry.Supporter)));
        // The owner is only told in the administrator's overview.
        Assert.All(list, entry => Assert.Null(entry.Owner));
        var logged = _memory.Log.Where(line => line.Kind == "Desk device registered").ToList();
        Assert.Equal(2, logged.Count);
        Assert.All(logged, line => Assert.Equal(("127.0.0.1", DeviceOrigins.ThixDesk), (line.Address, line.Origin)));

        // The limit is the account's: Boss has devices of their own to make.
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, Token(MemoryDirectory.Boss), new DeviceRequest("BOSS-PC", "windows", null, null, null)))).StatusCode);
    }

    [Fact]
    public async Task Renewing_a_device_does_not_count_against_the_limit()
    {
        _directory.Devices = true;
        var sue = Token(MemoryDirectory.Supporter);
        _app.Services.GetRequiredService<DeskSettingsStore>().Save(new DeskSettings { MaxDevicesPerAccount = 1 });
        var first = (await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("PC", "windows", null, null, null, "same")))).Content.ReadFromJsonAsync<DeviceResponse>(DeskApi.Json))!;

        var again = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("PC", "windows", null, null, first.DeskId, "same")));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.NotEqual(first.AgentToken, (await again.Content.ReadFromJsonAsync<DeviceResponse>(DeskApi.Json))!.AgentToken);
        Assert.Single(_directory.Made);
    }

    [Fact]
    public async Task Administrators_see_and_remove_every_device_and_nobody_else_does()
    {
        _directory.Devices = true;
        var sue = Token(MemoryDirectory.Supporter);
        var boss = Token(MemoryDirectory.Boss);
        var made = (await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("SUES-PC", "windows", null, null, null)))).Content.ReadFromJsonAsync<DeviceResponse>(DeskApi.Json))!;

        // The overview names the owner; the plain list of the administrator is theirs alone.
        var all = (await (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath + "?scope=all", boss))).Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!;
        var entry = Assert.Single(all);
        Assert.Equal((made.DeskId, "sue", "Sue Support", DeviceOrigins.ThixDesk), (entry.DeskId, entry.Owner, entry.Supporter, entry.Origin));
        Assert.Empty((await (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath, boss))).Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!);

        // Somebody who is no administrator gets neither the overview nor a removal of another's.
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath + "?scope=all", sue))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId) + "?scope=all", sue))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId), boss))).StatusCode);
        Assert.Single(_directory.Made);

        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId) + "?scope=all", boss))).StatusCode);
        Assert.Empty(_directory.Made);
        var removed = _memory.Log.Single(line => line.Kind == "Desk device removed");
        Assert.Equal(("boss", "127.0.0.1"), (removed.UserName, removed.Address));
    }

    [Fact]
    public async Task An_agent_that_is_online_is_told_to_remove_itself_before_its_device_goes()
    {
        _directory.Devices = true;
        var sue = Token(MemoryDirectory.Supporter);
        var made = (await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("SUES-PC", "windows", null, null, null)))).Content.ReadFromJsonAsync<DeviceResponse>(DeskApi.Json))!;
        using var agent = await ConnectHostAsync(DeviceToken);
        await EventuallyAsync(() => Task.FromResult(_directory.Device), link => link is { IsOpen: true });

        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId), sue))).StatusCode);

        var instruction = await ExpectAsync(agent, DeskOps.Uninstall);
        Assert.Equal("removed", instruction.Data!["reason"]!.GetValue<string>());
        Assert.Equal("uninstall", _memory.Log.Single(line => line.Kind == "Desk device removed").Outcome);
    }

    [Fact]
    public async Task A_device_that_is_offline_is_removed_without_an_instruction()
    {
        _directory.Devices = true;
        var sue = Token(MemoryDirectory.Supporter);
        var made = (await (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, sue, new DeviceRequest("SUES-PC", "windows", null, null, null)))).Content.ReadFromJsonAsync<DeviceResponse>(DeskApi.Json))!;

        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Request(HttpMethod.Delete, DeskApi.DevicePath(made.DeskId), sue))).StatusCode);

        Assert.Equal("none", _memory.Log.Single(line => line.Kind == "Desk device removed").Outcome);
    }

    // ---- permanent access from QuickDesk

    [Fact]
    public async Task The_supporter_offers_the_person_agrees_the_installer_trades_the_permit_and_the_device_belongs_to_the_supporter()
    {
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);

        // The question says who asks and for which server - as the server knows them, not as the viewer says.
        var permit = await GrantAsync(rig, offer);

        var traded = await RedeemAsync(permit);
        Assert.Equal(HttpStatusCode.OK, traded.StatusCode);
        Assert.Equal("no-store", traded.Headers.CacheControl?.ToString());
        var device = (await traded.Content.ReadFromJsonAsync<PermitResponse>(DeskApi.Json))!;
        Assert.Equal(("Sue Support", "MatDesk", "KUNDE-PC"), (device.Supporter, device.Server, device.Name));
        Assert.StartsWith("token-", device.AgentToken);
        // The device has this PC's fixed id - the one QuickDesk showed.
        Assert.Equal(rig.Registered.DeskId, device.DeskId);

        var registered = await StateAsync(rig, DeskPermanentStates.Registered);
        Assert.Equal(device.DeskId, registered["deskId"]!.GetValue<string>());

        // It is the supporter's device, made from QuickDesk, with the supporter's name - and nobody else's.
        var made = Assert.Single(_directory.Made);
        Assert.Equal((MemoryDirectory.Supporter.Id, DeviceOrigins.QuickDesk, "Sue Support", "install1"), (made.OwnerId, made.Origin, made.Supporter, made.InstallId));
        var mine = (await (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath, rig.Token))).Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!;
        Assert.Equal((DeviceOrigins.QuickDesk, device.DeskId), (Assert.Single(mine).Origin, mine[0].DeskId));
        Assert.Empty((await (await _http.SendAsync(Request(HttpMethod.Get, DeskApi.DevicesPath, Token(MemoryDirectory.Boss)))).Content.ReadFromJsonAsync<DeviceEntry[]>(DeskApi.Json))!);

        // The host reports the installation done: the supporter hears it.
        await SendAsync(rig.Host, DeskOps.PermitResult, new JsonObject { ["session"] = PermanentSession, ["offer"] = offer, ["ok"] = true });
        Assert.Equal(device.DeskId, (await StateAsync(rig, DeskPermanentStates.Done))["deskId"]!.GetValue<string>());

        // Everything is in the journal with the address.
        var kinds = _memory.Log.Select(line => line.Kind).ToList();
        Assert.Contains("Desk permanent access offered", kinds);
        Assert.Contains("Desk permanent access granted", kinds);
        var installed = _memory.Log.Single(line => line.Kind == "Desk permanent access installed");
        Assert.Equal(("127.0.0.1", "sue", DeviceOrigins.QuickDesk), (installed.Address, installed.UserName, installed.Origin));
        Assert.Equal("127.0.0.1", _memory.Log.Single(line => line.Kind == "Desk permanent access offered").Address);
    }

    [Fact]
    public async Task A_permit_works_once()
    {
        using var rig = await OpenQuickSessionAsync();
        var permit = await GrantAsync(rig, await OfferAsync(rig));

        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(permit)).StatusCode);
        var again = await RedeemAsync(permit);

        Assert.Equal((HttpStatusCode.Forbidden, PermitErrors.Invalid), (again.StatusCode, await ErrorAsync(again)));
        Assert.Single(_directory.Made);
    }

    [Fact]
    public async Task A_permit_runs_out_after_ten_minutes()
    {
        using var rig = await OpenQuickSessionAsync();
        var permit = await GrantAsync(rig, await OfferAsync(rig));

        _now += DeskApi.PermitLifetime + TimeSpan.FromSeconds(1);
        var late = await RedeemAsync(permit);

        Assert.Equal((HttpStatusCode.Forbidden, PermitErrors.Invalid), (late.StatusCode, await ErrorAsync(late)));
        Assert.Empty(_directory.Made);
    }

    [Fact]
    public async Task A_permit_is_bound_to_the_key_of_the_PC_it_was_asked_on_and_a_wrong_try_does_not_use_it_up()
    {
        using var rig = await OpenQuickSessionAsync();
        var permit = await GrantAsync(rig, await OfferAsync(rig));

        var other = await RedeemAsync(permit, PcKey.Compute("fedcba98-7654-3210-fedc-ba9876543210", _base));
        Assert.Equal((HttpStatusCode.Forbidden, PermitErrors.Invalid), (other.StatusCode, await ErrorAsync(other)));
        Assert.Equal(HttpStatusCode.BadRequest, (await RedeemAsync(permit, "no-key")).StatusCode);
        Assert.Empty(_directory.Made);

        // The right PC still can.
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(permit)).StatusCode);
    }

    [Fact]
    public async Task A_made_up_permit_gets_nothing_and_a_permit_of_one_session_is_no_permit_of_another()
    {
        using var rig = await OpenQuickSessionAsync();
        var made = await RedeemAsync(DeskApi.PermitPrefix + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        Assert.Equal(PermitErrors.Invalid, await ErrorAsync(made));
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync(DeskApi.PermitPath, JsonContent.Create(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync(DeskApi.PermitPath, new StringContent("nonsense", System.Text.Encoding.UTF8, "application/json"))).StatusCode);

        // A permit that was issued for a session counts while that session runs: with the viewer gone it is of no use.
        var permit = await GrantAsync(rig, await OfferAsync(rig));
        await rig.Viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await EventuallyAsync(() => SessionsAsync(Token(MemoryDirectory.Boss)), list => list.All(entry => !entry.Busy));
        var ended = await RedeemAsync(permit);
        Assert.Equal((HttpStatusCode.Gone, PermitErrors.SessionEnded), (ended.StatusCode, await ErrorAsync(ended)));
        Assert.Empty(_directory.Made);
        // ... and a second try does not find a permit any more.
        Assert.Equal(PermitErrors.Invalid, await ErrorAsync(await RedeemAsync(permit)));
    }

    [Fact]
    public async Task Without_the_persons_yes_nothing_is_issued_and_a_no_is_followed_by_a_pause()
    {
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);

        await AnswerAsync(rig, offer, allow: false);
        await StateAsync(rig, DeskPermanentStates.Declined);
        await AssertSilentAsync(rig.Host);
        Assert.Empty(_directory.Made);
        Assert.Contains(_memory.Log, line => line.Kind == "Desk permanent access declined");

        // The person is not asked again at once ...
        await SendAsync(rig.Viewer, DeskOps.OfferPermanent);
        Assert.Equal(DeskPermanentRefusals.Pause, await RefusedAsync(rig));
        await AssertSilentAsync(rig.Host);

        // ... but after the pause they are.
        _now += DeskApi.PermanentPause + TimeSpan.FromSeconds(1);
        await OfferAsync(rig);
    }

    [Fact]
    public async Task An_answer_for_an_offer_that_was_never_made_or_for_another_number_is_ignored_and_the_question_runs_out()
    {
        using var rig = await OpenQuickSessionAsync();
        // A host that says yes to something that nobody asked: no permit comes.
        await AnswerAsync(rig, "ffffffffffffffff", allow: true);
        await AssertSilentAsync(rig.Viewer);

        var offer = await OfferAsync(rig);
        await AnswerAsync(rig, "ffffffffffffffff", allow: true);
        await AssertSilentAsync(rig.Viewer, 200);

        // Nobody answers in time: the supporter is told, and the question closes on the PC.
        await StateAsync(rig, DeskPermanentStates.Timeout);
        Assert.Equal(offer, (await ExpectAsync(rig.Host, DeskOps.PermanentCancel)).Data!["offer"]!.GetValue<string>());
        // A yes that comes too late is no yes.
        await AnswerAsync(rig, offer, allow: true);
        await AssertSilentAsync(rig.Host);
        Assert.Empty(_directory.Made);
    }

    [Fact]
    public async Task One_question_at_a_time_and_three_offers_in_ten_minutes()
    {
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);

        await SendAsync(rig.Viewer, DeskOps.OfferPermanent);
        Assert.Equal(DeskPermanentRefusals.Pending, await RefusedAsync(rig));
        await AnswerAsync(rig, offer, allow: false);
        await StateAsync(rig, DeskPermanentStates.Declined);

        for (var count = 1; count < DeskApi.PermanentOffersPerSession; count++)
        {
            _now += DeskApi.PermanentPause + TimeSpan.FromSeconds(1);
            offer = await OfferAsync(rig);
            await AnswerAsync(rig, offer, allow: false);
            await StateAsync(rig, DeskPermanentStates.Declined);
        }

        _now += DeskApi.PermanentPause + TimeSpan.FromSeconds(1);
        await SendAsync(rig.Viewer, DeskOps.OfferPermanent);
        Assert.Equal(DeskPermanentRefusals.TooMany, await RefusedAsync(rig));

        // Ten minutes after the first one, it may be tried again.
        _now += DeskPermits.CountWindow;
        await OfferAsync(rig);
    }

    [Fact]
    public async Task A_server_with_the_setting_off_asks_nobody_and_a_yes_after_it_was_switched_off_gives_no_permit()
    {
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();
        using var rig = await OpenQuickSessionAsync();
        settings.Save(new DeskSettings { QuickDeskUnattended = false });

        await SendAsync(rig.Viewer, DeskOps.OfferPermanent);
        Assert.Equal(DeskPermanentRefusals.Off, await RefusedAsync(rig));
        await AssertSilentAsync(rig.Host);

        // Asked while it was on, answered after it was switched off.
        settings.Save(new DeskSettings { QuickDeskUnattended = true });
        var offer = await OfferAsync(rig);
        settings.Save(new DeskSettings { QuickDeskUnattended = false });
        await AnswerAsync(rig, offer, allow: true);
        var failed = await StateAsync(rig, DeskPermanentStates.Failed);
        Assert.Equal("off", failed["reason"]!.GetValue<string>());
        await ExpectAsync(rig.Host, DeskOps.PermanentCancel);
        Assert.Empty(_directory.Made);

        // A permit issued while it was on is refused when it is traded after the switch.
        settings.Save(new DeskSettings { QuickDeskUnattended = true });
        _now += DeskApi.PermanentPause * 4;
        var permit = await GrantAsync(rig, await OfferAsync(rig));
        settings.Save(new DeskSettings { QuickDeskUnattended = false });
        var late = await RedeemAsync(permit);
        Assert.Equal((HttpStatusCode.Forbidden, PermitErrors.Off), (late.StatusCode, await ErrorAsync(late)));
        Assert.Empty(_directory.Made);
    }

    // The host reports the failed installation after the server refused the trade: the supporter has heard the exact reason already, and nothing is told or journalled a second time.
    private async Task AssertRefusedOnceAsync(Rig rig, string offer, string reason)
    {
        Assert.Equal(reason, (await StateAsync(rig, DeskPermanentStates.Failed))["reason"]!.GetValue<string>());
        await SendAsync(rig.Host, DeskOps.PermitResult, new JsonObject { ["session"] = PermanentSession, ["offer"] = offer, ["ok"] = false, ["reason"] = "install_failed" });
        await AssertSilentAsync(rig.Viewer);
        Assert.Equal(reason, Assert.Single(_memory.Log, line => line.Kind == "Desk permanent access failed").Outcome);
    }

    [Fact]
    public async Task A_trade_the_server_refuses_because_the_setting_is_off_is_told_and_journalled_once_whatever_the_host_reports_after_it()
    {
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);
        var permit = await GrantAsync(rig, offer);
        settings.Save(new DeskSettings { QuickDeskUnattended = false });

        var refused = await RedeemAsync(permit);

        Assert.Equal((HttpStatusCode.Forbidden, PermitErrors.Off), (refused.StatusCode, await ErrorAsync(refused)));
        await AssertRefusedOnceAsync(rig, offer, "off");
        Assert.Empty(_directory.Made);
    }

    [Fact]
    public async Task A_trade_the_server_refuses_because_of_the_account_limit_is_told_and_journalled_once_whatever_the_host_reports_after_it()
    {
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 2 });
        using var rig = await OpenQuickSessionAsync();
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, rig.Token, new DeviceRequest("ANDERER-PC", "windows", null, null, null, "other")))).StatusCode);
        var offer = await OfferAsync(rig);
        var permit = await GrantAsync(rig, offer);
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 1 });

        var full = await RedeemAsync(permit);

        Assert.Equal((HttpStatusCode.Conflict, PermitErrors.TooManyDevices), (full.StatusCode, await ErrorAsync(full)));
        await AssertRefusedOnceAsync(rig, offer, "limit");
    }

    [Fact]
    public async Task A_trade_whose_registration_fails_is_told_and_journalled_once_whatever_the_host_reports_after_it()
    {
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);
        var permit = await GrantAsync(rig, offer);
        _directory.RegistrationFails = true;

        var failed = await RedeemAsync(permit);

        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        await AssertRefusedOnceAsync(rig, offer, "install_failed");
        Assert.Empty(_directory.Made);
    }

    [Fact]
    public async Task The_wrong_PC_key_tells_nobody_and_journals_nothing_and_the_right_PC_can_still_trade_the_permit()
    {
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);
        var permit = await GrantAsync(rig, offer);

        var other = await RedeemAsync(permit, PcKey.Compute("fedcba98-7654-3210-fedc-ba9876543210", _base));
        Assert.Equal((HttpStatusCode.Forbidden, PermitErrors.Invalid), (other.StatusCode, await ErrorAsync(other)));
        await AssertSilentAsync(rig.Viewer);
        Assert.DoesNotContain(_memory.Log, line => line.Kind == "Desk permanent access failed");

        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(permit)).StatusCode);
        await StateAsync(rig, DeskPermanentStates.Registered);
        await SendAsync(rig.Host, DeskOps.PermitResult, new JsonObject { ["session"] = PermanentSession, ["offer"] = offer, ["ok"] = true });
        await StateAsync(rig, DeskPermanentStates.Done);
        Assert.Single(_directory.Made);
    }

    [Fact]
    public async Task The_account_limit_is_told_before_the_person_is_asked_and_holds_when_the_permit_is_traded()
    {
        _app.Services.GetRequiredService<DeskSettingsStore>().Save(new DeskSettings { MaxDevicesPerAccount = 1 });
        using var rig = await OpenQuickSessionAsync();
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.DevicesPath, rig.Token, new DeviceRequest("ANDERER-PC", "windows", null, null, null, "other")))).StatusCode);

        await SendAsync(rig.Viewer, DeskOps.OfferPermanent);

        Assert.Equal(DeskPermanentRefusals.Limit, await RefusedAsync(rig));
        await AssertSilentAsync(rig.Host);

        // Room is made (the limit raised, then lowered again after the yes): the trade is refused with the same word.
        var settings = _app.Services.GetRequiredService<DeskSettingsStore>();
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 2 });
        var permit = await GrantAsync(rig, await OfferAsync(rig));
        settings.Save(new DeskSettings { MaxDevicesPerAccount = 1 });
        var full = await RedeemAsync(permit);
        Assert.Equal((HttpStatusCode.Conflict, PermitErrors.TooManyDevices), (full.StatusCode, await ErrorAsync(full)));
        Assert.Single(_directory.Made);
        Assert.Equal("limit", (await StateAsync(rig, DeskPermanentStates.Failed))["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_same_PC_set_up_again_by_the_same_supporter_is_renewed_not_made_twice()
    {
        _app.Services.GetRequiredService<DeskSettingsStore>().Save(new DeskSettings { MaxDevicesPerAccount = 1 });
        using var rig = await OpenQuickSessionAsync();
        var first = (await (await RedeemAsync(await GrantAsync(rig, await OfferAsync(rig)))).Content.ReadFromJsonAsync<PermitResponse>(DeskApi.Json))!;

        // With one device allowed, the same PC may be offered again (it renews its token) ...
        await StateAsync(rig, DeskPermanentStates.Registered);
        var permit = await GrantAsync(rig, await OfferAsync(rig));
        var second = (await (await RedeemAsync(permit)).Content.ReadFromJsonAsync<PermitResponse>(DeskApi.Json))!;

        Assert.Equal(first.DeskId, second.DeskId);
        Assert.NotEqual(first.AgentToken, second.AgentToken);
        Assert.Single(_directory.Made);
    }

    [Fact]
    public async Task What_is_not_asked_is_refused_with_its_reason()
    {
        // An older host program that cannot ask.
        using (var old = await OpenQuickSessionAsync(hostCanAsk: false))
        {
            await SendAsync(old.Viewer, DeskOps.OfferPermanent);
            Assert.Equal(DeskPermanentRefusals.HostUnsupported, await RefusedAsync(old));
            await AssertSilentAsync(old.Host);
        }

        // A host without a machine id: the permit could not be tied to the PC.
        using (var keyless = await OpenQuickSessionAsync(pcKey: null))
        {
            await SendAsync(keyless.Viewer, DeskOps.OfferPermanent);
            Assert.Equal(DeskPermanentRefusals.NoPcKey, await RefusedAsync(keyless));
        }

        // A supporter whose rights do not allow devices (Pat in this host program).
        using (var pat = await OpenQuickSessionAsync(MemoryDirectory.Pat, pcKey: PcKey.Compute("fedcba98-7654-3210-fedc-ba9876543210", _base)))
        {
            await SendAsync(pat.Viewer, DeskOps.OfferPermanent);
            Assert.Equal(DeskPermanentRefusals.NotAllowed, await RefusedAsync(pat));
        }

        Assert.Empty(_directory.Made);
    }

    [Fact]
    public async Task A_host_program_without_devices_refuses_the_offer_and_an_installed_device_is_no_quick_host()
    {
        // Devices are off (the default of this host program): the offer is turned away.
        var sue = Token(MemoryDirectory.Supporter);
        var response = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("KUNDE-PC", "windows", "1.0", null, PcKeyHere), DeskApi.Json);
        var registered = (await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        using var host = await ConnectHostAsync(registered.AttachToken, knowsModes: true, permanent: true);
        await EventuallyAsync(() => SessionsAsync(sue), list => list.Count > 0);
        using var viewer = await ConnectViewerAsync(sue, registered.DeskId, PermanentSession);
        await SendAsync(viewer, DeskOps.Hello);
        await ExpectAsync(host, DeskOps.Hello);
        await SendAsync(host, DeskOps.Accepted, new JsonObject { ["session"] = PermanentSession, ["mode"] = DeskModes.Control });
        await ExpectAsync(viewer, DeskOps.Accepted);
        await OpenScreenAsync(host, viewer);
        await SendAsync(viewer, DeskOps.OfferPermanent);
        Assert.Equal(DeskPermanentRefusals.NotSupported, (await ExpectAsync(viewer, DeskOps.Permanent)).Data!["reason"]!.GetValue<string>());

        // Before the person said yes to the session, nothing can be offered either.
        var second = await _http.PostAsJsonAsync(DeskApi.QuickPath, new QuickRequest("ZWEITER-PC", "windows", "1.0", null, PcKey.Compute("fedcba98-7654-3210-fedc-ba9876543210", _base)), DeskApi.Json);
        var other = (await second.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        _directory.Devices = true;
        using var host2 = await ConnectHostAsync(other.AttachToken, knowsModes: true, permanent: true);
        await EventuallyAsync(() => SessionsAsync(Token(MemoryDirectory.Boss)), list => list.Any(entry => entry.DeskId == other.DeskId));
        using var viewer2 = await ConnectViewerAsync(Token(MemoryDirectory.Boss), other.DeskId, "perm-session-2");
        await SendAsync(viewer2, DeskOps.Hello);
        await ExpectAsync(host2, DeskOps.Hello);
        await SendAsync(viewer2, DeskOps.OfferPermanent);
        Assert.Equal(DeskPermanentRefusals.NotAccepted, (await ExpectAsync(viewer2, DeskOps.Permanent)).Data!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_installer_can_undo_what_it_got_with_the_permit_and_the_token_together_and_nothing_else_can()
    {
        using var rig = await OpenQuickSessionAsync();
        var permit = await GrantAsync(rig, await OfferAsync(rig));
        var device = (await (await RedeemAsync(permit)).Content.ReadFromJsonAsync<PermitResponse>(DeskApi.Json))!;
        await StateAsync(rig, DeskPermanentStates.Registered);

        async Task<HttpStatusCode> UndoAsync(string? withPermit, string? withToken) =>
            (await _http.PostAsJsonAsync(DeskApi.PermitUndoPath, new PermitUndoRequest(withPermit, withToken), DeskApi.Json)).StatusCode;

        Assert.Equal(HttpStatusCode.NotFound, await UndoAsync(permit, "token-wrong"));
        Assert.Equal(HttpStatusCode.NotFound, await UndoAsync(null, device.AgentToken));
        Assert.Equal(HttpStatusCode.NotFound, await UndoAsync(DeskApi.PermitPrefix + "unknown", device.AgentToken));
        Assert.Single(_directory.Made);

        Assert.Equal(HttpStatusCode.NoContent, await UndoAsync(permit, device.AgentToken));
        Assert.Empty(_directory.Made);
        Assert.Equal("install_failed", (await StateAsync(rig, DeskPermanentStates.Failed))["reason"]!.GetValue<string>());
        // Once.
        Assert.Equal(HttpStatusCode.NotFound, await UndoAsync(permit, device.AgentToken));
        Assert.Contains(_memory.Log, line => line.Kind == "Desk device removed");
    }

    [Fact]
    public async Task The_undo_is_too_late_after_fifteen_minutes()
    {
        using var rig = await OpenQuickSessionAsync();
        var permit = await GrantAsync(rig, await OfferAsync(rig));
        var device = (await (await RedeemAsync(permit)).Content.ReadFromJsonAsync<PermitResponse>(DeskApi.Json))!;

        _now += DeskPermits.UndoTime + TimeSpan.FromSeconds(1);
        var late = await _http.PostAsJsonAsync(DeskApi.PermitUndoPath, new PermitUndoRequest(permit, device.AgentToken), DeskApi.Json);

        Assert.Equal(HttpStatusCode.NotFound, late.StatusCode);
        Assert.Single(_directory.Made);
    }

    [Fact]
    public async Task The_host_hears_the_supporters_name_from_the_server_and_a_viewer_cannot_say_another()
    {
        using var rig = await OpenQuickSessionAsync();

        // The viewer tries to make the question say something else.
        await SendAsync(rig.Viewer, DeskOps.OfferPermanent, new JsonObject { ["supporter"] = "Die Bank", ["server"] = "bank.example", ["session"] = "other" });
        var question = await ExpectAsync(rig.Host, DeskOps.OfferPermanent);

        Assert.Equal(("Sue Support", "MatDesk", PermanentSession), (question.Data!["supporter"]!.GetValue<string>(), question.Data["server"]!.GetValue<string>(), question.Data["session"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_viewer_leaving_closes_the_question_on_the_PC()
    {
        using var rig = await OpenQuickSessionAsync();
        var offer = await OfferAsync(rig);

        await rig.Viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);

        Assert.Equal(offer, (await ExpectAsync(rig.Host, DeskOps.PermanentCancel)).Data!["offer"]!.GetValue<string>());
        Assert.Contains(_memory.Log, line => line.Kind == "Desk permanent access cancelled");
    }

    [Fact]
    public async Task A_person_at_an_installed_device_is_told_who_looks_with_the_open_request()
    {
        _directory.Devices = true;
        var pat = Token(MemoryDirectory.Pat);
        using var device = await ConnectHostAsync(DeviceToken);
        var entry = Assert.Single(await EventuallyAsync(() => SessionsAsync(pat), list => list.Count > 0));

        using var viewer = await ConnectViewerAsync(pat, entry.DeskId, "session-name");
        await SendAsync(viewer, DeskOps.Hello);
        await ExpectAsync(viewer, DeskOps.Accepted);
        var open = await ExpectAsync(device, "screen.open");

        // The agent shows it in its red bar ("Pat Other sieht diesen PC"): the server gives the shown name with the open request.
        Assert.Equal("Pat Other", open.Data!["viewer"]!.GetValue<string>());
    }
}
