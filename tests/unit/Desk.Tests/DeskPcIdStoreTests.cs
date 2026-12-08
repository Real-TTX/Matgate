using System.Text.Json.Nodes;
using Mat.Desk.Server;
using Mat.Remote.Contracts.Desk;
using Matgate.Services;
using Xunit;

namespace Matgate.Desk.Tests;

// Step 10 (docs/thixdesk-plan.md): Matgate keeps the fixed Desk-ID of a PC in its data folder (desk-pcids.json, desk-retired.json) - only hashes, and nothing of it changes what was stored before.
public sealed class DeskPcIdStoreTests : IDisposable
{
    private static readonly string Key = PcKey.Compute("01234567-89ab-cdef-0123-456789abcdef", new Uri("https://desk.example.com"))!;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-desk-pcids-" + Guid.NewGuid().ToString("N"));

    public DeskPcIdStoreTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static QuickRequest Asks() => new("KUNDE-PC", "windows", "1.0", null, Key);

    // The host connects: only then is the id the PC's entry (the socket is the library's AgentLink, which a test of the registry alone cannot make).
    private static string RegisterAndConnect(DeskRegistry registry)
    {
        var host = registry.Register(Asks(), DeskApi.QuickOn, "x").Host!;
        registry.Claim(host);
        return host.DeskId;
    }

    [Fact]
    public void A_data_folder_from_before_the_fixed_ids_holds_none_and_gets_the_two_files_when_the_first_PC_registers()
    {
        var store = new DeskJsonStore(_folder);
        Assert.Empty(store.LoadPcIds());
        Assert.Empty(store.LoadRetiredIds());
        Assert.False(File.Exists(Path.Combine(_folder, "desk-pcids.json")));

        var registry = new DeskRegistry(store);
        var hostId = RegisterAndConnect(registry);

        var written = JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "desk-pcids.json")))!.AsArray();
        var entry = Assert.Single(written)!.AsObject();
        Assert.Equal(["keyHash", "deskId", "created", "lastUsed", "proven"], entry.Select(pair => pair.Key).ToArray());
        Assert.Equal((PcKey.Hash(Key), hostId), (entry["keyHash"]!.GetValue<string>(), entry["deskId"]!.GetValue<string>()));
        // The key itself is nowhere in the data folder.
        Assert.All(Directory.GetFiles(_folder), file => Assert.DoesNotContain(Key, File.ReadAllText(file)));
    }

    [Fact]
    public void That_a_person_looked_at_a_PC_is_kept_across_a_restart_and_a_data_folder_without_the_field_reads_as_not_proven()
    {
        var now = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var first = new DeskRegistry(new DeskJsonStore(_folder), () => now);
        var id = RegisterAndConnect(first);
        Assert.NotNull(first.BeginSession(id, "KUNDE-PC", "Sue"));
        first.SetSessionMode(id, DeskModes.Control);
        first.Flush();

        var path = Path.Combine(_folder, "desk-pcids.json");
        Assert.True(Assert.Single(new DeskJsonStore(_folder).LoadPcIds()).Proven);
        Assert.True(JsonNode.Parse(File.ReadAllText(path))!.AsArray()[0]!["proven"]!.GetValue<bool>());

        // A file from before the field: no "proven" in it, so the entry is read as one nobody looked at.
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"proven\": true", "\"unknown\": 1"));
        Assert.False(Assert.Single(new DeskJsonStore(_folder).LoadPcIds()).Proven);
    }

    [Fact]
    public void The_id_of_a_PC_is_the_same_after_a_restart_of_Matgate_and_an_expired_one_is_kept_as_a_hash_only()
    {
        var now = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var first = new DeskRegistry(new DeskJsonStore(_folder), () => now);
        var id = RegisterAndConnect(first);

        // A new process on the same folder.
        now += TimeSpan.FromDays(30);
        var restarted = new DeskRegistry(new DeskJsonStore(_folder), () => now);
        Assert.Equal(id, restarted.Register(Asks(), DeskApi.QuickOn, "x").Host!.DeskId);

        // Nobody uses it for 91 days: it expires, and what stays is the hash of the id in desk-retired.json.
        now += TimeSpan.FromDays(91);
        Assert.Equal(1, restarted.Cleanup());
        var retired = JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "desk-retired.json")))!.AsArray();
        Assert.Equal(PcKey.HashId(id), Assert.Single(retired)!["idHash"]!.GetValue<string>());
        Assert.DoesNotContain(id, File.ReadAllText(Path.Combine(_folder, "desk-retired.json")));
        Assert.Empty(new DeskJsonStore(_folder).LoadPcIds());

        // ... and it is still barred after another restart.
        var again = new DeskRegistry(new DeskJsonStore(_folder), () => now);
        Assert.Equal((0, 1), again.IdCounts());
    }

    [Fact]
    public void A_journal_line_of_a_session_with_a_mode_carries_it_and_one_without_is_written_as_it_always_was()
    {
        var store = new DeskJsonStore(_folder);
        store.Record(new DeskLogEntry { Started = DateTimeOffset.UnixEpoch, Ended = DateTimeOffset.UnixEpoch, UserName = "anna", DeskId = "111111111", HostName = "X", Outcome = "accepted" });
        store.Record(new DeskLogEntry { Started = DateTimeOffset.UnixEpoch, Ended = DateTimeOffset.UnixEpoch, UserName = "anna", DeskId = "111111111", HostName = "X", Outcome = "accepted", Mode = DeskModes.View, ControlGranted = true });

        var lines = JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "desk-log.json")))!.AsArray();
        Assert.Equal(["kind", "started", "ended", "userId", "userName", "deskId", "hostName", "hostKind", "outcome"], lines[0]!.AsObject().Select(pair => pair.Key).ToArray());
        Assert.Equal(("view", true), (lines[1]!["mode"]!.GetValue<string>(), lines[1]!["controlGranted"]!.GetValue<bool>()));
        var read = new DeskJsonStore(_folder).Recent(5);
        Assert.Equal((DeskModes.View, true, null), (read[0].Mode, read[0].ControlGranted, read[1].Mode));
    }
}
