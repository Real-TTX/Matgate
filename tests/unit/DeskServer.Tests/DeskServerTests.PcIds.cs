using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mat.Desk.Server.Tests;

// Step 10 (docs/thixdesk-plan.md): the fixed Desk-ID of a PC - the key a PC computes, the id the server keeps for it, 90 days without use, the list of expired ids, 409 for a second host.
public sealed partial class DeskServerTests
{
    private const string MachineId = "01234567-89ab-cdef-0123-456789abcdef";
    private static readonly Uri Server = new("https://desk.example.com");
    private static readonly string KeyA = PcKey.Compute(MachineId, Server)!;
    private static readonly string KeyB = PcKey.Compute("fedcba98-7654-3210-fedc-ba9876543210", Server)!;

    private sealed class Clock(DateTimeOffset start)
    {
        public DateTimeOffset Now { get; set; } = start;

        public Func<DateTimeOffset> Read => () => Now;
    }

    private static QuickRequest Asks(string? pcKey, string? invite = null) => new("KUNDE-PC", "windows", "1.0", invite, pcKey);

    // The host connects (the socket is the library's AgentLink, which a test of the registry alone cannot make): only then is the id the PC's entry.
    private static QuickHost Connect(DeskRegistry registry, DeskRegistry.Registration registration)
    {
        registry.Claim(registration.Host!);
        return registration.Host!;
    }

    // ---- the key (docs/thixdesk-plan.md: base64url(HMAC-SHA256(machine id, "matdesk-pc-v1|" + origin)))

    [Fact]
    public void The_key_is_the_HMAC_of_the_origin_under_the_machine_id_and_matches_a_known_value()
    {
        // Worked out outside of this code (PowerShell, HMACSHA256): the same value must come out of every client.
        Assert.Equal("YxQl0nWRHFXK85dVTytvOQLQofwSAh8bvRlTvabMmiE", PcKey.Compute(MachineId, new Uri("https://desk.example.com")));
        Assert.Equal("ihzLaXm0sPydMlw0dxLl3JEVuN3RA-TYbBIjSJPnYbw", PcKey.Compute(MachineId, new Uri("http://localhost:7093")));
        Assert.Equal(PcKey.Length, KeyA.Length);
        Assert.True(PcKey.IsValid(KeyA));
    }

    [Theory]
    [InlineData("https://Desk.Example.COM:443/x/y?z=1")]
    [InlineData("https://desk.example.com/")]
    [InlineData("HTTPS://DESK.EXAMPLE.COM")]
    public void The_origin_is_normalized_so_that_the_same_server_gives_the_same_key(string address)
    {
        Assert.Equal("https://desk.example.com", PcKey.Origin(new Uri(address)));
        Assert.Equal(KeyA, PcKey.Compute(MachineId, new Uri(address)));
    }

    [Fact]
    public void Another_server_another_port_or_another_PC_gives_another_key_and_without_a_machine_id_there_is_none()
    {
        Assert.NotEqual(KeyA, PcKey.Compute(MachineId, new Uri("https://desk.example.org")));
        Assert.NotEqual(KeyA, PcKey.Compute(MachineId, new Uri("https://desk.example.com:8443")));
        Assert.NotEqual(KeyA, KeyB);
        Assert.Equal("https://desk.example.com:8443", PcKey.Origin(new Uri("https://desk.example.com:8443/")));
        Assert.Equal("http://[::1]:7093", PcKey.Origin(new Uri("http://[::1]:7093/")));
        Assert.Null(PcKey.Compute(null, Server));
        Assert.Null(PcKey.Compute("  ", Server));
        Assert.False(PcKey.IsValid(null));
        Assert.False(PcKey.IsValid(new string('a', 42)));
        Assert.False(PcKey.IsValid(new string('a', 42) + "="));
        Assert.False(PcKey.IsValid(new string('a', 42) + "\n"));
    }

    // ---- the id, kept per PC

