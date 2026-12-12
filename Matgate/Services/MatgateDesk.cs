using Mat.Desk.Server;
using Matgate.Agent;
using Matgate.Models;

namespace Matgate.Services;

// The apps that may ask Matgate for a sign-in (/app/authorize, client_id): ThixGate (the remote manager) and ThixDesk (remote maintenance, the Desk-API v1).
// The tokens themselves are the library's (AppDeviceStore); which apps are allowed is Matgate's choice.
public static class AppClients
{
    public static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["thixgate"] = "ThixGate",
        ["thixdesk"] = "ThixDesk",
        ["matgate-ios"] = "MatGate",
    };

    // The apps that sign in with a code instead of a redirect (/app/api/device/*): MatGate on iPhone and iPad, which cannot listen on 127.0.0.1.
    public static readonly IReadOnlySet<string> DeviceSignIn = new HashSet<string>(StringComparer.Ordinal) { "matgate-ios" };

    // Whether a device of this app may open the relay (a TCP connection to the host, the app logging in itself). MatGate may not: it uses the
    // session on Matgate only, so the passwords stay on Matgate - the least it needs.
    public static bool MayRelay(string app) => !DeviceSignIn.Contains(app);
}

// Matgate's part of the desk side (the library Mat.Desk.Server): its data folder for what is kept (DeskJsonStore) and its users, rights and agent
// connections for who may see and use what (MatgateDeskDirectory). Program.cs calls AddMatgateDesk; so does a test that wants the desk side of Matgate.
public static class MatgateDesk
{
    public static IServiceCollection AddMatgateDesk(this IServiceCollection services)
    {
        services.AddSingleton<DeskJsonStore>();
        services.AddSingleton<IDeskStore>(provider => provider.GetRequiredService<DeskJsonStore>());
        services.AddSingleton<IDeskAudit>(provider => provider.GetRequiredService<DeskJsonStore>());
        services.AddSingleton<IDeskDirectory, MatgateDeskDirectory>();
        // Step 13: the key the tickets of anonymous sessions are signed with, kept in the data folder (desk-ticket.key, made the first time it is needed).
        services.AddSingleton(provider => new DeskTickets(
            provider.GetRequiredService<DeskServerOptions>(),
            Path.Combine(provider.GetRequiredService<JsonDataStore>().DataDirectory, "desk-ticket.key")));
        return services.AddDeskServer(options =>
        {
            options.Kind = Mat.Remote.Contracts.Desk.DeskApi.KindMatgate;
            options.DefaultName = "Matgate";
            options.Version = Web.HtmlViews.ApplicationVersion;
            // Where QuickDesk comes from and is kept: Matgate's settings as they always were (the release of this repository unless MATGATE_QUICKDESK_URL says another feed,
            // the files in the data folder so that a restart of the container keeps them).
            if (Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_URL") is { Length: > 0 } feed)
            {
                options.QuickDeskFeed = feed;
            }

            if (int.TryParse(Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_CACHE_SECONDS"), out var cacheSeconds))
            {
                options.QuickDeskCacheSeconds = cacheSeconds;
            }

            options.QuickDeskCacheFolder = Path.Combine(
                Environment.GetEnvironmentVariable("MATGATE_DATA_DIR") is { Length: > 0 } data ? data : Path.GetTempPath(), "quickdesk");
            // Step 13: the relay nodes that may report here, each with its key (MATGATE_DESK_NODE_KEYS, comma-separated "name=key" pairs, e.g. "server1=secret1,server2=secret2" - a
            // key speaks for its node only; none: no nodes, every session runs on Matgate itself).
            options.NodeKeys = (Environment.GetEnvironmentVariable("MATGATE_DESK_NODE_KEYS") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            options.QuickDeskNeedsHttpsMessage = "QuickDesk needs the https address of this server (MAT_PUBLIC_URL).";
            // MAT_PUBLIC_URL where it is set (behind a proxy, in MatOS), else the address of the request: the address goes into the name of the QuickDesk file, so
            // it has to be the one the other computer can use.
            options.PublicAddress = context =>
            {
                var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
                if (configuration[MatPlatform.MatPlatformSettings.PublicUrlVariable] is { Length: > 0 } configured
                    && Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var address))
                {
                    return address;
                }

                return new Uri($"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}");
            };
            // An installed agent with Matgate's address: its token is the one of its connection (the same as /api/agent/attach).
            options.AttachAgent = context => Web.EndpointMapping.AgentAttachAsync(
                context,
                context.RequestServices.GetRequiredService<JsonDataStore>(),
                context.RequestServices.GetRequiredService<AgentClientPool>(),
                context.RequestServices.GetRequiredService<ILoggerFactory>());
        });
    }
}

// The people and the installed devices of Matgate for the desk side: users by id, the agents that connected themselves and the rights on them
// (AccessResolver - the same as in the browser).
public sealed class MatgateDeskDirectory(JsonDataStore store, AgentClientPool agents) : IDeskDirectory
{
    public static DeskPerson PersonOf(MatgateUser user) =>
        new(user.Id, user.UserName, user.DisplayName ?? "", user.IsEnabled, user.IsAdmin || user.CanSeeAllDesk, user.IsAdmin);

    public async Task<DeskPerson?> FindPersonAsync(Guid userId, CancellationToken cancellationToken) =>
        await store.FindUserByIdAsync(userId, cancellationToken) is { } user ? PersonOf(user) : null;

    // The agents that connected themselves (an agent with Matgate's address) and that this user may connect to.
    public async Task<IReadOnlyList<DeskDeviceOffer>> OnlineDevicesAsync(DeskPerson person, CancellationToken cancellationToken)
    {
        if (await store.FindUserByIdAsync(person.Id, cancellationToken) is not { } user)
        {
            return [];
        }

        var offers = new List<DeskDeviceOffer>();
        foreach (var server in (await store.GetServersAsync(cancellationToken)).Where(server => server.Protocol == ServerProtocol.Agent && server.IsEnabled))
        {
            if (AccessResolver.Level(user, server) < AccessLevel.Connect || agents.AttachedLink(server.Id) is not { } link)
            {
                continue;
            }

            offers.Add(new DeskDeviceOffer(server.Id, server.Name.Length > 0 ? server.Name : link.Hello.Name, link));
        }

        return offers;
    }

    // A device by the key of its connection: reached by who may connect to it, as in the browser (only "view" = watching only).
    public async Task<DeskDeviceAccess> OpenDeviceAsync(DeskPerson person, Guid deviceKey, CancellationToken cancellationToken)
    {
        if (await store.FindUserByIdAsync(person.Id, cancellationToken) is not { } user
            || await store.FindServerByIdAsync(deviceKey, cancellationToken) is not { Protocol: ServerProtocol.Agent, IsEnabled: true } server)
        {
            return new DeskDeviceAccess(DeskDeviceProblem.NotFound);
        }

        var level = AccessResolver.Level(user, server);
        if (level < AccessLevel.ReadOnly)
        {
            // The same answer as for an id that does not exist: nobody learns which devices there are.
            return new DeskDeviceAccess(DeskDeviceProblem.NotFound);
        }

        var watchOnly = level == AccessLevel.ReadOnly;
        if (!watchOnly && !AccessResolver.CanUseAgentTerminal(user, server))
        {
            return new DeskDeviceAccess(DeskDeviceProblem.Forbidden);
        }

        try
        {
            var link = await agents.GetAsync(server, cancellationToken);
            return new DeskDeviceAccess(DeskDeviceProblem.None, server.Name.Length > 0 ? server.Name : link.Hello.Name, link, watchOnly);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            return new DeskDeviceAccess(DeskDeviceProblem.Unreachable, Message: exception.Message);
        }
    }

    // ---- devices an app registers ("Unbeaufsichtigter Zugriff", docs/thixdesk-plan.md step 9.3) ----
    // The device is an agent connection of Matgate: its password is the agent's token (the one /api/agent/attach checks), it has no address (the agent connects to
    // Matgate itself, so no port is open on the machine) and it belongs to the person who registered it - only they and the administrators may use it - or it is shared with
    // one of their groups (Connect: the members may use the machine, nothing about the connection itself). Nobody gets at it through a right that was not given for this
    // very device: AccessResolver leaves out the server managers and the entries on folders and on "all connections" for such a connection (it is a machine that can be
    // used without anybody sitting at it, and the person chose who that is). The person needs the same rights as for making the connection in the browser: a device of
    // their own with "create connections", one for a group with "manage connections" (administrators have both).

    public bool SupportsDevices => true;

    // The right to have a device made for oneself: the same as for a connection of one's own in the browser (administrators have it).
    public async Task<bool> MayRegisterDeviceAsync(DeskPerson person, CancellationToken cancellationToken) =>
        await store.FindUserByIdAsync(person.Id, cancellationToken) is { } user && (user.IsAdmin || user.CanCreateServers);

    // The agent of a device while it is connected: the library tells it to remove itself before the device is taken away (step 11).
    public AgentLink? DeviceLink(Guid deviceKey) => agents.AttachedLink(deviceKey);

    // Whether the agent of a device is connected (the PC's QuickDesk host with the same id is then turned away: 409 id_in_use).
    public bool IsDeviceOnline(Guid deviceKey) => agents.IsAttached(deviceKey);

    public async Task<IReadOnlyList<DeskGroup>> GroupsOfAsync(DeskPerson person, CancellationToken cancellationToken) =>
        (await store.GetGroupsAsync(cancellationToken))
            .Where(group => group.MemberIds.Contains(person.Id))
            .OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new DeskGroup(group.Id, group.Name))
            .ToList();

    public async Task<DeskDeviceRegistration> RegisterDeviceAsync(DeskPerson person, DeskDeviceRequest request, CancellationToken cancellationToken)
    {
        if (await store.FindUserByIdAsync(person.Id, cancellationToken) is not { } user)
        {
            return new DeskDeviceRegistration(DeskDeviceRegistrationOutcome.NotAllowed);
        }

        // As in the browser (the form of a connection): a connection of one's own needs "create connections", a shared one "manage connections".
        if (!(request.GroupId is null ? user.IsAdmin || user.CanCreateServers : user.IsAdmin || user.CanManageServers))
        {
            return new DeskDeviceRegistration(DeskDeviceRegistrationOutcome.NotAllowed);
        }

        UserGroup? group = null;
        if (request.GroupId is { } groupId)
        {
            group = (await store.GetGroupsAsync(cancellationToken)).FirstOrDefault(candidate => candidate.Id == groupId && candidate.MemberIds.Contains(person.Id));
            if (group is null)
            {
                return new DeskDeviceRegistration(DeskDeviceRegistrationOutcome.UnknownGroup);
            }
        }

        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var outcome = DeskDeviceRegistrationOutcome.Registered;
        Guid key = default;
        await store.UpdateServersAsync(servers =>
        {
            var mine = servers.Where(server => server.Protocol == ServerProtocol.Agent && server.DeskRegisteredById == person.Id).ToList();
            if (request.ReplaceKey is { } replace)
            {
                var existing = mine.FirstOrDefault(server => server.Id == replace);
                if (existing is null)
                {
                    outcome = DeskDeviceRegistrationOutcome.UnknownDevice;
                    return;
                }

                // The new choice counts: a device that was shared and is now "only mine" (or the other way round) is as chosen, not as it was.
                existing.Password = token;
                existing.Name = request.Name;
                existing.DeskRegisteredOs = request.Os;
                existing.DeskInstallId = request.InstallId;
                existing.DeskOrigin = request.Origin;
                existing.DeskSupporter = request.Supporter;
                existing.OwnerUserId = group is null ? person.Id : null;
                existing.Notes = NoteOf(person, group, request.Origin);
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                key = existing.Id;
                return;
            }

            if (mine.Count >= Math.Max(1, request.Limit))
            {
                outcome = DeskDeviceRegistrationOutcome.TooMany;
                return;
            }

            var device = new ServerEndpoint
            {
                Name = request.Name,
                Protocol = ServerProtocol.Agent,
                Host = "",
                Port = 7488,
                Password = token,
                IgnoreCertificate = true,
                IsEnabled = true,
                OwnerUserId = group is null ? person.Id : null,
                DeskRegisteredById = person.Id,
                DeskRegisteredOs = request.Os,
                DeskInstallId = request.InstallId,
                DeskOrigin = request.Origin,
                DeskSupporter = request.Supporter,
                Notes = NoteOf(person, group, request.Origin),
            };
            servers.Add(device);
            key = device.Id;
        }, cancellationToken);
        if (outcome != DeskDeviceRegistrationOutcome.Registered)
        {
            return new DeskDeviceRegistration(outcome);
        }

        if (request.ReplaceKey is not null)
        {
            // The old token no longer counts: whoever holds the connection that came with it is let go, the agent with the new token attaches itself.
            agents.DetachAll(key);
        }

        // A group's device: the members may use it (Connect), through an entry like any other; the entries of a group it was shared with before (and is not any more) go.
        await store.UpdateGrantsAsync(grants =>
        {
            grants.RemoveAll(grant => grant.TargetKind == AccessTargetKind.Server && grant.TargetId == key && grant.PrincipalKind == AccessPrincipalKind.Group && grant.PrincipalId != group?.Id);
            if (group is not null && !grants.Any(grant => grant.TargetKind == AccessTargetKind.Server && grant.TargetId == key && grant.PrincipalKind == AccessPrincipalKind.Group && grant.PrincipalId == group.Id))
            {
                grants.Add(new AccessGrant
                {
                    TargetKind = AccessTargetKind.Server,
                    TargetId = key,
                    PrincipalKind = AccessPrincipalKind.Group,
                    PrincipalId = group.Id,
                    Level = AccessLevel.Connect,
                });
            }
        }, cancellationToken);

        return new DeskDeviceRegistration(DeskDeviceRegistrationOutcome.Registered, key, token, request.Name, group?.Name);
    }

    public async Task<IReadOnlyList<DeskOwnDevice>> OwnDevicesAsync(DeskPerson person, CancellationToken cancellationToken)
    {
        var servers = (await store.GetServersAsync(cancellationToken)).Where(server => server.Protocol == ServerProtocol.Agent && server.DeskRegisteredById == person.Id).ToList();
        var devices = new List<DeskOwnDevice>();
        foreach (var server in servers)
        {
            devices.Add(Describe(server, await GroupNameOfAsync(server.Id, cancellationToken), ""));
        }

        return devices;
    }

    // Every device of every account (an administrator's overview).
    public async Task<IReadOnlyList<DeskOwnDevice>> AllDevicesAsync(DeskPerson administrator, CancellationToken cancellationToken)
    {
        if (!administrator.IsAdmin)
        {
            return [];
        }

        var servers = (await store.GetServersAsync(cancellationToken)).Where(server => server.Protocol == ServerProtocol.Agent && server.DeskRegisteredById is not null).ToList();
        var names = new Dictionary<Guid, string>();
        var devices = new List<DeskOwnDevice>();
        foreach (var server in servers)
        {
            var owner = server.DeskRegisteredById!.Value;
            if (!names.TryGetValue(owner, out var ownerName))
            {
                ownerName = (await store.FindUserByIdAsync(owner, cancellationToken))?.UserName ?? "?";
                names[owner] = ownerName;
            }

            devices.Add(Describe(server, await GroupNameOfAsync(server.Id, cancellationToken), ownerName));
        }

        return devices;
    }

    private DeskOwnDevice Describe(ServerEndpoint server, string? groupName, string owner) =>
        new(server.Id, server.Name, server.DeskRegisteredOs, agents.IsAttached(server.Id), groupName, server.DeskInstallId)
        {
            Origin = server.DeskOrigin,
            Supporter = server.DeskSupporter,
            Owner = owner,
            Created = server.CreatedAt,
            LastSeen = agents.IsAttached(server.Id) ? DateTimeOffset.UtcNow : server.DeskLastSeen,
        };

    // An administrator takes any device away: the same as the owner does (the connection and the rights on it go, the agent is let go).
    public async Task<bool> RemoveAnyDeviceAsync(DeskPerson administrator, Guid deviceKey, CancellationToken cancellationToken)
    {
        if (!administrator.IsAdmin)
        {
            return false;
        }

        var removed = false;
        await store.UpdateServersAsync(servers => removed = servers.RemoveAll(server => server.Id == deviceKey && server.Protocol == ServerProtocol.Agent && server.DeskRegisteredById is not null) > 0, cancellationToken);
        if (!removed)
        {
            return false;
        }

        await store.UpdateGrantsAsync(grants => grants.RemoveAll(grant => grant.TargetKind == AccessTargetKind.Server && grant.TargetId == deviceKey), cancellationToken);
        agents.DetachAll(deviceKey);
        return true;
    }

    public async Task<bool> RemoveDeviceAsync(DeskPerson person, Guid deviceKey, CancellationToken cancellationToken)
    {
        var removed = false;
        await store.UpdateServersAsync(servers => removed = servers.RemoveAll(server => server.Id == deviceKey && server.Protocol == ServerProtocol.Agent && server.DeskRegisteredById == person.Id) > 0, cancellationToken);
        if (!removed)
        {
            return false;
        }

        await store.UpdateGrantsAsync(grants => grants.RemoveAll(grant => grant.TargetKind == AccessTargetKind.Server && grant.TargetId == deviceKey), cancellationToken);
        agents.DetachAll(deviceKey);
        return true;
    }

    private static string NoteOf(DeskPerson person, UserGroup? group, string origin) =>
        (origin == Mat.Remote.Contracts.Desk.DeviceOrigins.QuickDesk ? "Set up from a QuickDesk session (Dauerhafter Zugriff) for " : "Set up by ThixDesk (Unbeaufsichtigter Zugriff) for ")
        + (group is null ? person.UserName : "the group " + group.Name) + ".";

    // The group a device was shared with (a device of one person alone has none).
    private async Task<string?> GroupNameOfAsync(Guid deviceKey, CancellationToken cancellationToken)
    {
        var principal = (await store.GetGrantsAsync(cancellationToken))
            .FirstOrDefault(grant => grant.TargetKind == AccessTargetKind.Server && grant.TargetId == deviceKey && grant.PrincipalKind == AccessPrincipalKind.Group)?.PrincipalId;
        return principal is null ? null : (await store.GetGroupsAsync(cancellationToken)).FirstOrDefault(group => group.Id == principal)?.Name;
    }
}
