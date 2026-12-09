extern alias MatgateServer;

using System.Net;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Desk;
using Xunit;
using ServerDesk = MatgateServer::Mat.Desk.Server;

namespace Matgate.DeskHost.Tests;

// Step 11 B (docs/thixdesk-plan.md) with the real thing on both sides: the desk host (DeskHost, its question and its installer callback) against Matgate's server side (DeskRelay, the permit,
// the devices in Matgate's own store) and a fake viewer - and the permit traded the way the elevated setup trades it (DeskPermitClient, over HTTP).
public sealed partial class DeskHostEndToEndTests
{
    private sealed record PermanentRig(Matgate.Agent.Desk.DeskHost Host, Questions Questions, List<DeskPermanentRequest> Asked, List<DeskPermanentGrant> Granted, Func<TaskCompletionSource<bool>> Answer);

    // A host that can be asked about permanent access: its installer callback trades the permit with the server (what the setup does) and says how it went.
    private async Task<PermanentRig> StartPermanentHostAsync(string pcKey, Func<DeskPermanentGrant, CancellationToken, Task<DeskPermanentResult>>? install = null)
    {
        await _store.UpdateUsersAsync(users => users.First(user => user.Id == _anna.Id).CanCreateServers = true);
        var questions = new Questions();
        var asked = new List<DeskPermanentRequest>();
        var granted = new List<DeskPermanentGrant>();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Matgate.Agent.Desk.DeskHost(new DeskHostOptions
        {
            Server = _base,
            Confirm = questions.Ask,
            Name = "KUNDE-PC",
            Version = "test",
            Invite = InviteCode(),
            RetryDelay = TimeSpan.FromMilliseconds(100),
            NewPassword = () => "Abc234",
            PcKeyProvider = _ => pcKey,
            ConfirmPermanent = request =>
            {
                asked.Add(request);
                answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return answer.Task;
            },
            InstallPermanent = install ?? (async (grant, token) =>
            {
                granted.Add(grant);
                var traded = await DeskPermitClient.RedeemAsync(_base, new PermitRequest(grant.Permit, "KUNDE-PC", "windows", "0.20.0", "inst1", pcKey), null, token);
                return traded.Ok ? new DeskPermanentResult(true) : new DeskPermanentResult(false, DeskPermanentResult.InstallFailed, traded.Error);
            }),
        });
        var stop = new CancellationTokenSource();
        _stops.Add(stop);
        _ = host.RunAsync(stop.Token);
        await Until(() => host.State == DeskState.Online && _registry.Find(host.DeskId)?.IsConnected == true);
        return new PermanentRig(host, questions, asked, granted, () => answer);
    }

    // The viewer in an accepted session with the host.
    private async Task<Viewer> AcceptedViewerAsync(PermanentRig rig)
    {
        var viewer = await OpenViewerAsync(rig.Host.DeskId!);
        await viewer.SendAsync(DeskOps.Hello);
        await Until(() => rig.Questions.Asked.Count == 1);
        rig.Questions.Answer.SetResult(true);
        await viewer.ExpectAsync(DeskOps.Accepted);
        await viewer.ExpectAsync("screen.ready");
        return viewer;
    }

    private static async Task<AgentFrame> PermanentStateAsync(Viewer viewer, string state)
    {
        var frame = await viewer.ExpectAnyAsync(DeskOps.Permanent);
        Assert.Equal(state, frame.Text("state"));
        return frame;
    }