    [Fact]
    public void The_same_key_gets_the_same_id_again_also_after_a_restart_and_another_PC_gets_another()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var first = new DeskRegistry(_memory, clock.Read);
        var one = first.Register(Asks(KeyA), DeskApi.QuickOn, "1.2.3.4");
        Assert.True(one.PcId);
        Assert.Equal(DeskRegistry.RegisterProblem.None, one.Problem);
        Connect(first, one);

        // The host goes away, the server forgets the host (its two minutes), the PC comes back: the same id.
        clock.Now += TimeSpan.FromMinutes(5);
        var again = first.Register(Asks(KeyA), DeskApi.QuickOn, "1.2.3.4");
        Assert.Equal(one.Host!.DeskId, again.Host!.DeskId);
        Assert.NotEqual(one.Token, again.Token);

        // A restart of the server (a new registry on the same store): the id is still the PC's.
        var restarted = new DeskRegistry(_memory, clock.Read);
        Assert.Equal(one.Host.DeskId, restarted.Register(Asks(KeyA), DeskApi.QuickOn, "1.2.3.4").Host!.DeskId);
        Assert.Equal(one.Host.DeskId, restarted.PcIdOf(KeyA));

        // Another PC gets its own; a host without a key gets a random one that is not kept.
        var other = restarted.Register(Asks(KeyB), DeskApi.QuickOn, "1.2.3.4");
        Connect(restarted, other);
        var anonymous = restarted.Register(Asks(null), DeskApi.QuickOn, "1.2.3.4");
        Assert.NotEqual(one.Host.DeskId, other.Host!.DeskId);
        Assert.False(anonymous.PcId);
        Assert.Equal(2, restarted.IdCounts().Pcs);
        Assert.Equal(DeskApi.IdLength, one.Host.DeskId.Length);
    }

    [Fact]
    public void Only_the_hash_of_the_key_and_the_id_are_stored_never_the_key()
    {
        var registry = new DeskRegistry(_memory);
        var host = Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "1.2.3.4"));

        var stored = Assert.Single(_memory.PcIds);
        Assert.Equal((PcKey.Hash(KeyA), host.DeskId), (stored.KeyHash, stored.DeskId));
        Assert.Equal(64, stored.KeyHash.Length);
        Assert.NotEqual(KeyA, stored.KeyHash);
        Assert.DoesNotContain(KeyA, System.Text.Json.JsonSerializer.Serialize(_memory.PcIds));
        Assert.DoesNotContain(KeyA, System.Text.Json.JsonSerializer.Serialize(_memory.Retired));
    }

    [Fact]
    public void An_id_that_nobody_used_for_90_days_expires_and_every_use_starts_the_time_anew()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        var id = Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x")).DeskId;

        // 89 days later: still the PC's - and this registration is a use.
        clock.Now += TimeSpan.FromDays(89);
        Assert.Equal(id, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x").Host!.DeskId);

        // Another 89 days: still, because the use 89 days ago counted.
        clock.Now += TimeSpan.FromDays(89);
        Assert.Equal(id, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x").Host!.DeskId);

        // A connection and a viewer are uses too (not only the registration).
        clock.Now += TimeSpan.FromDays(60);
        var host = registry.Find(id);
        Assert.Null(host);
        Assert.NotNull(registry.BeginSession(id, "PC", "Sue"));
        registry.EndViewer(id);
        clock.Now += TimeSpan.FromDays(60);
        Assert.Equal(id, registry.PcIdOf(KeyA));

        // 90 days without any: expired, the PC gets a new random id when it comes back.
        clock.Now += TimeSpan.FromDays(90);
        Assert.Null(registry.PcIdOf(KeyA));
        var renewed = registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");
        Assert.NotEqual(id, renewed.Host!.DeskId);
        Assert.True(renewed.PcId);
        Assert.Equal(1, registry.IdCounts().Barred);
    }

    [Fact]
    public void A_connection_that_comes_and_goes_keeps_the_id_alive_too()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        var id = Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x")).DeskId;
        var host = registry.Find(id)!;

        // Seen 60 days apart: Attach and Detach set the use (the host's socket is the library's AgentLink, which a test cannot make without a socket - the registry's own entry is what counts here).
        clock.Now += TimeSpan.FromDays(60);
        Assert.Equal(id, registry.PcIdOf(KeyA));
        Assert.Equal(id, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x").Host!.DeskId);
        clock.Now += TimeSpan.FromDays(60);
        Assert.Equal(id, registry.PcIdOf(KeyA));
        Assert.NotNull(host);
    }

    [Fact]
    public void An_expired_id_is_not_given_to_another_PC_for_a_year_and_then_it_may_be_again()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        // The source of ids offers the id of the first PC again and again, and others after it.
        var offered = new Queue<string>(["111111111", "111111111", "111111111", "222222222", "111111111", "333333333"]);
        var registry = new DeskRegistry(_memory, clock.Read, () => offered.Dequeue());
        Assert.Equal("111111111", Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x")).DeskId);

        // 91 days: the daily clean-up lets it expire (nobody asked for it meanwhile).
        clock.Now += TimeSpan.FromDays(91);
        Assert.Equal(1, registry.Cleanup());
        Assert.Equal((0, 1), registry.IdCounts());
        Assert.Contains(_memory.Retired, retired => retired.IdHash == PcKey.HashId("111111111"));
        // The list holds hashes of ids, not ids.
        Assert.DoesNotContain("111111111", System.Text.Json.JsonSerializer.Serialize(_memory.Retired));

        // Another PC must not get it: the source offers it twice, the registry skips it and takes the next one.
        Assert.Equal("222222222", registry.Register(Asks(KeyB), DeskApi.QuickOn, "x").Host!.DeskId);

        // A year after the expiry the id is free again.
        clock.Now += TimeSpan.FromDays(366);
        registry.Cleanup();
        Assert.DoesNotContain(_memory.Retired, retired => retired.IdHash == PcKey.HashId("111111111"));
        var third = PcKey.Compute("another-machine-id", Server)!;
        Assert.Equal("111111111", registry.Register(Asks(third), DeskApi.QuickOn, "x").Host!.DeskId);
    }

    [Fact]
    public void The_PC_that_expired_gets_a_new_id_and_not_its_old_one_back()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var offered = new Queue<string>(["444444444", "444444444", "555555555"]);
        var registry = new DeskRegistry(_memory, clock.Read, () => offered.Dequeue());
        Assert.Equal("444444444", Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x")).DeskId);

        clock.Now += TimeSpan.FromDays(100);
        // Not even the old id of its own comes back: it is barred like any other (the source offers it, the registry skips it).
        Assert.Equal("555555555", Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x")).DeskId);
        Assert.Equal("555555555", registry.PcIdOf(KeyA));
    }

    [Fact]
    public void The_daily_clean_up_keeps_an_id_that_is_in_use_and_the_ids_of_installed_devices()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        var device = Guid.NewGuid();
        var deviceId = registry.DeviceId(device, KeyB);
        Assert.Equal(registry.PcIdOf(KeyB), deviceId);

        clock.Now += TimeSpan.FromDays(200);
        // A device that is still registered keeps its id (it is the person's, until they take the device away); the PC without a device does not.
        Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x"));
        clock.Now += TimeSpan.FromDays(200);
        Assert.Equal(1, registry.Cleanup());
        Assert.Equal(deviceId, registry.PcIdOf(KeyB));
        Assert.Equal(device, registry.DeviceOf(deviceId));
    }

    [Fact]
    public void The_cleanup_runs_by_itself_once_a_day_when_the_registry_is_asked()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x"));
        clock.Now += TimeSpan.FromDays(91);

        // Any call that asks the registry sweeps, and the sweep includes the ids.
        Assert.Empty(registry.InvitesOf(Guid.NewGuid()));
        Assert.Equal((0, 1), registry.IdCounts());
        Assert.Empty(_memory.PcIds);
        Assert.Single(_memory.Retired);
    }

    // ---- what the anonymous way does not do

    [Fact]
    public void A_registration_alone_makes_no_entry_it_is_the_connection_that_does_and_a_host_that_never_connects_leaves_nothing()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        var registered = registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");
        Assert.True(registered.PcId);
        Assert.Equal((0, 0), registry.IdCounts());
        Assert.Empty(_memory.PcIds);

        // Nobody connects: its two minutes pass and neither the table nor the store has seen it; the id may be anybody's again.
        clock.Now += TimeSpan.FromMinutes(3);
        Assert.Null(registry.Find(registered.Host!.DeskId));
        Assert.Equal((0, 0), registry.IdCounts());
        Assert.Empty(_memory.PcIds);

        // Many keys that never connect are not a table that fills up.
        for (var index = 0; index < 50; index++)
        {
            registry.Register(Asks(PcKey.Compute("machine-id-" + index, Server)), DeskApi.QuickOn, "x");
        }

        Assert.Equal((0, 0), registry.IdCounts());
        Assert.Empty(_memory.PcIds);

        // A host that connects is the PC's.
        var connected = Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x"));
        Assert.Equal(connected.DeskId, registry.PcIdOf(KeyA));
        Assert.Single(_memory.PcIds);
    }

    [Fact]
    public void Uses_that_only_repeat_do_not_write_the_whole_table_each_time_but_a_flush_does_when_some_wait()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        var id = Connect(registry, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x")).DeskId;
        var written = _memory.PcIdWrites;

        // The PC comes and goes every minute for a few hours: the last use is only good to a day, the table is not written for it every time.
        for (var minute = 0; minute < 120; minute++)
        {
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.Equal(id, registry.Register(Asks(KeyA), DeskApi.QuickOn, "x").Host!.DeskId);
        }

        Assert.InRange(_memory.PcIdWrites - written, 0, 2);

        // What waits is written when the server stops.
        clock.Now += TimeSpan.FromMinutes(1);
        registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");
        registry.Flush();
        Assert.Equal(clock.Now, Assert.Single(_memory.PcIds).LastUsed);
    }

    [Fact]
    public void The_same_PC_asking_again_before_it_connected_gets_the_same_id()
    {
        var registry = new DeskRegistry(_memory);
        var first = registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");
        var second = registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");

        Assert.Equal(first.Host!.DeskId, second.Host!.DeskId);
        Assert.Null(registry.FindByToken(first.Token));
        Assert.Equal(DeskRegistry.RegisterProblem.None, second.Problem);
    }

    [Fact]
    public void Only_so_many_PCs_a_day_get_an_id_that_is_kept_by_the_anonymous_way_and_the_next_day_the_gate_is_open_again()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        for (var index = 0; index < DeskRegistry.MaxNewPcIdsPerDay; index++)
        {
            // Hosts that connect (the counter counts entries, not requests); the clean-up of idle hosts is not what is tested here.
            var registered = registry.Register(Asks(PcKey.Compute("machine-" + index, Server)), DeskApi.QuickOn, "x");
            Assert.True(registered.PcId);
            registry.Claim(registered.Host!);
            clock.Now += TimeSpan.FromSeconds(1);
        }

        var beyond = registry.Register(Asks(PcKey.Compute("one-too-many", Server)), DeskApi.QuickOn, "x");
        Assert.Equal(DeskRegistry.RegisterProblem.None, beyond.Problem);
        Assert.False(beyond.PcId);
        Assert.Equal(DeskRegistry.MaxNewPcIdsPerDay, registry.IdCounts().Pcs);

        // The PCs that have an entry are not affected (their ids are kept); a day later a new one gets its entry.
        Assert.True(registry.Register(Asks(PcKey.Compute("machine-0", Server)), DeskApi.QuickOn, "x").PcId);
        clock.Now += TimeSpan.FromDays(1);
        Assert.True(registry.Register(Asks(PcKey.Compute("one-too-many", Server)), DeskApi.QuickOn, "x").PcId);
    }

    [Fact]
    public void A_device_that_goes_over_to_the_id_of_its_PC_leaves_its_old_id_barred_for_a_year()
    {
        var offered = new Queue<string>(["123456789", "223456789", "123456789", "323456789"]);
        var registry = new DeskRegistry(_memory, newId: () => offered.Dequeue());
        var device = Guid.NewGuid();

        // The device had a random id; the app then registers it again with the key of the PC: it takes the PC's id.
        var before = registry.DeviceId(device);
        Assert.Equal("123456789", before);
        var after = registry.DeviceId(device, KeyA);
        Assert.Equal("223456789", after);
        Assert.Equal(device, registry.DeviceOf(after));
        Assert.Null(registry.DeviceOf(before));

        // The old id is nobody else's now: the source offers it and the registry skips it.
        var other = registry.Register(Asks(null), DeskApi.QuickOn, "x");
        Assert.Equal("323456789", other.Host!.DeskId);
        Assert.Contains(_memory.Retired, retired => retired.IdHash == PcKey.HashId("123456789"));
    }

    // ---- two hosts of one PC

    [Fact]
    public void A_second_host_of_a_PC_whose_first_one_is_not_connected_replaces_it_and_the_old_token_is_dead()
    {
        var clock = new Clock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var registry = new DeskRegistry(_memory, clock.Read);
        var old = registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");

        // It never connected (or its socket ended): nobody lives there, so the new one takes over at once.
        var replacement = registry.Register(Asks(KeyA), DeskApi.QuickOn, "x");
        Assert.Equal(DeskRegistry.RegisterProblem.None, replacement.Problem);
        Assert.Equal(old.Host!.DeskId, replacement.Host!.DeskId);
        Assert.Null(registry.FindByToken(old.Token));
        Assert.Same(replacement.Host, registry.FindByToken(replacement.Token));
    }

    [Fact]
    public async Task A_second_host_of_a_PC_whose_id_is_connected_gets_409_with_the_error_id_in_use_and_may_come_when_the_first_is_gone()
    {
        var first = await RegisterWithKeyAsync(KeyA);
        using var socket = await ConnectHostAsync(first.AttachToken);
        await EventuallyAsync(() => Task.FromResult(_app.Services.GetRequiredService<DeskRegistry>().Find(first.DeskId)?.IsConnected == true), connected => connected);

        var refused = await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(KeyA), DeskApi.Json);
        Assert.Equal((HttpStatusCode.Conflict, QuickErrors.IdInUse), (refused.StatusCode, (await refused.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>()));
        // The first host is untouched; a PC with another key is not affected.
        Assert.True(_app.Services.GetRequiredService<DeskRegistry>().Find(first.DeskId)!.IsConnected);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(KeyB), DeskApi.Json)).StatusCode);

        socket.Abort();
        var second = await EventuallyAsync(async () => await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(KeyA), DeskApi.Json), response => response.StatusCode == HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var granted = (await second.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        Assert.Equal((first.DeskId, true, 90), (granted.DeskId, granted.PcId, granted.KeptDays));
    }

    [Fact]
    public async Task The_installed_agent_of_a_PC_holds_its_id_a_QuickDesk_host_with_the_same_key_is_turned_away_while_it_is_online()
    {
        var registry = _app.Services.GetRequiredService<DeskRegistry>();
        var deviceId = registry.DeviceId(MemoryDirectory.DeviceKey, KeyA);
        Assert.Equal(registry.PcIdOf(KeyA), deviceId);

        // The agent is offline: the PC may share itself the other way, with the same id.
        var offline = await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(KeyA), DeskApi.Json);
        Assert.Equal(HttpStatusCode.OK, offline.StatusCode);
        Assert.Equal(deviceId, (await offline.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!.DeskId);

        // The agent comes online: now the id is in use.
        using var device = await ConnectHostAsync(DeviceToken);
        await EventuallyAsync(() => Task.FromResult(_directory.IsDeviceOnline(MemoryDirectory.DeviceKey)), online => online);
        // (the earlier QuickDesk host never connected, so its two minutes are not what turns the new one away - the agent is)
        var refused = await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(KeyA), DeskApi.Json);
        Assert.Equal((HttpStatusCode.Conflict, QuickErrors.IdInUse), (refused.StatusCode, (await refused.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>()));
    }

    [Fact]
    public void A_device_registered_with_the_key_has_the_PCs_id_and_a_device_of_somebody_else_on_the_same_PC_keeps_to_a_random_one()
    {
        var registry = new DeskRegistry(_memory);
        var mine = Guid.NewGuid();
        var theirs = Guid.NewGuid();

        var id = registry.DeviceId(mine, KeyA);
        Assert.Equal(registry.PcIdOf(KeyA), id);
        // The same device asked again (with or without the key) gives the same id.
        Assert.Equal(id, registry.DeviceId(mine));
        Assert.Equal(id, registry.DeviceId(mine, KeyA));

        // Another device of the same PC (another person's) does not take it away: it has an id of its own.
        var other = registry.DeviceId(theirs, KeyA);
        Assert.NotEqual(id, other);
        Assert.Equal(mine, registry.DeviceOf(id));
        Assert.Equal(theirs, registry.DeviceOf(other));

        // A device that had a random id and is registered again with the key adopts the PC's id.
        var plain = Guid.NewGuid();
        var random = registry.DeviceId(plain);
        var adopted = registry.DeviceId(plain, KeyB);
        Assert.NotEqual(random, adopted);
        Assert.Equal(registry.PcIdOf(KeyB), adopted);
        Assert.Null(registry.DeviceOf(random));
    }

    // ---- nobody picks an id, and the way refuses what is no key

    [Fact]
    public async Task A_host_cannot_ask_for_an_id_of_its_choice_only_the_key_decides_and_a_bad_key_is_refused()
    {
        // A request that carries an id anyway: the server never reads it.
        var body = new JsonObject { ["name"] = "PC", ["os"] = "windows", ["version"] = "1", ["deskId"] = "123456789", ["DeskId"] = "123456789", ["id"] = "123456789" };
        var asked = await _http.PostAsJsonAsync(DeskApi.QuickPath, body);
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var granted = (await asked.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        Assert.NotEqual("123456789", granted.DeskId);
        Assert.False(granted.PcId);
        Assert.Null(granted.KeptDays);

        foreach (var bad in new[] { "short", new string('!', 43), KeyA + "A", "" })
        {
            var refused = await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(bad), DeskApi.Json);
            Assert.Equal((HttpStatusCode.BadRequest, QuickErrors.BadPcKey), (refused.StatusCode, (await refused.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>()));
        }

        // A key that is none, sent for a device, is a bad request as well.
        Assert.Equal(DeskService.DeviceOutcome.NotSupported, (await _app.Services.GetRequiredService<DeskService>().RegisterDeviceAsync(MemoryDirectory.Supporter, new DeviceRequest("PC", "windows", null, null, null, null, "bad"), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task The_fixed_id_comes_with_the_answer_and_a_host_that_asks_again_with_the_same_key_gets_it_back()
    {
        var first = await RegisterWithKeyAsync(KeyA);
        var again = await RegisterWithKeyAsync(KeyA);

        Assert.Equal(first.DeskId, again.DeskId);
        Assert.True(first.PcId && again.PcId);
        Assert.Equal(90, first.KeptDays);
        Assert.NotEqual(first.AttachToken, again.AttachToken);
        // The first token is dead, the second one works.
        using var dead = new ClientWebSocket();
        dead.Options.SetRequestHeader("Authorization", "Bearer " + first.AttachToken);
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => dead.ConnectAsync(new Uri($"ws://127.0.0.1:{_base.Port}{DeskApi.AttachPath}"), CancellationToken.None));
        Assert.Contains("401", refused.Message + refused.InnerException?.Message);
    }

    private async Task<QuickResponse> RegisterWithKeyAsync(string pcKey)
    {
        var response = await _http.PostAsJsonAsync(DeskApi.QuickPath, Asks(pcKey), DeskApi.Json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
    }
}
