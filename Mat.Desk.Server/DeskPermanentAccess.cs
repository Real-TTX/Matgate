using System.Text.Json;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// "Dauerhafter Zugriff aus QuickDesk" (docs/thixdesk-plan.md, step 11 B): a supporter in a running, accepted QuickDesk session offers that the person's PC stays reachable without asking
// (an installed agent, as a device of the supporter's account); the person at the PC decides in a dialog of their own - nothing happens without their yes - and the server then issues a
// one-time permit, which the installer on the PC trades for the device (POST /api/desk/permit).
//
// The rules the server holds to - none of them is the viewer's to waive:
//   - the setting "Dauerhafter Zugriff aus QuickDesk" is on (DeskSettings.QuickDeskUnattended), the server takes devices, and the account may have one (host program's rights, the limit per account);
//   - the host is a QuickDesk host in an accepted session of this very viewer, whose program says it can do this (deskFeatures "permanent") and which registered with the key of its PC;
//   - one question at a time per host, 30 seconds of pause after a no, three offers in ten minutes;
//   - the permit is bound to the session (it must still run when the permit is traded), to the host's PC key and to the supporter's account; ten minutes; once.
// Everything goes into the journal with the address.
public sealed class DeskPermanentAccess(
    DeskPermits permits,
    DeskSettingsStore settings,
    IDeskDirectory directory,
    DeskRegistry registry,
    DeskService desk,
    IDeskAudit audit,
    DeskQuickLimiter limiter,
    DeskServerOptions options,
    ILogger<DeskPermanentAccess> logger)
{
    // How long the person at the PC has to answer (DeskServerOptions.PermanentAnswerTime).
    public TimeSpan AnswerTime => options.PermanentAnswerTime;

    public DeskPermits Permits => permits;

    // ---- the viewer's offer

    // desk.offerPermanent from the viewer of an accepted session. Tells the viewer what became of it (desk.permanent) and, when everything allows it, asks the host. toViewer posts a frame to the
    // viewer; isLive says whether the session still runs (viewer's socket and host's).
    public async Task OfferAsync(DeskViewer viewer, DeskTarget target, AgentLink link, string session, Func<bool> isLive, Action<AgentFrame> toViewer, CancellationToken cancellationToken)
    {
        void Tell(string state, string? reason = null, string? deskId = null) => toViewer(Frame(DeskOps.Permanent, new DeskPermanentState(session, state, reason, deskId)));

        void Refuse(string reason)
        {
            Tell(DeskPermanentStates.Refused, reason);
            // What a viewer can bring about as often as it likes (a question is open, the pause, the three offers) is not written down: the journal keeps the last lines only, and one supporter
            // must not be able to push the others out with it.
            if (reason is not (DeskPermanentRefusals.Pending or DeskPermanentRefusals.Pause or DeskPermanentRefusals.TooMany or DeskPermanentRefusals.NotAccepted))
            {
                Journal(viewer.UserId, viewer.UserName, target.DeskId, target.HostName, "Desk permanent access refused", reason, viewer.Address);
            }
        }

        var current = settings.Current;
        if (!directory.SupportsDevices)
        {
            Refuse(DeskPermanentRefusals.NotSupported);
            return;
        }

        if (!current.QuickDeskUnattended || current.QuickDesk == DeskApi.QuickOff)
        {
            Refuse(DeskPermanentRefusals.Off);
            return;
        }

        if (target.Kind != "quick" || registry.Find(target.DeskId) is not { } host || !ReferenceEquals(host.Link, link))
        {
            Refuse(DeskPermanentRefusals.NotAQuickDesk);
            return;
        }

        if (!link.Hello.DeskFeatures.Contains(DeskApi.HostFeaturePermanent))
        {
            Refuse(DeskPermanentRefusals.HostUnsupported);
            return;
        }

        if (host.BoundKeyHash is not { Length: > 0 } keyHash)
        {
            Refuse(DeskPermanentRefusals.NoPcKey);
            return;
        }

        var person = await directory.FindPersonAsync(viewer.UserId, cancellationToken);
        if (person is not { IsEnabled: true } || !await directory.MayRegisterDeviceAsync(person, cancellationToken))
        {
            Refuse(DeskPermanentRefusals.NotAllowed);
            return;
        }

        // The limit of the account is told now, not after the person at the PC said yes - unless this PC already is one of the account's devices (then a yes renews it and counts for nothing).
        var own = await directory.OwnDevicesAsync(person, cancellationToken);
        if (own.Count >= current.MaxDevicesPerAccount && !own.Any(device => registry.DeviceId(device.Key) == target.DeskId))
        {
            Refuse(DeskPermanentRefusals.Limit);
            return;
        }

        var serverName = current.DisplayName is { Length: > 0 } name ? name : options.DefaultName;
        var (problem, offer) = permits.Begin(session, target.DeskId, target.HostName, keyHash, person.Id, person.UserName, DeskSettings.CleanName(person.ShownName), serverName, viewer.Address, isLive, state => toViewer(Frame(DeskOps.Permanent, state)));
        if (offer is null)
        {
            Refuse(problem switch
            {
                DeskPermits.BeginProblem.Pending => DeskPermanentRefusals.Pending,
                DeskPermits.BeginProblem.Pause => DeskPermanentRefusals.Pause,
                _ => DeskPermanentRefusals.TooMany,
            });
            return;
        }

        try
        {
            await link.SendEventAsync(DeskOps.OfferPermanent, ToData(new DeskPermanentOffer(session, offer.Id, offer.Supporter, serverName)));
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            permits.Close(offer, DeskPermits.OfferState.Cancelled);
            Tell(DeskPermanentStates.Failed, "session_ended");
            return;
        }

        Tell(DeskPermanentStates.Asked);
        Journal(person.Id, person.UserName, target.DeskId, target.HostName, "Desk permanent access offered", "asked", viewer.Address);
        offer.Timer = new CancellationTokenSource();
        _ = TimeoutAsync(offer, link, offer.Timer.Token);
    }

    // Nobody answered: the question closes on the PC, the supporter is told.
    private async Task TimeoutAsync(DeskPermits.PermanentOffer offer, AgentLink link, CancellationToken cancel)
    {
        try
        {
            await Task.Delay(AnswerTime, cancel);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!permits.Close(offer, DeskPermits.OfferState.TimedOut))
        {
            return;
        }

        offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Timeout));
        await TellHostAsync(link, DeskOps.PermanentCancel, new DeskPermanentCancel(offer.Session, offer.Id));
        Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access timeout", "timeout", offer.Address);
    }

    // The viewer left: a question that is open closes on the PC (the host closes it on desk.bye as well). A permit that is out stays valid for the installer only while the session lives (Redeem checks).
    public async Task ViewerLeftAsync(string session, AgentLink link)
    {
        if (permits.PendingOf(session) is { } offer && permits.Close(offer, DeskPermits.OfferState.Cancelled))
        {
            await TellHostAsync(link, DeskOps.PermanentCancel, new DeskPermanentCancel(session, offer.Id));
            Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access cancelled", "none", offer.Address);
        }
    }

    // ---- what the host says (frames of the session that the relay hands over)

    public async Task OnHostFrameAsync(string session, AgentFrame frame, AgentLink link)
    {
        switch (frame.Op)
        {
            case DeskOps.PermanentReply:
                if (permits.FindAsked(session, frame.Text("offer")) is { } asked)
                {
                    await AnswerAsync(asked, frame.Bool("allow"), link);
                }

                break;
            case DeskOps.PermitResult:
                if (permits.FindInstalling(session, frame.Text("offer")) is { } installing)
                {
                    Finished(installing, frame.Bool("ok"), frame.Text("reason"));
                }

                break;
        }
    }

    private async Task AnswerAsync(DeskPermits.PermanentOffer offer, bool allow, AgentLink link)
    {
        if (!allow)
        {
            if (permits.Close(offer, DeskPermits.OfferState.Declined))
            {
                offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Declined));
                Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access declined", "declined", offer.Address);
            }

            return;
        }

        // A yes after the session is over, or after the administrator switched it off meanwhile, is no permit.
        if (!offer.IsLive() || !settings.Current.QuickDeskUnattended)
        {
            permits.Close(offer, DeskPermits.OfferState.Cancelled);
            offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Failed, offer.IsLive() ? "off" : "session_ended"));
            await TellHostAsync(link, DeskOps.PermanentCancel, new DeskPermanentCancel(offer.Session, offer.Id));
            return;
        }

        if (permits.Allow(offer) is not { } permit)
        {
            return;
        }

        try
        {
            await link.SendEventAsync(DeskOps.Permit, ToData(new DeskPermit(offer.Session, offer.Id, permit, (int)DeskApi.PermitLifetime.TotalSeconds, offer.Supporter, offer.ServerName)));
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            permits.Fail(offer);
            offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Failed, "session_ended"));
            return;
        }

        offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Granted));
        Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access granted", "granted", offer.Address);
    }

    // The host reports how the installation ended on the PC.
    private void Finished(DeskPermits.PermanentOffer offer, bool ok, string? reason)
    {
        if (ok)
        {
            offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Done, null, offer.DeviceDeskId));
            return;
        }

        permits.Fail(offer);
        var shown = reason is "cancelled" or "install_failed" ? reason : "install_failed";
        offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Failed, shown));
        Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", shown, offer.Address);
    }

    // ---- the installer's side

    public enum RedeemOutcome
    {
        Done,
        BadRequest,
        Invalid,
        SessionEnded,
        Off,
        NotAllowed,
        TooManyDevices,
        NotSupported,
        TooManyRequests,
    }

    public sealed record RedeemResult(RedeemOutcome Outcome, PermitResponse? Response = null);

    // POST /api/desk/permit: the one-time permit for the device. The permit is used up when it is accepted; whatever goes wrong after that needs a new yes.
    public async Task<RedeemResult> RedeemAsync(PermitRequest? request, string address, CancellationToken cancellationToken)
    {
        if (!limiter.TryAcquire(DeskRegistry.AddressGroup(address)))
        {
            return new RedeemResult(RedeemOutcome.TooManyRequests);
        }

        if (request is null || !PcKey.IsValid(request.PcKey) || DeskSettings.CleanName(request.Name).Length == 0)
        {
            return new RedeemResult(RedeemOutcome.BadRequest);
        }

        var (problem, offer) = permits.Redeem(request.Permit, PcKey.Hash(request.PcKey!));
        if (offer is null)
        {
            // The same answer for every reason, and a little late: nobody should be able to try permits quickly.
            await Task.Delay(300, cancellationToken);
            return new RedeemResult(RedeemOutcome.Invalid);
        }

        // The supporter hears the reason, and the offer is closed: the host's report of the failed installation that follows must not tell (and journal) it a second time.
        void Failed(string reason)
        {
            permits.Refuse(offer);
            offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Failed, reason));
        }

        if (problem == DeskPermits.RedeemProblem.SessionEnded)
        {
            Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", "session_ended", address);
            return new RedeemResult(RedeemOutcome.SessionEnded);
        }

        if (!directory.SupportsDevices)
        {
            return new RedeemResult(RedeemOutcome.NotSupported);
        }

        if (!settings.Current.QuickDeskUnattended)
        {
            Failed("off");
            Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", "off", address);
            return new RedeemResult(RedeemOutcome.Off);
        }

        var person = await directory.FindPersonAsync(offer.UserId, cancellationToken);
        if (person is not { IsEnabled: true } || !await directory.MayRegisterDeviceAsync(person, cancellationToken))
        {
            Failed("not_allowed");
            Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", "not_allowed", address);
            return new RedeemResult(RedeemOutcome.NotAllowed);
        }

        // This PC set up before (the same machine, or the same fixed id) is renewed, not made twice.
        var installId = new string((request.InstallId ?? "").Where(char.IsAsciiLetterOrDigit).Take(64).ToArray()).ToLowerInvariant();
        var os = new string((request.Os ?? "").Where(char.IsAsciiLetterOrDigit).Take(16).ToArray()).ToLowerInvariant();
        var before = (await directory.OwnDevicesAsync(person, cancellationToken))
            .FirstOrDefault(device => (installId.Length > 0 && device.InstallId == installId) || registry.DeviceId(device.Key) == offer.DeskId);
        var result = await desk.MakeDeviceAsync(
            person,
            new DeviceRequest(request.Name, os, request.Version, null, null, installId.Length > 0 ? installId : null, request.PcKey),
            DeviceOrigins.QuickDesk,
            address,
            cancellationToken,
            replaceKeyOverride: before?.Key);
        switch (result.Outcome)
        {
            case DeskService.DeviceOutcome.Done:
                var response = result.Response!;
                permits.Registered(offer, result.Key, response.AgentToken, response.DeskId);
                offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Registered, null, response.DeskId));
                Journal(person.Id, person.UserName, response.DeskId, response.Name, "Desk permanent access installed", "installed", address, DeviceOrigins.QuickDesk);
                logger.LogInformation("Desk permanent access: device {DeskId} ({Name}) made for {User} from a QuickDesk session, installer at {Address}.", response.DeskId, response.Name, person.UserName, address);
                return new RedeemResult(RedeemOutcome.Done, new PermitResponse(response.DeskId, response.AgentToken, response.Name, offer.Supporter, offer.ServerName));
            case DeskService.DeviceOutcome.TooMany:
                Failed("limit");
                Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", "limit", address);
                return new RedeemResult(RedeemOutcome.TooManyDevices);
            case DeskService.DeviceOutcome.NotAllowed:
                Failed("not_allowed");
                Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", "not_allowed", address);
                return new RedeemResult(RedeemOutcome.NotAllowed);
            case DeskService.DeviceOutcome.NotSupported:
                return new RedeemResult(RedeemOutcome.NotSupported);
            default:
                Failed("install_failed");
                Journal(offer.UserId, offer.UserName, offer.DeskId, offer.HostName, "Desk permanent access failed", "install_failed", address);
                return new RedeemResult(RedeemOutcome.BadRequest);
        }
    }

    // POST /api/desk/permit/undo: the installer failed after the permit was traded; the device it got is taken away again, with nothing sent to an agent (there is none).
    public async Task<bool> UndoAsync(PermitUndoRequest? request, string address, CancellationToken cancellationToken)
    {
        if (!limiter.TryAcquire(DeskRegistry.AddressGroup(address)))
        {
            return false;
        }

        if (permits.TakeUndo(request?.Permit, request?.AgentToken) is not { DeviceKey: { } key } offer)
        {
            return false;
        }

        var person = await directory.FindPersonAsync(offer.UserId, cancellationToken);
        if (person is null)
        {
            return false;
        }

        var removed = await desk.TakeDeviceAwayAsync(person, key, offer.HostName, DeviceOrigins.QuickDesk, offer.DeviceDeskId ?? offer.DeskId, address, any: false, cancellationToken, tellAgent: false);
        // The supporter hears it only when the device is really gone.
        offer.Notify(new DeskPermanentState(offer.Session, DeskPermanentStates.Failed, "install_failed"));
        return removed;
    }

    // ---- helpers

    private void Journal(Guid userId, string userName, string deskId, string hostName, string kind, string outcome, string? address, string? origin = null)
    {
        var now = DateTimeOffset.UtcNow;
        audit.Record(new DeskLogEntry
        {
            Kind = kind,
            Started = now,
            Ended = now,
            UserId = userId,
            UserName = userName,
            DeskId = deskId,
            HostName = hostName,
            HostKind = "quick",
            Outcome = outcome,
            Address = string.IsNullOrEmpty(address) ? null : address,
            Origin = origin,
        });
    }

    private static async Task TellHostAsync<T>(AgentLink link, string op, T message)
    {
        try
        {
            if (link.IsOpen)
            {
                await link.SendEventAsync(op, ToData(message));
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
        }
    }

    private static JsonObject ToData<T>(T message) => JsonSerializer.SerializeToNode(message, DeskApi.Json)!.AsObject();

    private static AgentFrame Frame<T>(string op, T message) => new() { Kind = "evt", Op = op, Data = ToData(message) };
}
