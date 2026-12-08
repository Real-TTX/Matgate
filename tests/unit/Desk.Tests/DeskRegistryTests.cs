using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Mat.Desk.Server;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Xunit;

namespace Matgate.Desk.Tests;

// The ids of hosts, how they run out, the invitations, and who sees which host.
public sealed class DeskRegistryTests
{
    private static QuickRequest Request(string? invite = null) => new("KUNDE-PC", "windows", "1.0", invite);

    [Fact]
    public void An_id_has_nine_digits_does_not_start_with_zero_and_is_not_counted_up()
    {
        using var rig = new Rig();
        var ids = Enumerable.Range(0, 300).Select(_ => rig.Registry.Register(Request(), DeskApi.QuickOn, "10.0.0.1").Host!.DeskId).ToList();

        Assert.Equal(300, ids.Distinct().Count());
        Assert.All(ids, id =>
        {
            Assert.Equal(DeskApi.IdLength, id.Length);
            Assert.All(id, character => Assert.True(char.IsAsciiDigit(character)));
            Assert.NotEqual('0', id[0]);
        });
        // Random, not 123456789, 123456790, ...: not one neighbour pair among them.
        var numbers = ids.Select(long.Parse).ToList();
        Assert.DoesNotContain(numbers, number => numbers.Contains(number + 1));
    }

    [Fact]
    public void A_flood_of_hosts_is_stopped_at_a_limit_and_room_comes_back_when_ids_run_out()
    {
        using var rig = new Rig();
        for (var count = 0; count < DeskRegistry.MaxHosts; count++)
        {
            Assert.Equal(DeskRegistry.RegisterProblem.None, rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Problem);
        }

        Assert.Equal(DeskRegistry.RegisterProblem.Full, rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Problem);

        rig.Now = Rig.Start.AddMinutes(3);
        Assert.Equal(DeskRegistry.RegisterProblem.None, rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Problem);
    }

    [Fact]
    public void An_id_that_is_taken_is_not_given_twice()
    {
        var offered = new Queue<string>(["123456789", "123456789", "123456789", "987654321"]);
        using var rig = new Rig(newId: () => offered.Dequeue());

        var first = rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Host!;
        var second = rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Host!;

        Assert.Equal("123456789", first.DeskId);
        Assert.Equal("987654321", second.DeskId);
    }

    [Fact]
    public void A_device_keeps_its_id_and_no_host_gets_it()
    {
        var offered = new Queue<string>(["111111111", "111111111", "222222222"]);
        using var rig = new Rig(newId: () => offered.Dequeue());
        var server = Guid.NewGuid();

        Assert.Equal("111111111", rig.Registry.DeviceId(server));
        Assert.Equal("111111111", rig.Registry.DeviceId(server));
        Assert.Equal("222222222", rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Host!.DeskId);
        Assert.Equal(server, rig.Registry.DeviceOf("111111111"));

        // After a restart (the file is read again) the id is the same.
        var again = new DeskRegistry(new DeskJsonStore(rig.Folder), () => rig.Now);
        Assert.Equal("111111111", again.DeviceId(server));
    }

    [Fact]
    public void An_id_without_a_socket_runs_out_after_two_minutes()
    {
        using var rig = new Rig();
        var registration = rig.Registry.Register(Request(), DeskApi.QuickOn, "a");
        var id = registration.Host!.DeskId;

        rig.Now = Rig.Start.AddSeconds(119);
        Assert.NotNull(rig.Registry.Find(id));
        Assert.NotNull(rig.Registry.FindByToken(registration.Token));

        rig.Now = Rig.Start.AddSeconds(120);
        Assert.Null(rig.Registry.Find(id));
        Assert.Null(rig.Registry.FindByToken(registration.Token));
    }