    [Fact]
    public async Task A_supporter_offers_the_person_agrees_the_installer_trades_the_permit_and_the_device_is_the_supporters_with_the_PCs_id()
    {
        var rig = await StartPermanentHostAsync(KeyOne);
        var viewer = await AcceptedViewerAsync(rig);

        await viewer.SendAsync(DeskOps.OfferPermanent);
        await PermanentStateAsync(viewer, DeskPermanentStates.Asked);
        await Until(() => rig.Asked.Count == 1);
        // The person is asked by name and by server - as the server knows them.
        Assert.Equal(("Anna Meier", "Matgate"), (rig.Asked[0].Supporter, rig.Asked[0].Server));
        Assert.Equal(DeskPermanentStep.Asking, rig.Host.Permanent!.Step);
        Assert.Empty(await _store.GetServersAsync());

        rig.Answer().SetResult(true);
        await PermanentStateAsync(viewer, DeskPermanentStates.Granted);
        var registered = await PermanentStateAsync(viewer, DeskPermanentStates.Registered);
        await PermanentStateAsync(viewer, DeskPermanentStates.Done);

        // The installer got the permit from the server and traded it: the device exists, is Anna's, comes from QuickDesk and has this PC's fixed id.
        var grant = Assert.Single(rig.Granted);
        Assert.StartsWith(DeskApi.PermitPrefix, grant.Permit);
        var device = Assert.Single(await _store.GetServersAsync());
        Assert.Equal((_anna.Id, DeviceOrigins.QuickDesk, "Anna Meier"), (device.DeskRegisteredById, device.DeskOrigin, device.DeskSupporter));
        Assert.Equal(rig.Host.DeskId, registered.Text("deskId"));
        Assert.Equal(DeskPermanentStep.Done, rig.Host.Permanent.Step);

        // The permit is used up: the installer's second try gets nothing, and the journal has every step with the address.
        var again = await DeskPermitClient.RedeemAsync(_base, new PermitRequest(grant.Permit, "KUNDE-PC", "windows", "0.20.0", "inst1", KeyOne), null, CancellationToken.None);
        Assert.Equal("permit_invalid", again.Error);
        Assert.Single(await _store.GetServersAsync());
        var kinds = _journal.Recent(50).Select(entry => entry.Kind).ToList();
        Assert.Contains("Desk permanent access offered", kinds);
        Assert.Contains("Desk permanent access granted", kinds);
        Assert.Contains("Desk permanent access installed", kinds);
        Assert.All(_journal.Recent(50).Where(entry => entry.Kind.StartsWith("Desk permanent access", StringComparison.Ordinal)), entry => Assert.Equal("127.0.0.1", entry.Address));
    }

    [Fact]
    public async Task A_no_at_the_PC_leaves_the_server_as_it_was()
    {
        var rig = await StartPermanentHostAsync(KeyOne);
        var viewer = await AcceptedViewerAsync(rig);

        await viewer.SendAsync(DeskOps.OfferPermanent);
        await PermanentStateAsync(viewer, DeskPermanentStates.Asked);
        await Until(() => rig.Asked.Count == 1);
        rig.Answer().SetResult(false);

        await PermanentStateAsync(viewer, DeskPermanentStates.Declined);
        Assert.Empty(rig.Granted);
        Assert.Empty(await _store.GetServersAsync());
        Assert.Equal(DeskPermanentStep.Idle, rig.Host.Permanent!.Step);
    }

    [Fact]
    public async Task A_declined_question_for_administrator_rights_is_told_to_the_supporter_and_the_permit_does_not_become_a_device()
    {
        var permitSeen = "";
        var rig = await StartPermanentHostAsync(KeyOne, (grant, _) =>
        {
            // The installer is started and the person answers "Nein" at Windows' question: it ends without having traded the permit.
            permitSeen = grant.Permit;
            return Task.FromResult(new DeskPermanentResult(false, DeskPermanentResult.Cancelled, ElevatedMessage));
        });
        var viewer = await AcceptedViewerAsync(rig);

        await viewer.SendAsync(DeskOps.OfferPermanent);
        await PermanentStateAsync(viewer, DeskPermanentStates.Asked);
        await Until(() => rig.Asked.Count == 1);
        rig.Answer().SetResult(true);
        await PermanentStateAsync(viewer, DeskPermanentStates.Granted);

        var failed = await PermanentStateAsync(viewer, DeskPermanentStates.Failed);
        Assert.Equal("cancelled", failed.Text("reason"));
        Assert.Equal(DeskPermanentStep.Failed, rig.Host.Permanent!.Step);
        // Nothing was made on the server, and the permit, which was never traded, cannot be used by anybody without the PC's key.
        Assert.Empty(await _store.GetServersAsync());
        var other = await DeskPermitClient.RedeemAsync(_base, new PermitRequest(permitSeen, "KUNDE-PC", "windows", "0.20.0", "x", KeyTwo), null, CancellationToken.None);
        Assert.Equal("permit_invalid", other.Error);
        Assert.Empty(await _store.GetServersAsync());
    }

