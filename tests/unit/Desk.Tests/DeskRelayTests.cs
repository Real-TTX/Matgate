using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Mat.Desk.Server;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Xunit;

namespace Matgate.Desk.Tests;

// The handshake between a viewer and a QuickDesk host through Matgate: a fake host and a fake viewer, each on a WebSocket pair.
public sealed class DeskRelayTests
{
    private const string Session = "viewer-session-1";

    [Fact]
    public async Task The_handshake_goes_through_and_the_screen_opens_only_after_the_host_said_yes()
    {
        using var rig = new Rig();
        var anna = Rig.User("anna");
        anna.DisplayName = "Anna Meier";
        rig.Settings.Save(DeskApi.QuickOn, "Support Schmoldt IT");
        var (host, hostPeer, _) = await rig.ConnectHostAsync();
        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(anna));

        // The viewer greets; the host hears it with what only the server can say: who asks, for which server, whether the invitation is theirs.
        await viewer.SendAsync(DeskOps.Hello);
        var hello = await hostPeer.ExpectAsync(DeskOps.Hello);
        Assert.Equal(Session, hello.Text("session"));
        Assert.Equal("Anna Meier", hello.Text("viewer"));
        Assert.Equal("Support Schmoldt IT", hello.Text("server"));
        Assert.False(hello.Bool("inviteOwner"));
        Assert.Equal(DeskApi.PictureTiles, hello.Text("picture"));

