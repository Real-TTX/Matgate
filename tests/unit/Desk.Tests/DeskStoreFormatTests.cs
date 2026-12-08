using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mat.Desk.Server;
using Matgate.Services;
using Xunit;

namespace Matgate.Desk.Tests;

// The desk side became the library Mat.Desk.Server (step 7) and Matgate keeps its data in DeskJsonStore. What was stored before - written by the version before the
// move, OldFormat/*.json - is read as it was, and what is written is the same text again.
public sealed class DeskStoreFormatTests : IDisposable
{
    private static readonly Guid Anna = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Device = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly DateTimeOffset Written = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-desk-format-" + Guid.NewGuid().ToString("N"));

    public DeskStoreFormatTests()
    {
        Directory.CreateDirectory(_folder);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "OldFormat"), "*.json"))
        {
            File.Copy(file, Path.Combine(_folder, Path.GetFileName(file)));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static string Text(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private string Own(string name) => Path.Combine(_folder, name);

    private string Original(string name) => Text(Path.Combine(AppContext.BaseDirectory, "OldFormat", name));

    [Fact]
    public void Invitations_and_the_ids_of_devices_of_the_old_files_are_read_as_they_were()
    {
        var registry = new DeskRegistry(new DeskJsonStore(_folder), () => Written.AddDays(1));

        var invites = registry.InvitesOf(Anna);
        Assert.Equal(["EJCJ", "52CH"], invites.Select(invite => invite.Code).ToArray());
        var withNote = invites.Single(invite => invite.Code == "EJCJ");
        Assert.Equal(("Frau Müller", Written, Written.AddDays(7)), (withNote.Note, withNote.Created, withNote.Expires));
        Assert.Equal("", invites.Single(invite => invite.Code == "52CH").Note);
        Assert.True(registry.IsInviteValid("ejcj"));

        Assert.Equal("439820612", registry.DeviceId(Device));
        Assert.Equal(Device, registry.DeviceOf("439820612"));
    }

    [Fact]
    public void A_host_with_an_invitation_of_the_old_file_is_the_supporters()
    {
        var registry = new DeskRegistry(new DeskJsonStore(_folder), () => Written.AddHours(1));

        var host = registry.Register(new Mat.Remote.Contracts.Desk.QuickRequest("KUNDE-PC", "windows", "1.0", "52CH"), Mat.Remote.Contracts.Desk.DeskApi.QuickInvite, "10.0.0.5").Host;

        Assert.Equal(Anna, host?.InviteOwnerId);
    }

    [Fact]
    public void The_settings_and_the_journal_of_the_old_files_are_read_as_they_were()
    {
        var store = new DeskJsonStore(_folder);

        var settings = new DeskSettingsStore(store).Current;
        Assert.Equal(("invite", "Support Schmoldt IT"), (settings.QuickDesk, settings.DisplayName));

        // Newest first.
        var recent = store.Recent(10);
        Assert.Equal(["987654321", "123456789"], recent.Select(entry => entry.DeskId).ToArray());
        var first = recent[1];
        Assert.Equal(("Desk session", Written, Written.AddMinutes(5), Anna, "anna", "KUNDE-PC", "quick", "accepted"),
            (first.Kind, first.Started, first.Ended, first.UserId, first.UserName, first.HostName, first.HostKind, first.Outcome));
        Assert.Equal(("device", "declined"), (recent[0].HostKind, recent[0].Outcome));
    }

    [Fact]
    public void The_devices_of_apps_of_the_old_file_are_read_as_they_were_and_their_hash_still_counts()
    {
        var devices = new AppDeviceStore(new DeskJsonStore(_folder));

        var device = Assert.Single(devices.ForUser(Anna));
        Assert.Equal(("thixdesk", "ANNA-PC", "10.0.0.7"), (device.App, device.Name, device.LastAddress));
        Assert.Equal(Guid.Parse("2096c037-ec09-4870-aed3-f50c29bbf0f6"), device.Id);
        Assert.Equal("b52fc7b25d7fec0b40d6f56bd020c9835940fa351c2a12d6146fe63ca02d0929", device.TokenHash);
        Assert.Equal(Written, device.CreatedAt);
        Assert.Empty(devices.ForUser(Guid.NewGuid()));
    }

    [Fact]
    public void What_is_written_back_is_the_same_text_as_what_was_read()
    {
        var store = new DeskJsonStore(_folder);

        store.SaveInvites(store.LoadInvites());
        store.SaveDeviceIds(store.LoadDeviceIds());
        store.SaveSettings(store.LoadSettings());
        store.SaveAppDevices(store.LoadAppDevices());

        foreach (var name in new[] { "desk-invites.json", "desk-devices.json", "desk-settings.json", "app-devices.json" })
        {
            Assert.Equal(Original(name), Text(Own(name)));
        }
    }

    [Fact]
    public void A_new_session_is_added_to_the_journal_after_the_old_ones_which_stay_as_they_were()
    {
        var store = new DeskJsonStore(_folder);
        store.Record(new DeskLogEntry { Started = Written.AddDays(1), Ended = Written.AddDays(1), UserId = Anna, UserName = "anna", DeskId = "555555555", HostName = "X", Outcome = "busy" });

        var now = JsonNode.Parse(File.ReadAllText(Own("desk-log.json")))!.AsArray();
        var before = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "OldFormat", "desk-log.json")))!.AsArray();
        Assert.Equal(3, now.Count);
        Assert.True(JsonNode.DeepEquals(before[0], now[0]));
        Assert.True(JsonNode.DeepEquals(before[1], now[1]));
        Assert.Equal("busy", now[2]!["outcome"]!.GetValue<string>());
        Assert.Equal(["kind", "started", "ended", "userId", "userName", "deskId", "hostName", "hostKind", "outcome"], now[2]!.AsObject().Select(pair => pair.Key).ToArray());
    }

    [Fact]
    public void A_desk_file_that_cannot_be_read_holds_nothing_but_the_file_of_the_apps_is_an_error()
    {
        foreach (var name in new[] { "desk-invites.json", "desk-devices.json", "desk-settings.json", "desk-log.json", "app-devices.json" })
        {
            File.WriteAllText(Own(name), "{ this is not json");
        }

        var store = new DeskJsonStore(_folder);
        Assert.Empty(store.LoadInvites());
        Assert.Empty(store.LoadDeviceIds());
        Assert.Equal(("on", ""), (store.LoadSettings().QuickDesk, store.LoadSettings().DisplayName));
        Assert.Empty(store.Recent(10));
        Assert.ThrowsAny<Exception>(() => store.LoadAppDevices());
    }

    [Fact]
    public void A_folder_without_any_of_the_files_is_an_empty_desk()
    {
        var empty = new DeskJsonStore(Path.Combine(_folder, "nothing-here"));

        Assert.Empty(empty.LoadInvites());
        Assert.Empty(empty.LoadDeviceIds());
        Assert.Empty(empty.LoadAppDevices());
        Assert.Empty(empty.Recent(10));
        Assert.Equal(Mat.Remote.Contracts.Desk.DeskApi.QuickOn, empty.LoadSettings().QuickDesk);
    }

    [Fact]
    public void A_token_whose_hash_is_in_the_old_file_signs_in()
    {
        // The hash of a token is SHA-256 of the token in hex, as it always was.
        const string token = "mgd_a-token-from-before-the-move";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        File.WriteAllText(Own("app-devices.json"), $$"""
            [
              {
                "id": "2096c037-ec09-4870-aed3-f50c29bbf0f6",
                "userId": "11111111-2222-3333-4444-555555555555",
                "app": "thixdesk",
                "name": "ANNA-PC",
                "tokenHash": "{{hash}}",
                "createdAt": "2026-12-07T12:00:00+00:00",
                "lastUsedAt": "2026-12-07T12:00:00+00:00",
                "lastAddress": "10.0.0.7"
              }
            ]
            """);

        var devices = new AppDeviceStore(new DeskJsonStore(_folder));

        Assert.Equal(Anna, devices.FindByToken(token)?.UserId);
        Assert.Null(devices.FindByToken("mgd_not-the-one"));
        Assert.Null(devices.FindByToken(null));
    }
}
