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
    };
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
        new(user.Id, user.UserName, user.DisplayName ?? "", user.IsEnabled, user.IsAdmin || user.CanSeeAllDesk);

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
}
