using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;

namespace Matgate.Services;

// The business layer of the Desk-API v1 (docs/thixdesk-plan.md): what the endpoints in Web/EndpointMapping.Desk.cs ask for, so that they
// only carry requests in and answers out. Who is the viewer, what a host may do, who sees which host, which host a viewer reaches.
public sealed class DeskService(
    JsonDataStore store,
    AppDeviceStore devices,
    DeskRegistry registry,
    DeskSettingsStore settings,
    DeskQuickLimiter limiter,
    AgentClientPool agents)
{
    // The app that signs in for the Desk-API (client_id of /app/authorize).
    public const string App = "thixdesk";

    public enum QuickOutcome
    {
        Registered,
        TooManyRequests,
        Off,
        InviteRequired,
        InviteUnknown,
        Full,
    }

    public sealed record QuickResult(QuickOutcome Outcome, QuickResponse? Response);

    public enum ResolveProblem
    {
        None,
        NotFound,
        Forbidden,
        Unreachable,
    }

    public sealed record Resolution(DeskTarget? Target, ResolveProblem Problem, string? Message = null);

    public DeskInfo Info(string version)
    {
        var current = settings.Current;
        return new DeskInfo(
            DeskApi.Version,
            DeskApi.KindMatgate,
            current.DisplayName.Length > 0 ? current.DisplayName : "Matgate",
            version,
            current.QuickDesk != DeskApi.QuickOff,
            DeskApi.Features)
        {
            QuickDeskMode = current.QuickDesk,
        };
    }

    // POST /api/desk/quick: the throttle first (it counts every try, also the refused ones), then the server's setting and the invitation.
    public QuickResult RegisterQuick(QuickRequest request, string address)
    {
        if (!limiter.TryAcquire(address))
        {
            return new QuickResult(QuickOutcome.TooManyRequests, null);
        }

        var registration = registry.Register(request, settings.Current.QuickDesk, address);
        return registration.Problem switch
        {
            DeskRegistry.RegisterProblem.Off => new QuickResult(QuickOutcome.Off, null),
            DeskRegistry.RegisterProblem.InviteRequired => new QuickResult(QuickOutcome.InviteRequired, null),
            DeskRegistry.RegisterProblem.InviteUnknown => new QuickResult(QuickOutcome.InviteUnknown, null),
            DeskRegistry.RegisterProblem.Full => new QuickResult(QuickOutcome.Full, null),
            _ => new QuickResult(
                QuickOutcome.Registered,
                new QuickResponse(registration.Host!.DeskId, registration.Token!, (int)DeskRegistry.IdleLifetime.TotalSeconds)),
        };
    }

    // The host behind a quick token (the host's socket).
    public QuickHost? HostForToken(string? token) => registry.FindByToken(token);

    // The user and the device of a request's "Authorization: Bearer mgd_..." - nothing for no token, a wrong one, or a user who is gone or
    // switched off. The same sign-in the app API uses (AppDeviceStore).
    public async Task<(MatgateUser? User, AppDevice? Device)> ViewerAsync(string? authorization, string address, CancellationToken cancellationToken)
    {
        const string scheme = "Bearer ";
        if (authorization is null || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var device = devices.FindByToken(authorization[scheme.Length..].Trim());
        // Only a ThixDesk device: a ThixGate token is not for this (its sign-in question did not say so).
        if (device is null || device.App != App)
        {
            return (null, null);
        }

        var user = await store.FindUserByIdAsync(device.UserId, cancellationToken);
        if (user is null)
        {
            devices.RemoveUser(device.UserId);
            return (null, null);
        }

        if (!user.IsEnabled)
        {
            return (null, null);
        }

        devices.Touch(device, address, DateTimeOffset.UtcNow);
        return (user, device);
    }

    public async Task<IReadOnlyList<DeskSessionEntry>> SessionsAsync(MatgateUser user, CancellationToken cancellationToken)
    {
        var servers = await store.GetServersAsync(cancellationToken);
        return registry.SessionsFor(user, servers, agents);
    }

    // An invitation of this user, with the downloads that carry it (the server hands the host program out under them: QuickDeskFiles). No invitation (and nothing kept) when the address cannot go into a file name: not https, or too long (the address goes into the name; it is refused here, not when somebody loads it).
    public (InviteResponse? Invite, QuickDeskFiles.Problem Problem) CreateInvite(MatgateUser user, string? note, Uri publicAddress)
    {
        if (QuickDeskFiles.AddressProblem(publicAddress, new string('A', DeskApi.InviteLength)) is var problem and not QuickDeskFiles.Problem.None)
        {
            return (null, problem);
        }

        var invite = registry.CreateInvite(user.Id, note);
        return (new InviteResponse(
            invite.Code,
            invite.Note.Length > 0 ? invite.Note : null,
            invite.Expires,
            QuickDeskFiles.Systems.ToDictionary(system => system, system => $"/desk/quick/{invite.Code}/{system}")), QuickDeskFiles.Problem.None);
    }

    // The invitations of a user that still count, newest first (the page "QuickDesk erstellen").
    public IReadOnlyList<DeskInvite> InvitesOf(MatgateUser user) => registry.InvitesOf(user.Id);

    public bool IsInviteValid(string? code) => registry.IsInviteValid(code);

    // The setting of the server: whether QuickDesk may be used at all.
    public bool QuickDeskAllowed => settings.Current.QuickDesk != DeskApi.QuickOff;

    // The host a viewer asked for by its id. A QuickDesk host may be reached by anybody signed in who knows its id (the password is the host's to
    // check, and so is the question); a device only by who may connect to it, as in the browser.
    public async Task<Resolution> ResolveAsync(MatgateUser user, string? deskId, CancellationToken cancellationToken)
    {
        if (DeskApi.ParseId(deskId) is not { } id)
        {
            return new Resolution(null, ResolveProblem.NotFound);
        }

        if (registry.Find(id) is { IsConnected: true, Link: { } hostLink } host)
        {
            return new Resolution(new DeskTarget(host.DeskId, host.Name, "quick", hostLink, host.InviteOwnerId, WatchOnly: false), ResolveProblem.None);
        }

        if (registry.DeviceOf(id) is not { } serverId
            || await store.FindServerByIdAsync(serverId, cancellationToken) is not { Protocol: ServerProtocol.Agent, IsEnabled: true } server)
        {
            return new Resolution(null, ResolveProblem.NotFound);
        }

        var level = AccessResolver.Level(user, server);
        if (level < AccessLevel.ReadOnly)
        {
            // The same answer as for an id that does not exist: nobody learns which devices there are.
            return new Resolution(null, ResolveProblem.NotFound);
        }

        var watchOnly = level == AccessLevel.ReadOnly;
        if (!watchOnly && !AccessResolver.CanUseAgentTerminal(user, server))
        {
            return new Resolution(null, ResolveProblem.Forbidden);
        }

        try
        {
            var link = await agents.GetAsync(server, cancellationToken);
            return new Resolution(new DeskTarget(id, server.Name.Length > 0 ? server.Name : link.Hello.Name, "device", link, null, watchOnly), ResolveProblem.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            return new Resolution(null, ResolveProblem.Unreachable, exception.Message);
        }
    }
}
