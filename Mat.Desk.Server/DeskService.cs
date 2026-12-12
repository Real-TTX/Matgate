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
    IDeskAudit audit,
    DeskServerOptions options,
    DeskNodes? nodes = null)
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
        BadPcKey,

        // This PC's id is connected right now (409 id_in_use).
        IdInUse,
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
        var quickDesk = current.QuickDesk != DeskApi.QuickOff;
        List<string> features = [.. DeskApi.Features];
        if (directory.SupportsDevices)
        {
            features.Add(DeskApi.FeatureUnattended);
            if (current.QuickDeskUnattended && quickDesk)
            {
                features.Add(DeskApi.FeatureQuickDeskUnattended);
            }
        }

        // Step 13: anonymous viewers where the administrator allows them (they reach QuickDesk hosts only); relay while a node takes sessions.
        if (current.AnonymousConnections && quickDesk)
        {
            features.Add(DeskApi.FeatureAnonymous);
        }

        if (nodes is { AnyHealthy: true })
        {
            features.Add(DeskApi.FeatureRelay);
        }

        return new DeskInfo(
            DeskApi.Version,
            options.Kind,
            current.DisplayName.Length > 0 ? current.DisplayName : options.DefaultName,
            version,
            quickDesk,
            features)
        {
            QuickDeskMode = current.QuickDesk,
        };
    }

    // The settings, as the host program's settings page shows them (step 11).
    public DeskSettings Settings => settings.Current;

    // POST /api/desk/quick: the throttle first (it counts every try, also the refused ones), then the server's setting and the invitation.
    public QuickResult RegisterQuick(QuickRequest request, string address)
    {
        // Counted per sender as the registry counts it (an IPv4 address, an IPv6 /64): one prefix is one sender, however many addresses it has.
        if (!limiter.TryAcquire(DeskRegistry.AddressGroup(address)))
        {
            return new QuickResult(QuickOutcome.TooManyRequests, null);
        }

        var registration = registry.Register(request, settings.Current.QuickDesk, address, directory.IsDeviceOnline);
        return registration.Problem switch
        {
            DeskRegistry.RegisterProblem.Off => new QuickResult(QuickOutcome.Off, null),
            DeskRegistry.RegisterProblem.InviteRequired => new QuickResult(QuickOutcome.InviteRequired, null),
            DeskRegistry.RegisterProblem.InviteUnknown => new QuickResult(QuickOutcome.InviteUnknown, null),
            DeskRegistry.RegisterProblem.Full => new QuickResult(QuickOutcome.Full, null),
            DeskRegistry.RegisterProblem.BadPcKey => new QuickResult(QuickOutcome.BadPcKey, null),
            DeskRegistry.RegisterProblem.IdInUse => new QuickResult(QuickOutcome.IdInUse, null),
            _ => new QuickResult(
                QuickOutcome.Registered,
                new QuickResponse(registration.Host!.DeskId, registration.Token!, (int)DeskRegistry.IdleLifetime.TotalSeconds)
                {
                    PcId = registration.PcId,
                    KeptDays = registration.PcId ? (int)DeskApi.IdKeepTime.TotalDays : null,
                }),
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

    // ---- installed devices that an app sets up (step 9.3: "Unbeaufsichtigter Zugriff") and that a QuickDesk session makes (step 11 B: "Dauerhafter Zugriff")

    public bool SupportsDevices => directory.SupportsDevices;

    public enum DeviceOutcome
    {
        Done,
        NotSupported,
        BadRequest,
        UnknownGroup,
        UnknownDevice,
        TooMany,
        NotAllowed,
    }

    // How long the agent has to take the instruction to remove itself before its connection is let go.
    public static readonly TimeSpan UninstallGrace = TimeSpan.FromMilliseconds(300);

    // Key: the key of the connection the host program made (step 11: the permit's undo needs it).
    public sealed record DeviceResult(DeviceOutcome Outcome, DeviceResponse? Response = null, Guid Key = default);

    public async Task<IReadOnlyList<DeskGroupEntry>> GroupsAsync(DeskPerson person, CancellationToken cancellationToken) =>
        (await directory.GroupsOfAsync(person, cancellationToken)).Select(group => new DeskGroupEntry(group.Id, DeskSettings.CleanName(group.Name))).ToList();

    // Registers the device (or gives the person's own one a new token) for an app (ThixDesk: origin "thixdesk"). The rules are the library's, the same for every host program (step 11 A): the name
    // and the system are cleaned, the limit of the account (DeskSettings.MaxDevicesPerAccount) is passed on to the host program, the registration goes into the journal with the address it came from.
    public Task<DeviceResult> RegisterDeviceAsync(DeskPerson person, DeviceRequest? request, CancellationToken cancellationToken, string address = "")
        => MakeDeviceAsync(person, request, DeviceOrigins.ThixDesk, address, cancellationToken);

    // The one way a device is made, whoever asked (the person's app, or a permit that a QuickDesk session produced): its fixed id is made here, the assignment and the token by the host program. The
    // registration goes into the journal - a device that can be connected to without anybody at the machine is something an administrator wants to find again.
    internal async Task<DeviceResult> MakeDeviceAsync(DeskPerson person, DeviceRequest? request, string origin, string address, CancellationToken cancellationToken, Guid? replaceKeyOverride = null)
    {
        if (!directory.SupportsDevices)
        {
            return new DeviceResult(DeviceOutcome.NotSupported);
        }

        var name = DeskSettings.CleanName(request?.Name);
        if (request is null || name.Length == 0)
        {
            return new DeviceResult(DeviceOutcome.BadRequest);
        }

        Guid? replace = replaceKeyOverride;
        if (replace is null && !string.IsNullOrWhiteSpace(request.ReplaceDeskId))
        {
            if (DeskApi.ParseId(request.ReplaceDeskId) is not { } deskId || registry.DeviceOf(deskId) is not { } key)
            {
                return new DeviceResult(DeviceOutcome.UnknownDevice);
            }

            replace = key;
        }

        if (request.PcKey is not null && !PcKey.IsValid(request.PcKey))
        {
            return new DeviceResult(DeviceOutcome.BadRequest);
        }

        var os = new string((request.Os ?? "").Where(char.IsAsciiLetterOrDigit).Take(16).ToArray()).ToLowerInvariant();
        var installId = new string((request.InstallId ?? "").Where(char.IsAsciiLetterOrDigit).Take(64).ToArray()).ToLowerInvariant();
        var registration = await directory.RegisterDeviceAsync(
            person,
            new DeskDeviceRequest(name, os, request.GroupId, replace, installId, DeviceOrigins.Normalize(origin), DeskSettings.CleanName(person.ShownName), settings.Current.MaxDevicesPerAccount),
            cancellationToken);
        switch (registration.Outcome)
        {
            case DeskDeviceRegistrationOutcome.TooMany:
                return new DeviceResult(DeviceOutcome.TooMany);
            case DeskDeviceRegistrationOutcome.UnknownGroup:
                return new DeviceResult(DeviceOutcome.UnknownGroup);
            case DeskDeviceRegistrationOutcome.UnknownDevice:
                return new DeviceResult(DeviceOutcome.UnknownDevice);
            case DeskDeviceRegistrationOutcome.NotAllowed:
                return new DeviceResult(DeviceOutcome.NotAllowed);
        }

        var id = registry.DeviceId(registration.Key, request.PcKey);
        var now = DateTimeOffset.UtcNow;
        audit.Record(new DeskLogEntry
        {
            Kind = replace is null ? "Desk device registered" : "Desk device renewed",
            Started = now,
            Ended = now,
            UserId = person.Id,
            UserName = person.UserName,
            DeskId = id,
            HostName = registration.Name,
            HostKind = "device",
            Outcome = registration.GroupName is null ? "user" : "group",
            Address = address.Length > 0 ? address : null,
            Origin = DeviceOrigins.Normalize(origin) is { Length: > 0 } known ? known : null,
        });
        return new DeviceResult(
            DeviceOutcome.Done,
            new DeviceResponse(id, registration.Token, registration.Name, registration.GroupName is null ? DeviceAssignment.User : DeviceAssignment.Group, registration.GroupName),
            registration.Key);
    }

    // The person's own devices (online or not).
    public async Task<IReadOnlyList<DeviceEntry>> DevicesAsync(DeskPerson person, CancellationToken cancellationToken) =>
        ToEntries(await directory.OwnDevicesAsync(person, cancellationToken), all: false);

    // Every account's devices for an administrator (DeviceEntry.Owner says whose); null for a person who is no administrator.
    public async Task<IReadOnlyList<DeviceEntry>?> AllDevicesAsync(DeskPerson person, CancellationToken cancellationToken) =>
        person.IsAdmin ? ToEntries(await directory.AllDevicesAsync(person, cancellationToken), all: true) : null;

    private List<DeviceEntry> ToEntries(IReadOnlyList<DeskOwnDevice> devices, bool all) =>
        devices
            .Select(device => new DeviceEntry(
                registry.DeviceId(device.Key),
                device.Name,
                device.Os,
                device.Online,
                device.GroupName is null ? DeviceAssignment.User : DeviceAssignment.Group,
                device.GroupName,
                device.InstallId.Length == 0 ? null : device.InstallId)
            {
                Origin = device.Origin.Length == 0 ? null : device.Origin,
                Supporter = device.Supporter.Length == 0 ? null : device.Supporter,
                Owner = all && device.Owner.Length > 0 ? device.Owner : null,
                Created = device.Created,
                LastSeen = device.LastSeen,
            })
            .ToList();

    // Takes one of the person's own devices away - or, with all = true and an administrator, any device. False: it is not theirs (or not there) - the answer is the same. The agent of the device is
    // told to remove itself first when it is online (desk.uninstall: an agent that an app set up does; any other ignores it), then its token stops working.
    public async Task<bool> RemoveDeviceAsync(DeskPerson person, string? deskId, CancellationToken cancellationToken, string address = "", bool all = false)
    {
        if (!directory.SupportsDevices || registry.DeviceOf(DeskApi.ParseId(deskId)) is not { } key)
        {
            return false;
        }

        if (all && !person.IsAdmin)
        {
            return false;
        }

        var candidates = all ? await directory.AllDevicesAsync(person, cancellationToken) : await directory.OwnDevicesAsync(person, cancellationToken);
        var device = candidates.FirstOrDefault(candidate => candidate.Key == key);
        if (device is null)
        {
            return false;
        }

        return await TakeDeviceAwayAsync(person, key, device.Name, device.Origin, DeskApi.ParseId(deskId)!, address, all, cancellationToken);
    }

    internal async Task<bool> TakeDeviceAwayAsync(DeskPerson person, Guid key, string name, string origin, string deskId, string address, bool any, CancellationToken cancellationToken, bool tellAgent = true)
    {
        var instructed = false;
        if (tellAgent && directory.DeviceLink(key) is { IsOpen: true } link)
        {
            try
            {
                await link.SendEventAsync(DeskOps.Uninstall, new System.Text.Json.Nodes.JsonObject { ["reason"] = "removed" });
                instructed = true;
                // The host program lets go of the connection when it removes the device, and a connection that is cut off can lose what is on its way: the agent gets a moment to take it.
                await Task.Delay(UninstallGrace, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
            {
                // the agent is gone already: its token stops working all the same
            }
        }

        if (!(any ? await directory.RemoveAnyDeviceAsync(person, key, cancellationToken) : await directory.RemoveDeviceAsync(person, key, cancellationToken)))
        {
            return false;
        }

        registry.ForgetDevice(key);
        var now = DateTimeOffset.UtcNow;
        audit.Record(new DeskLogEntry
        {
            Kind = "Desk device removed",
            Started = now,
            Ended = now,
            UserId = person.Id,
            UserName = person.UserName,
            DeskId = deskId,
            HostName = name,
            HostKind = "device",
            Outcome = instructed ? "uninstall" : "none",
            Address = address.Length > 0 ? address : null,
            Origin = DeviceOrigins.Normalize(origin) is { Length: > 0 } known ? known : null,
        });
        return true;
    }

    // The invitations of a user that still count, newest first (the page "QuickDesk erstellen").
    public IReadOnlyList<DeskInvite> InvitesOf(Guid userId) => registry.InvitesOf(userId);

    public bool IsInviteValid(string? code) => registry.IsInviteValid(code);

    // The sessions that run or wait for the host's answer right now (the pages of the host program show them with their mode).
    // Step 13: with the anonymous ones and those on relay nodes (DeskActiveSession.Anonymous, Until, Node).
    public IReadOnlyList<DeskActiveSession> ActiveSessions() => registry.ActiveSessions();

    // Step 13: the relay nodes as their heartbeats tell them (empty for a server without nodes).
    public IReadOnlyList<DeskNodeState> Nodes() => nodes?.Nodes() ?? [];

    // Step 13: an administrator ends an anonymous session or one on a relay node ("Beenden"). False for any other.
    public bool CloseSession(string session) => nodes?.Close(session) ?? false;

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
            return new Resolution(new DeskTarget(host.DeskId, host.Name, "quick", hostLink, host.InviteOwnerId, WatchOnly: false, SupportsViewMode: host.SupportsViewMode), ResolveProblem.None);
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