        // The host asks for the password; the viewer answers; the server looks into neither.
        await hostPeer.SendAsync(DeskOps.Auth, Peer.Data(Session, ("passwordRequired", true)));
        var auth = await viewer.ExpectAsync(DeskOps.Auth);
        Assert.True(auth.Bool("passwordRequired"));
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "x7k2pq", ["session"] = "somebody-elses-session" });
        var password = await hostPeer.ExpectAsync(DeskOps.Password);
        Assert.Equal(("x7k2pq", Session), (password.Text("password"), password.Text("session")));

        // A "password" that is no try at a password of six characters is not passed on (the next one is).
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = new string('x', 5000) });
        await viewer.SendAsync(DeskOps.Password, new JsonObject { ["password"] = "second" });
        Assert.Equal("second", (await hostPeer.ExpectAsync(DeskOps.Password)).Text("password"));

        // Until the person at the machine has said yes, the viewer's input goes nowhere, and the host's picture does not reach the viewer.
        await viewer.SendAsync("screen.input", Peer.Data(Session, ("x", 1)));
        await hostPeer.SendAsync("screen.tiles", Peer.Data(Session, ("seq", 1)));
        Assert.True(await viewer.QuietAsync(TimeSpan.FromMilliseconds(300)));

        await hostPeer.SendAsync(DeskOps.Accepted, Peer.Data(Session));
        await viewer.ExpectAsync(DeskOps.Accepted);

        var open = await hostPeer.ExpectAsync("screen.open");
        Assert.Equal("req", open.Kind);
        Assert.Equal((Session, DeskApi.PictureTiles), (open.Text("session"), open.Text("picture")));
        await hostPeer.SendAsync("screen.open", new JsonObject { ["width"] = 1920, ["height"] = 1080 }, kind: "res", id: open.Id);
        var ready = await viewer.ExpectAsync("screen.ready");
        Assert.Equal(1920, ready.Int("width"));

        // From now on the picture goes to the viewer and its input to the host - in its own session, whatever it says.
        await hostPeer.SendAsync("screen.tiles", Peer.Data(Session, ("seq", 2)));
        Assert.Equal(2, (await viewer.ExpectAsync("screen.tiles")).Int("seq"));
        await viewer.SendAsync("screen.input", Peer.Data("somebody-elses-session", ("x", 2)));
        var input = await hostPeer.ExpectAsync("screen.input");
        Assert.Equal((2, Session), (input.Int("x"), input.Text("session")));

        // Kinds of messages a viewer may not send do not pass (the handshake of a host is the host's), and the viewer's "accepted" is no answer.
        await viewer.SendAsync(DeskOps.Accepted, Peer.Data(Session));
        await viewer.SendAsync("pty.input", Peer.Data(Session));
        await viewer.SendAsync("screen.key", Peer.Data(Session, ("k", 3)));
        Assert.Equal(3, (await hostPeer.ExpectAsync("screen.key")).Int("k"));

        await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await serving.WaitAsync(Peer.Wait);
        Assert.Equal("screen.close", (await hostPeer.ExpectAsync("screen.close")).Op);
        Assert.Equal(DeskOps.Bye, (await hostPeer.NextAsync())!.Op);

        var entry = Assert.Single(rig.Store.Recent(10));
        Assert.Equal(("accepted", host.DeskId, "anna", "quick"), (entry.Outcome, entry.DeskId, entry.UserName, entry.HostKind));
        Assert.NotNull(entry.Ended);
    }

    [Fact]
    public async Task The_supporter_who_made_the_invitation_is_told_so_and_nobody_else()
    {
        using var rig = new Rig();
        var anna = Rig.User("anna");
        var bernd = Rig.User("bernd");
        var invite = rig.Registry.CreateInvite(anna.Id, null);
        var (host, hostPeer, _) = await rig.ConnectHostAsync(invite.Code);

        var (owner, _) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(anna));
        await owner.SendAsync(DeskOps.Hello);
        Assert.True((await hostPeer.ExpectAsync(DeskOps.Hello)).Bool("inviteOwner"));
        await owner.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await hostPeer.ExpectAsync(DeskOps.Bye);

        var (other, _) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(bernd), session: "viewer-session-2");
        await other.SendAsync(DeskOps.Hello);
        Assert.False((await hostPeer.ExpectAsync(DeskOps.Hello)).Bool("inviteOwner"));
    }

    [Theory]
    [InlineData(DeskDeniedReasons.Declined, DeskDeniedReasons.Declined)]
    [InlineData(DeskDeniedReasons.Password, DeskDeniedReasons.Password)]
    [InlineData("whatever the host makes up", DeskDeniedReasons.Declined)]
    public async Task A_host_that_says_no_ends_the_session_and_gives_the_host_back(string said, string told)
    {
        using var rig = new Rig();
        var (host, hostPeer, _) = await rig.ConnectHostAsync();
        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(Rig.User("anna")));
        await viewer.SendAsync(DeskOps.Hello);
        await hostPeer.ExpectAsync(DeskOps.Hello);

        await hostPeer.SendAsync(DeskOps.Denied, Peer.Data(Session, ("reason", said)));
        var denied = await viewer.ExpectAsync(DeskOps.Denied);
        Assert.Equal(told, denied.Text("reason"));

        // The socket ends, and nothing was opened.
        Assert.True(await viewer.ClosedAsync());
        await serving.WaitAsync(Peer.Wait);
        Assert.Equal(told, rig.Store.Recent(1).Single().Outcome);
        Assert.True(rig.Registry.TryBeginViewer(host.DeskId));
    }

    [Fact]
    public async Task A_second_viewer_is_told_the_host_is_busy_and_the_first_is_not_disturbed()
    {
        using var rig = new Rig();
        var (host, hostPeer, _) = await rig.ConnectHostAsync();
        var target = rig.QuickTarget(host);
        var (first, _) = await rig.ConnectViewerAsync(target, Rig.Viewer(Rig.User("anna")));
        await first.SendAsync(DeskOps.Hello);
        await hostPeer.ExpectAsync(DeskOps.Hello);

        var (second, secondServing) = await rig.ConnectViewerAsync(target, Rig.Viewer(Rig.User("bernd")), session: "viewer-session-2");
        var denied = await second.ExpectAsync(DeskOps.Denied);
        Assert.Equal(DeskDeniedReasons.Busy, denied.Text("reason"));
        Assert.True(await second.ClosedAsync());
        await secondServing.WaitAsync(Peer.Wait);

        // The first one still gets its answer.
        await hostPeer.SendAsync(DeskOps.Auth, Peer.Data(Session, ("passwordRequired", false)));
        await first.ExpectAsync(DeskOps.Auth);
        Assert.Contains(rig.Registry.SessionsFor(Rig.Person(Rig.User("root", admin: true)), []), entry => entry.Busy);
    }

    [Fact]
    public async Task Nobody_at_the_host_answering_ends_the_session_after_the_time()
    {
        using var rig = new Rig(answerTimeout: TimeSpan.FromMilliseconds(400));
        var (host, hostPeer, _) = await rig.ConnectHostAsync();
        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(Rig.User("anna")));
        await viewer.SendAsync(DeskOps.Hello);
        await hostPeer.ExpectAsync(DeskOps.Hello);

        var denied = await viewer.ExpectAsync(DeskOps.Denied);
        Assert.Equal(DeskDeniedReasons.Timeout, denied.Text("reason"));
        Assert.True(await viewer.ClosedAsync());
        await serving.WaitAsync(Peer.Wait);
        Assert.Equal(DeskDeniedReasons.Timeout, rig.Store.Recent(1).Single().Outcome);
    }

    [Fact]
    public async Task A_viewer_that_leaves_during_the_question_tells_the_host_to_stop_asking()
    {
        using var rig = new Rig();
        var (host, hostPeer, _) = await rig.ConnectHostAsync();
        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(Rig.User("anna")));
        await viewer.SendAsync(DeskOps.Hello);
        await hostPeer.ExpectAsync(DeskOps.Hello);

        await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await serving.WaitAsync(Peer.Wait);

        var bye = await hostPeer.ExpectAsync(DeskOps.Bye);
        Assert.Equal(Session, bye.Text("session"));
        Assert.Equal("none", rig.Store.Recent(1).Single().Outcome);
        Assert.True(rig.Registry.TryBeginViewer(host.DeskId));
    }

    [Fact]
    public async Task A_host_that_goes_away_during_the_question_is_gone_for_the_viewer()
    {
        using var rig = new Rig();
        var (host, hostPeer, hostServing) = await rig.ConnectHostAsync();
        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(Rig.User("anna")));
        await viewer.SendAsync(DeskOps.Hello);
        await hostPeer.ExpectAsync(DeskOps.Hello);

        await hostPeer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await hostServing.WaitAsync(Peer.Wait);
        var denied = await viewer.ExpectAsync(DeskOps.Denied);
        Assert.Equal(DeskDeniedReasons.Gone, denied.Text("reason"));
        await serving.WaitAsync(Peer.Wait);
    }

    [Fact]
    public async Task A_viewer_that_does_not_say_hello_is_let_go()
    {
        using var rig = new Rig(helloTimeout: TimeSpan.FromMilliseconds(300));
        var (host, hostPeer, _) = await rig.ConnectHostAsync();
        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(host), Rig.Viewer(Rig.User("anna")));

        await serving.WaitAsync(Peer.Wait);
        Assert.True(await viewer.ClosedAsync());
        // The host was not bothered with a viewer that never asked.
        await hostPeer.ExpectAsync(DeskOps.Bye);
        Assert.True(rig.Registry.TryBeginViewer(host.DeskId));
    }

    [Fact]
    public async Task The_viewers_mark_reaches_the_device_and_without_a_monitor_asked_for_none_is_named()
    {
        using var rig = new Rig();
        var pair = await SocketPair.CreateAsync();
        using var _ = pair;
        var devicePeer = new Peer(pair.Client);
        var linking = AgentLink.AttachAsync(pair.Server, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        await devicePeer.HelloAsync("BUCH-02");
        var link = await linking;
        var target = new DeskTarget("555666778", "Buchhaltung", "device", link, null, WatchOnly: false);

        // As DeskEndpoints makes it from the socket's address: no monitor (-1), the mark of the viewer's window title.
        var request = new DeskScreenRequest(Session, DeskApi.PictureH264, "auto", "native", -1, 2560, 0, 0, SelfMark: "mgk3f9x2a1");
        var (viewer, serving) = await rig.ConnectViewerAsync(target, Rig.Viewer(Rig.User("anna")), asked: request);
        await viewer.SendAsync(DeskOps.Hello);
        await viewer.ExpectAsync(DeskOps.Accepted);
        var open = await devicePeer.ExpectAsync("screen.open");
        Assert.Equal("mgk3f9x2a1", open.Text(ScreenFrames.SelfMark));
        Assert.Null(open.Data!["monitor"]);
        await devicePeer.SendAsync("screen.open", new JsonObject { ["width"] = 800 }, kind: "res", id: open.Id);
        await viewer.ExpectAsync("screen.ready");

        // Said once more in screen.config (the way every server passes), with the person's own fit: both reach the device as they are.
        await viewer.SendAsync("screen.config", Peer.Data(Session, (ScreenFrames.SelfMark, "mgk3f9x2a1"), (ScreenFrames.FitUser, true)));
        var config = await devicePeer.ExpectAsync("screen.config");
        Assert.Equal("mgk3f9x2a1", config.Text(ScreenFrames.SelfMark));
        Assert.True(config.Bool(ScreenFrames.FitUser));

        await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await serving.WaitAsync(Peer.Wait);
    }

    [Fact]
    public async Task An_installed_device_needs_no_password_and_no_question_but_the_rights_of_the_user()
    {
        using var rig = new Rig();
        var pair = await SocketPair.CreateAsync();
        using var _ = pair;
        var devicePeer = new Peer(pair.Client);
        var linking = AgentLink.AttachAsync(pair.Server, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        await devicePeer.HelloAsync("BUCH-01");
        var link = await linking;
        var target = new DeskTarget("555666777", "Buchhaltung", "device", link, null, WatchOnly: true);

        var (viewer, serving) = await rig.ConnectViewerAsync(target, Rig.Viewer(Rig.User("anna")), picture: DeskApi.PictureH264);
        await viewer.SendAsync(DeskOps.Hello);

        // The server answers for the device (no handshake with it), and the screen opens at once.
        await viewer.ExpectAsync(DeskOps.Accepted);
        var open = await devicePeer.ExpectAsync("screen.open");
        Assert.Equal(DeskApi.PictureH264, open.Text("picture"));
        await devicePeer.SendAsync("screen.open", new JsonObject { ["width"] = 800 }, kind: "res", id: open.Id);
        await viewer.ExpectAsync("screen.ready");

        // Someone who may only watch: input is dropped, the acknowledgements of the picture pass.
        await viewer.SendAsync("screen.input", Peer.Data(Session, ("x", 1)));
        await viewer.SendAsync("screen.ack", Peer.Data(Session, ("seq", 7)));
        Assert.Equal(7, (await devicePeer.ExpectAsync("screen.ack")).Int("seq"));

        await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await serving.WaitAsync(Peer.Wait);
        await devicePeer.ExpectAsync("screen.close");
        var entry = rig.Store.Recent(1).Single();
        Assert.Equal(("device", "accepted"), (entry.HostKind, entry.Outcome));
    }

    [Fact]
    public async Task A_host_without_a_screen_cannot_be_opened()
    {
        using var rig = new Rig();
        var registration = rig.Registry.Register(new QuickRequest("KUNDE-PC", "windows", "1", null), DeskApi.QuickOn, "a");
        var pair = await SocketPair.CreateAsync();
        using var _ = pair;
        var hostPeer = new Peer(pair.Client);
        using var stop = new CancellationTokenSource();
        var hostServing = rig.Relay.ServeHostAsync(pair.Server, registration.Host!, stop.Token);
        await hostPeer.HelloAsync(screen: false);
        await Rig.Until(() => registration.Host!.IsConnected);

        var (viewer, serving) = await rig.ConnectViewerAsync(rig.QuickTarget(registration.Host!), Rig.Viewer(Rig.User("anna")));
        await viewer.SendAsync(DeskOps.Hello);
        await hostPeer.ExpectAsync(DeskOps.Hello);
        await hostPeer.SendAsync(DeskOps.Accepted, Peer.Data(Session));
        await viewer.ExpectAsync(DeskOps.Accepted);
        var error = await viewer.ExpectAsync("screen.error");
        Assert.Contains("screen", error.Text("message"));
        await serving.WaitAsync(Peer.Wait);

        stop.Cancel();
        await hostServing.WaitAsync(Peer.Wait);
    }
}