    [Fact]
    public async Task An_id_lives_while_its_socket_does_and_two_minutes_after()
    {
        using var rig = new Rig();
        var (host, peer, serving) = await rig.ConnectHostAsync();

        rig.Now = Rig.Start.AddMinutes(30);
        Assert.NotNull(rig.Registry.Find(host.DeskId));

        // The socket ends: from now (the registry's clock) two minutes are left.
        await peer.Socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await serving.WaitAsync(Peer.Wait);
        Assert.False(host.IsConnected);

        rig.Now = Rig.Start.AddMinutes(30).AddSeconds(100);
        Assert.NotNull(rig.Registry.Find(host.DeskId));
        rig.Now = Rig.Start.AddMinutes(32).AddSeconds(1);
        Assert.Null(rig.Registry.Find(host.DeskId));
    }

    [Fact]
    public void A_wrong_or_foreign_token_finds_no_host()
    {
        using var rig = new Rig();
        var registration = rig.Registry.Register(Request(), DeskApi.QuickOn, "a");

        Assert.StartsWith(DeskApi.QuickTokenPrefix, registration.Token);
        Assert.Null(rig.Registry.FindByToken(registration.Token + "x"));
        Assert.Null(rig.Registry.FindByToken("mgd_" + registration.Token![4..]));
        Assert.Null(rig.Registry.FindByToken(null));
        Assert.Null(rig.Registry.FindByToken(""));
    }

    [Fact]
    public void An_invitation_counts_seven_days_is_stored_in_a_file_and_is_typed_forgivingly()
    {
        using var rig = new Rig();
        var user = Guid.NewGuid();
        var invite = rig.Registry.CreateInvite(user, "  Frau Müller\n");

        Assert.Equal(DeskApi.InviteLength, invite.Code.Length);
        Assert.All(invite.Code, character => Assert.Contains(character, DeskApi.InviteAlphabet));
        Assert.Equal("Frau Müller", invite.Note);
        Assert.Equal(Rig.Start.AddDays(7), invite.Expires);
        Assert.Contains(invite.Code, File.ReadAllText(Path.Combine(rig.Folder, "desk-invites.json")));

        // A host with it (typed in lower case, with a blank) gets an id, owned by the supporter.
        var host = rig.Registry.Register(Request(" " + invite.Code.ToLowerInvariant()), DeskApi.QuickInvite, "a").Host;
        Assert.Equal(user, host?.InviteOwnerId);
        Assert.Equal(invite.Code, host?.Invite);

        // Read again from the file: still there. After seven days it is gone, and a host with it gets nothing.
        var again = new DeskRegistry(new DeskJsonStore(rig.Folder), () => rig.Now);
        Assert.Single(again.InvitesOf(user));
        rig.Now = Rig.Start.AddDays(7).AddSeconds(1);
        var late = new DeskRegistry(new DeskJsonStore(rig.Folder), () => rig.Now);
        Assert.Empty(late.InvitesOf(user));
        Assert.Equal(DeskRegistry.RegisterProblem.InviteUnknown, late.Register(Request(invite.Code), DeskApi.QuickOn, "a").Problem);
    }

    [Fact]
    public void QuickDesk_off_or_only_with_an_invitation_is_kept_to()
    {
        using var rig = new Rig();
        var invite = rig.Registry.CreateInvite(Guid.NewGuid(), null);

        Assert.Equal(DeskRegistry.RegisterProblem.Off, rig.Registry.Register(Request(), DeskApi.QuickOff, "a").Problem);
        Assert.Equal(DeskRegistry.RegisterProblem.Off, rig.Registry.Register(Request(invite.Code), DeskApi.QuickOff, "a").Problem);
        Assert.Equal(DeskRegistry.RegisterProblem.InviteRequired, rig.Registry.Register(Request(), DeskApi.QuickInvite, "a").Problem);
        Assert.Equal(DeskRegistry.RegisterProblem.InviteUnknown, rig.Registry.Register(Request("ZZZZ"), DeskApi.QuickInvite, "a").Problem);
        Assert.Equal(DeskRegistry.RegisterProblem.None, rig.Registry.Register(Request(invite.Code), DeskApi.QuickInvite, "a").Problem);
        Assert.Equal(DeskRegistry.RegisterProblem.None, rig.Registry.Register(Request(), DeskApi.QuickOn, "a").Problem);
        Assert.Equal(DeskRegistry.RegisterProblem.None, rig.Registry.Register(Request(invite.Code), DeskApi.QuickOn, "a").Problem);
    }

