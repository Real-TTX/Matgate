using Mat.Remote.Contracts.Desk;

namespace Mat.Desk.Server;

// The business layer of the Desk-API v1 (docs/thixdesk-plan.md): what the ways of DeskEndpoints ask for, so that they only carry requests in and answers out.
// Who is the viewer, what a host may do, who sees which host, which host a viewer reaches.
public sealed class DeskService(
    AppDeviceStore devices,
    DeskRegistry registry,
    DeskSettingsStore settings,
    DeskQuickLimiter limiter,
    IDeskDirectory directory,
    DeskServerOptions options)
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
            options.Kind,
            current.DisplayName.Length > 0 ? current.DisplayName : options.DefaultName,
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

    // The person of a request's "Authorization: Bearer mgd_..." and the device - nothing for no token, a wrong one, or a person who is gone or
    // switched off. The same sign-in the host program's app API uses (AppDeviceStore).
    // anyApp: a token of any app counts (signing out), not only ThixDesk's.
    public async Task<(DeskPerson? Person, AppDevice? Device)> ViewerAsync(string? authorization, string address, CancellationToken cancellationToken, bool anyApp = false)
    {
        const string scheme = "Bearer ";
        if (authorization is null || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var device = devices.FindByToken(authorization[scheme.Length..].Trim());
        // Only a ThixDesk device: a ThixGate token is not for this (its sign-in question did not say so).
        if (device is null || (!anyApp && device.App != App))
        {
            return (null, null);
        }

        var person = await directory.FindPersonAsync(device.UserId, cancellationToken);
        if (person is null)
        {
            devices.RemoveUser(device.UserId);
            return (null, null);
        }

        if (!person.IsEnabled)
        {
            return (null, null);
        }

        devices.Touch(device, address, DateTimeOffset.UtcNow);
        return (person, device);
    }

    // POST /app/api/token: the app trades its code for its token. Nothing when the code is wrong or the person is gone or switched off.
    public async Task<(DeskPerson Person, AppDeviceStore.IssuedToken Issued)?> SignInAsync(AppTokenRequest? request, string address, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var pending = devices.RedeemCode(request?.Code, request?.CodeVerifier, request?.RedirectUri, now);
        var person = pending is null ? null : await directory.FindPersonAsync(pending.UserId, cancellationToken);
        if (pending is null || person is not { IsEnabled: true })
        {
            return null;
        }

        return (person, devices.AddDevice(pending, address, now));
    }

    // POST /app/api/logout: the device of the token goes, its token with it.
    public async Task<(DeskPerson Person, AppDevice Device)?> SignOutAsync(string? authorization, string address, CancellationToken cancellationToken)
    {
        var (person, device) = await ViewerAsync(authorization, address, cancellationToken, anyApp: true);
        if (person is null || device is null)
        {
            return null;
        }

        devices.Remove(person.Id, device.Id);
        return (person, device);
    }

    public async Task<IReadOnlyList<DeskSessionEntry>> SessionsAsync(DeskPerson person, CancellationToken cancellationToken) =>
        registry.SessionsFor(person, await directory.OnlineDevicesAsync(person, cancellationToken));

    // An invitation of this person, with the downloads that carry it (the server hands the host program out under them: QuickDeskFiles). No invitation (and nothing kept) when the address cannot go into a file name: not https, or too long (the address goes into the name; it is refused here, not when somebody loads it).
    public (InviteResponse? Invite, QuickDeskFiles.Problem Problem) CreateInvite(Guid userId, string? note, Uri publicAddress)
    {
        if (QuickDeskFiles.AddressProblem(publicAddress, new string('A', DeskApi.InviteLength)) is var problem and not QuickDeskFiles.Problem.None)
        {
            return (null, problem);
        }

        var invite = registry.CreateInvite(userId, note);
        return (new InviteResponse(
            invite.Code,
            invite.Note.Length > 0 ? invite.Note : null,
            invite.Expires,
            QuickDeskFiles.Systems.ToDictionary(system => system, system => $"/desk/quick/{invite.Code}/{system}")), QuickDeskFiles.Problem.None);
    }

    // The invitations of a user that still count, newest first (the page "QuickDesk erstellen").
    public IReadOnlyList<DeskInvite> InvitesOf(Guid userId) => registry.InvitesOf(userId);

    public bool IsInviteValid(string? code) => registry.IsInviteValid(code);

    // The setting of the server: whether QuickDesk may be used at all.
    public bool QuickDeskAllowed => settings.Current.QuickDesk != DeskApi.QuickOff;

    // The host a viewer asked for by its id. A QuickDesk host may be reached by anybody signed in who knows its id (the password is the host's to
    // check, and so is the question); a device only by who may connect to it, as in the browser.
    public async Task<Resolution> ResolveAsync(DeskPerson person, string? deskId, CancellationToken cancellationToken)
    {
        if (DeskApi.ParseId(deskId) is not { } id)
        {
            return new Resolution(null, ResolveProblem.NotFound);
        }

        if (registry.Find(id) is { IsConnected: true, Link: { } hostLink } host)
        {
            return new Resolution(new DeskTarget(host.DeskId, host.Name, "quick", hostLink, host.InviteOwnerId, WatchOnly: false), ResolveProblem.None);
        }

        if (registry.DeviceOf(id) is not { } deviceKey)
        {
            return new Resolution(null, ResolveProblem.NotFound);
        }

        var access = await directory.OpenDeviceAsync(person, deviceKey, cancellationToken);
        return access.Problem switch
        {
            DeskDeviceProblem.None => new Resolution(new DeskTarget(id, access.Name, "device", access.Link!, null, access.WatchOnly), ResolveProblem.None),
            DeskDeviceProblem.Forbidden => new Resolution(null, ResolveProblem.Forbidden),
            DeskDeviceProblem.Unreachable => new Resolution(null, ResolveProblem.Unreachable, access.Message),
            _ => new Resolution(null, ResolveProblem.NotFound),
        };
    }
}
