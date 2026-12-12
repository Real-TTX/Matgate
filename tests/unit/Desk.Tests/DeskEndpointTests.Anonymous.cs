using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Mat.Desk.Server;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Matgate.Desk.Tests;

// Step 13 (docs/thixdesk-plan.md) on Matgate's wiring: the setting "Anonyme Verbindungen" in desk-settings.json, and an anonymous session whose ticket is signed with the key in
// Matgate's data folder.
public sealed partial class DeskEndpointTests
{
    [Fact]
    public async Task Anonymous_connections_are_off_until_switched_on_and_kept_in_the_file_only_when_on()
    {
        var path = Path.Combine(_folder, "desk-settings.json");
        Assert.False(_settings.Current.AnonymousConnections);
        Assert.DoesNotContain(DeskApi.FeatureAnonymous, (await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json))!.Features);

        _settings.Save(new DeskSettings { AnonymousConnections = true });
        Assert.True(JsonNode.Parse(File.ReadAllText(path))!["anonymousConnections"]!.GetValue<bool>());
        Assert.True(new DeskSettingsStore(new DeskJsonStore(_folder)).Current.AnonymousConnections);
        Assert.Contains(DeskApi.FeatureAnonymous, (await _http.GetFromJsonAsync<DeskInfo>(DeskApi.InfoPath, DeskApi.Json))!.Features);
        // The old way of saving (QuickDesk and the name) keeps it.
        _settings.Save(DeskApi.QuickInvite, "Support");
        Assert.True(_settings.Current.AnonymousConnections);

        _settings.Save(new DeskSettings());
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["anonymousConnections"]);
        // Matgate has no relay nodes unless MATGATE_DESK_NODE_KEYS names their keys: the ways of the nodes do not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Request(HttpMethod.Post, DeskApi.NodeHeartbeatPath, "some-key", new NodeHeartbeat("n", "wss://n.example.com", "1", [])))).StatusCode);
    }

    [Fact]
    public async Task An_anonymous_session_on_Matgate_is_signed_with_the_key_in_the_data_folder_and_journaled_as_anonymous()
    {
        _settings.Save(new DeskSettings { AnonymousConnections = true });
        var keyFile = Path.Combine(_folder, "desk-ticket.key");
        // Nothing is written before a ticket is needed.
        Assert.False(File.Exists(keyFile));

        var registered = (await (await QuickAsync()).Content.ReadFromJsonAsync<QuickResponse>(DeskApi.Json))!;
        var (attach, _) = await ConnectAsync(DeskApi.AttachPath, registered.AttachToken);
        var host = new Peer(attach!);
        await host.SendAsync("hello", new JsonObject
        {
            ["name"] = "KUNDE-PC",
            ["version"] = "test",
            ["machine"] = "KUNDE-PC",
            ["user"] = "kunde",
            ["os"] = "windows",
            ["plugins"] = new JsonArray(new JsonObject { ["id"] = "screen", ["kind"] = "screen", ["title"] = "Screen" }),
            ["deskFeatures"] = new JsonArray(DeskApi.HostFeatureViewMode, DeskApi.HostFeatureAnonymous),
        });
        await Rig.Until(() => _app.Services.GetRequiredService<DeskRegistry>().Find(registered.DeskId) is { IsConnected: true });

        var answer = await _http.SendAsync(Request(HttpMethod.Post, DeskApi.AnonymousPath, null, new AnonymousRequest(DeskApi.FormatId(registered.DeskId))));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var session = (await answer.Content.ReadFromJsonAsync<AnonymousResponse>(DeskApi.Json))!;
        Assert.True(File.Exists(keyFile));
        // A restart signs with the same key.
        Assert.Equal(
            _app.Services.GetRequiredService<DeskTickets>().PublicKey,
            new DeskTickets(new DeskServerOptions(), keyFile).PublicKey);

        var (socket, refused) = await ConnectAsync(new Uri(session.Relay).PathAndQuery, session.Ticket);
        Assert.Null(refused);
        var viewer = new Peer(socket!);
        await viewer.SendAsync(DeskOps.Hello, new JsonObject { ["session"] = session.Session });
        var hello = (await host.ExpectAsync(DeskOps.Hello)).Data!;
        Assert.Equal((DeskApi.AnonymousViewer, "Matgate", true, 900), (hello["viewer"]!.GetValue<string>(), hello["server"]!.GetValue<string>(), hello["anonymous"]!.GetValue<bool>(), hello["limit"]!.GetValue<int>()));
        await host.SendAsync(DeskOps.Denied, new JsonObject { ["session"] = session.Session, ["reason"] = DeskDeniedReasons.Declined });
        Assert.Equal(DeskDeniedReasons.Declined, (await viewer.ExpectAsync(DeskOps.Denied)).Data!["reason"]!.GetValue<string>());
        await viewer.ClosedAsync();

        var store = _app.Services.GetRequiredService<DeskJsonStore>();
        await Rig.Until(() => store.Recent(5).Count > 0);
        var line = store.Recent(1).Single();
        Assert.Equal((true, "declined", "declined", DeskApi.AnonymousViewer), (line.Anonymous, line.Outcome, line.EndReason, line.UserName));
        Assert.False(string.IsNullOrEmpty(line.Address));
        attach!.Dispose();
    }
}