    [Fact]
    public async Task Whoever_made_the_invitation_sees_the_host_and_nobody_else_but_those_with_the_right()
    {
        using var rig = new Rig();
        var anna = Rig.User("anna");
        var bernd = Rig.User("bernd");
        var admin = Rig.User("root", admin: true);
        var lead = Rig.User("lead", seesAll: true);
        var invite = rig.Registry.CreateInvite(anna.Id, "Frau Müller");
        var (invited, _, _) = await rig.ConnectHostAsync(invite.Code);
        var (open, _, _) = await rig.ConnectHostAsync();

        IEnumerable<string> Seen(MatgateUser user) => rig.Registry.SessionsFor(Rig.Person(user), []).Select(entry => entry.DeskId);

        Assert.Equal([invited.DeskId], Seen(anna));
        // Someone else's invitation is invisible, and so is a host that came without one.
        Assert.Empty(Seen(bernd));
        string[] both = [invited.DeskId, open.DeskId];
        Assert.Equal(both.Order(), Seen(admin).Order());
        Assert.Equal(both.Order(), Seen(lead).Order());

        var entry = rig.Registry.SessionsFor(Rig.Person(anna), []).Single();
        Assert.Equal(("quick", "KUNDE-PC", "windows", invite.Code, false), (entry.Kind, entry.Name, entry.Os, entry.Invite, entry.Busy));
    }

    [Fact]
    public async Task A_host_that_is_not_connected_yet_is_not_listed()
    {
        using var rig = new Rig();
        var anna = Rig.User("anna");
        var invite = rig.Registry.CreateInvite(anna.Id, null);
        rig.Registry.Register(Request(invite.Code), DeskApi.QuickOn, "a");

        Assert.Empty(rig.Registry.SessionsFor(Rig.Person(anna), []));
        await rig.ConnectHostAsync(invite.Code);
        Assert.Single(rig.Registry.SessionsFor(Rig.Person(anna), []));
    }