    private const string ElevatedMessage = "Die Rückfrage nach Administratorrechten wurde abgelehnt.";

    [Fact]
    public async Task The_installer_can_take_the_device_back_when_it_fails_after_the_trade()
    {
        var rig = await StartPermanentHostAsync(KeyOne, async (grant, token) =>
        {
            var traded = await DeskPermitClient.RedeemAsync(_base, new PermitRequest(grant.Permit, "KUNDE-PC", "windows", "0.20.0", "inst1", KeyOne), null, token);
            Assert.True(traded.Ok);
            // ... the service could not be installed after all: the setup undoes what the server made.
            var undone = await DeskPermitClient.UndoAsync(_base, new PermitUndoRequest(grant.Permit, traded.Response!.AgentToken), null, token);
            Assert.True(undone);
            return new DeskPermanentResult(false, DeskPermanentResult.InstallFailed, "service");
        });
        var viewer = await AcceptedViewerAsync(rig);

        await viewer.SendAsync(DeskOps.OfferPermanent);
        await PermanentStateAsync(viewer, DeskPermanentStates.Asked);
        await Until(() => rig.Asked.Count == 1);
        rig.Answer().SetResult(true);

        await PermanentStateAsync(viewer, DeskPermanentStates.Granted);
        await PermanentStateAsync(viewer, DeskPermanentStates.Registered);
        Assert.Equal("install_failed", (await PermanentStateAsync(viewer, DeskPermanentStates.Failed)).Text("reason"));
        Assert.Empty(await _store.GetServersAsync());
    }

    [Fact]
    public async Task A_server_with_the_setting_off_refuses_the_offer_before_the_person_is_asked()
    {

        var rig = await StartPermanentHostAsync(KeyOne);
        var viewer = await AcceptedViewerAsync(rig);
        _settings.Save(new ServerDesk.DeskSettings { QuickDeskUnattended = false });

        await viewer.SendAsync(DeskOps.OfferPermanent);

        var refused = await PermanentStateAsync(viewer, DeskPermanentStates.Refused);
        Assert.Equal(DeskPermanentRefusals.Off, refused.Text("reason"));
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task A_supporter_without_the_right_to_make_connections_is_refused_before_the_person_is_asked()
    {
        var rig = await StartPermanentHostAsync(KeyOne);
        await _store.UpdateUsersAsync(users => users.First(user => user.Id == _anna.Id).CanCreateServers = false);
        var viewer = await AcceptedViewerAsync(rig);

        await viewer.SendAsync(DeskOps.OfferPermanent);

        Assert.Equal(DeskPermanentRefusals.NotAllowed, (await PermanentStateAsync(viewer, DeskPermanentStates.Refused)).Text("reason"));
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task The_permit_does_not_count_after_the_session_ended()
    {
        string permit = "";
        var rig = await StartPermanentHostAsync(KeyOne, (grant, _) =>
        {
            // The installer waits: the supporter leaves meanwhile.
            permit = grant.Permit;
            return new TaskCompletionSource<DeskPermanentResult>().Task;
        });
        var viewer = await AcceptedViewerAsync(rig);
        await viewer.SendAsync(DeskOps.OfferPermanent);
        await PermanentStateAsync(viewer, DeskPermanentStates.Asked);
        await Until(() => rig.Asked.Count == 1);
        rig.Answer().SetResult(true);
        await PermanentStateAsync(viewer, DeskPermanentStates.Granted);
        await Until(() => permit.Length > 0);

        await viewer.Socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Until(() => rig.Host.Viewer is null);

        var late = await DeskPermitClient.RedeemAsync(_base, new PermitRequest(permit, "KUNDE-PC", "windows", "0.20.0", "inst1", KeyOne), null, CancellationToken.None);
        Assert.Equal("session_ended", late.Error);
        Assert.Equal(HttpStatusCode.Gone, late.Status);
        Assert.Empty(await _store.GetServersAsync());
    }
}