    // The device part of the list is Matgate's (MatgateDeskDirectory: its users, its rights, its pool of agents); the library puts it into the list with the id.
    [Fact]
    public async Task An_installed_device_is_listed_for_whoever_may_connect_to_it_while_it_is_online()
    {
        using var rig = new Rig();
        var store = Stores.DataStore(rig.Folder);
        var directory = new MatgateDeskDirectory(store, rig.Agents);
        var server = new ServerEndpoint { Name = "Buchhaltung", Protocol = ServerProtocol.Agent, IsEnabled = true };
        var connect = Rig.User("connect");
        var watch = Rig.User("watch");
        var nobody = Rig.User("nobody");
        var root = Rig.User("root", admin: true);
        await store.UpdateUsersAsync(users => users.AddRange([connect, watch, nobody, root]));
        await store.UpdateServersAsync(servers => servers.Add(server));
        await store.UpdateGrantsAsync(grants =>
        {
            grants.Add(new AccessGrant { TargetKind = AccessTargetKind.Server, TargetId = server.Id, PrincipalKind = AccessPrincipalKind.User, PrincipalId = connect.Id, Level = AccessLevel.Connect });
            grants.Add(new AccessGrant { TargetKind = AccessTargetKind.Server, TargetId = server.Id, PrincipalKind = AccessPrincipalKind.User, PrincipalId = watch.Id, Level = AccessLevel.ReadOnly });
        });

        async Task<IReadOnlyList<DeskSessionEntry>> ListedAsync(MatgateUser user)
        {
            var person = Rig.Person(user);
            return rig.Registry.SessionsFor(person, await directory.OnlineDevicesAsync(person, CancellationToken.None));
        }

        // Offline: nobody sees it.
        Assert.Empty(await ListedAsync(connect));

        var pair = await SocketPair.CreateAsync();
        using var _ = pair;
        var peer = new Peer(pair.Client);
        var linking = AgentLink.AttachAsync(pair.Server, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        await peer.HelloAsync("BUCH-01");
        var link = await linking;
        rig.Agents.Attach(server.Id, link);

        var entry = Assert.Single(await ListedAsync(connect));
        Assert.Equal(("device", "Buchhaltung", rig.Registry.DeviceId(server.Id)), (entry.Kind, entry.Name, entry.DeskId));
        Assert.Equal(DeskApi.IdLength, entry.DeskId.Length);
        // Watching only is no "Connect"; no entry at all is none.
        Assert.Empty(await ListedAsync(watch));
        Assert.Empty(await ListedAsync(nobody));
        // An administrator may connect to everything.
        Assert.Single(await ListedAsync(root));

        // A connection that is switched off, or is no agent, is no device.
        await store.UpdateServersAsync(servers => servers.Single(candidate => candidate.Id == server.Id).IsEnabled = false);
        Assert.Empty(await ListedAsync(connect));
    }


    [Fact]
    public async Task Only_one_viewer_has_a_host_at_a_time()
    {
        using var rig = new Rig();
        var (host, _, _) = await rig.ConnectHostAsync();

        Assert.True(rig.Registry.TryBeginViewer(host.DeskId));
        Assert.False(rig.Registry.TryBeginViewer(host.DeskId));
        rig.Registry.EndViewer(host.DeskId);
        Assert.True(rig.Registry.TryBeginViewer(host.DeskId));
    }

    [Fact]
    public void QuickDesk_may_be_asked_for_ten_times_a_minute_by_an_address()
    {
        var now = Rig.Start;
        var limiter = new DeskQuickLimiter(() => now);

        for (var count = 0; count < DeskQuickLimiter.PerMinute; count++)
        {
            Assert.True(limiter.TryAcquire("1.2.3.4"));
        }

        Assert.False(limiter.TryAcquire("1.2.3.4"));
        // Another address has its own count.
        Assert.True(limiter.TryAcquire("5.6.7.8"));

        now = Rig.Start.AddSeconds(59);
        Assert.False(limiter.TryAcquire("1.2.3.4"));
        now = Rig.Start.AddSeconds(61);
        Assert.True(limiter.TryAcquire("1.2.3.4"));
    }

    [Fact]
    public void The_settings_are_kept_in_a_file_and_an_unknown_mode_means_on()
    {
        using var rig = new Rig();
        Assert.Equal(DeskApi.QuickOn, rig.Settings.Current.QuickDesk);

        rig.Settings.Save(DeskApi.QuickInvite, "  Support Schmoldt IT\n");
        var again = new DeskSettingsStore(new DeskJsonStore(rig.Folder));
        Assert.Equal((DeskApi.QuickInvite, "Support Schmoldt IT"), (again.Current.QuickDesk, again.Current.DisplayName));

        rig.Settings.Save("something else", null);
        Assert.Equal(DeskApi.QuickOn, rig.Settings.Current.QuickDesk);
    }

    [Fact]
    public void The_journal_keeps_the_newest_sessions()
    {
        using var rig = new Rig();
        for (var index = 0; index < DeskJsonStore.MaxLogEntries + 20; index++)
        {
            rig.Store.Record(new DeskLogEntry { Started = Rig.Start.AddMinutes(index), DeskId = index.ToString(), Outcome = "accepted" });
        }

        var recent = rig.Store.Recent(1000);
        Assert.Equal(DeskJsonStore.MaxLogEntries, recent.Count);
        Assert.Equal((DeskJsonStore.MaxLogEntries + 19).ToString(), recent[0].DeskId);
        Assert.Equal(new DeskJsonStore(rig.Folder).Recent(1).Single().DeskId, recent[0].DeskId);
    }

    [Fact]
    public void Ids_are_shown_in_threes_and_read_back_from_what_a_person_typed()
    {
        Assert.Equal("123 456 789", DeskApi.FormatId("123456789"));
        Assert.Equal("123456789", DeskApi.ParseId("123 456 789"));
        Assert.Equal("123456789", DeskApi.ParseId("123-456-789"));
        Assert.Null(DeskApi.ParseId("12345678"));
        Assert.Null(DeskApi.ParseId("12345678a"));
        Assert.Null(DeskApi.ParseId(null));
    }
}
