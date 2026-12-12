using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// The Desk-API v1 (docs/thixdesk-plan.md) as a host program puts it into its web application - Matgate and MatDesk both:
//
//   services.AddDeskServer(options => ...)     the services (needs an IDeskStore, an IDeskAudit and an IDeskDirectory)
//   app.MapDeskApi()                            the ways below (needs app.UseWebSockets())
//
// How ThixDesk, QuickDesk and a browser find a desk server, how a host gets an id and connects, how a supporter sees the waiting hosts and reaches
// one. These only carry requests in and answers out - who may see what, the ids, the invitations and the handshake are in DeskService, DeskRegistry
// and DeskRelay. What is the host program's own (the pages, the settings form, the sign-in of the apps) is not here.
//
//   GET  /app/api/desk/info              anonymous    what this server is
//   POST /api/desk/quick                 anonymous    a host asks for an id (ten a minute for an address; a setting of the server). With a PcKey it gets its PC's fixed id (400 bad_pckey, 409 id_in_use)
//   GET  /api/desk/attach                WebSocket    the host's connection: Bearer mdq_... (QuickDesk), or an agent's token (DeskServerOptions.AttachAgent)
//   GET  /app/api/desk/sessions          Bearer mgd_  the hosts this person may see
//   POST /app/api/desk/invites           Bearer mgd_  a code for a QuickDesk program (400 address_too_long: the address would not fit in the file's name; 400 address_not_https: it is not an https address)
//   GET  /app/api/desk/groups            Bearer mgd_  the groups this person belongs to
//   GET  /app/api/desk/devices           Bearer mgd_  the installed devices this person registered (DeviceEntry: with Origin, Supporter, Created, LastSeen); ?scope=all: an administrator gets every account's (Owner), 403 for anybody else
//   POST /api/desk/permit                anonymous    step 11 B: the installer trades the one-time permit that a QuickDesk session produced for the device (PermitRequest -> PermitResponse; 403 permit_invalid, 410 session_ended, 403 unattended_off, 403 not_allowed, 409 too_many_devices, 429, 501)
//   POST /api/desk/permit/undo           anonymous    step 11 B: the installation failed after that: the device is taken back (permit and agent token together; 204/404)
//   POST /app/api/desk/devices           Bearer mgd_  register a device for the agent an app installs as a service (DeviceRequest -> DeviceResponse with the agent token; 409 too_many_devices, 403 not_allowed, 404 unknown_group/unknown_device, 501 not_supported)
//   DELETE /app/api/desk/devices/{deskId} Bearer mgd_ take one of the person's own devices away (204; 404); ?scope=all: an administrator takes any (403 for anybody else). An agent that is online and that an app set up removes itself (desk.uninstall).
//   GET  /app/api/desk/{deskId}/screen   WebSocket, Bearer mgd_  the screen of a host (the handshake is passed on to the host); ?mode=view|control (the mode in desk.hello counts first)
//   GET  /desk/quick/{invite}/{system}   anonymous    the QuickDesk program of an invitation, renamed for this server (windows, macos, macos-x64; QuickDeskFiles); ten requests a minute for an address (429)
//   POST /api/desk/anonymous             anonymous    step 13: a viewer without an account asks for a session with a QuickDesk host (AnonymousRequest -> AnonymousResponse; 429 too_many_requests,
//                                                     403 anonymous_off / not_anonymous / host_too_old, 404 unknown_id, 409 busy; ten a minute for an address, thirty an hour for an id)
//   GET  /r/{session}                    WebSocket    step 13: the anonymous viewer's socket while the coordinator serves the session itself (no healthy node, or a host without "relay"):
//                                                     its ticket as "Authorization: Bearer" or query "ticket", plus the query of the screen; any other ticket gets 401
//   POST /api/desk/nodes/heartbeat       Bearer node key  step 13: a relay node's heartbeat (NodeHeartbeat -> NodeHeartbeatAnswer); 404 when the server has no node keys
//   POST /api/desk/nodes/report          Bearer node key  step 13: the end of a session on a node (NodeSessionReport; 204) - journaled, the host is free again
//
//   app.MapDeskAppSignIn("login")               the end of the app sign-in (the page that asks the person, /app/authorize, is the host program's):
//   POST /app/api/token                  anonymous    the app trades its one-time code for its token (AppTokenResponse; 400 invalid_grant); the host's rate limit policy goes on it
//   POST /app/api/logout                 Bearer mgd_  any app's token: the device and the token go (204)
public static class DeskEndpoints
{
    // The services of the desk side. The host program registers IDeskStore, IDeskAudit and IDeskDirectory itself; anything it registered for one of the
    // services here (a registry with the clock of a test) is kept.
    public static IServiceCollection AddDeskServer(this IServiceCollection services, Action<DeskServerOptions>? configure = null)
    {
        var options = new DeskServerOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddHttpClient();
        services.TryAddSingleton<AppDeviceStore>();
        services.TryAddSingleton(provider => new DeskRegistry(provider.GetRequiredService<IDeskStore>()));
        services.TryAddSingleton<DeskSettingsStore>();
        services.TryAddSingleton(_ => new DeskQuickLimiter());
        services.TryAddSingleton(_ => new DeskDownloadLimiter());
        services.TryAddSingleton<QuickDeskFiles>();
        services.TryAddSingleton<DeskService>();
        services.TryAddSingleton(_ => new DeskPermits());
        services.TryAddSingleton<DeskPermanentAccess>();
        services.TryAddSingleton<DeskRelay>();
        services.TryAddSingleton(_ => new DeskAnonymousLimiter());
        services.TryAddSingleton(provider => new DeskTickets(provider.GetRequiredService<DeskServerOptions>()));
        services.TryAddSingleton<DeskNodes>();
        services.TryAddSingleton<DeskAnonymous>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, DeskIdCleanup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, DeskNodeSweep>());
        return services;
    }

    // The ways of the Desk-API. Not here: the page "QuickDesk erstellen", the settings form - those are the host program's.
    public static IEndpointRouteBuilder MapDeskApi(this IEndpointRouteBuilder app)
    {
        app.MapGet(DeskApi.InfoPath, Info).AllowAnonymous();
        app.MapPost(DeskApi.QuickPath, QuickAsync).AllowAnonymous();
        app.Map(DeskApi.AttachPath, AttachAsync).AllowAnonymous();
        app.MapGet(DeskApi.SessionsPath, SessionsAsync).AllowAnonymous();
        app.MapPost(DeskApi.InvitesPath, InviteAsync).AllowAnonymous();
        app.MapGet(DeskApi.GroupsPath, GroupsAsync).AllowAnonymous();
        app.MapGet(DeskApi.DevicesPath, DevicesAsync).AllowAnonymous();
        app.MapPost(DeskApi.PermitPath, PermitAsync).AllowAnonymous();
        app.MapPost(DeskApi.PermitUndoPath, PermitUndoAsync).AllowAnonymous();
        app.MapPost(DeskApi.DevicesPath, RegisterDeviceAsync).AllowAnonymous();
        app.MapDelete("/app/api/desk/devices/{deskId}", RemoveDeviceAsync).AllowAnonymous();
        app.Map("/app/api/desk/{deskId}/screen", ScreenAsync).AllowAnonymous();
        app.MapGet("/desk/quick/{invite}/{system}", QuickDownloadAsync).AllowAnonymous();
        app.MapPost(DeskApi.AnonymousPath, AnonymousAsync).AllowAnonymous();
        app.Map("/r/{session}", RelaySocketAsync).AllowAnonymous();
        app.MapPost(DeskApi.NodeHeartbeatPath, NodeHeartbeatAsync).AllowAnonymous();
        app.MapPost(DeskApi.NodeReportPath, NodeReportAsync).AllowAnonymous();
        return app;
    }

    // The part of the app sign-in that is the same in every host program: the app trades its code for its token (POST /app/api/token) and signs itself out
    // (POST /app/api/logout), in the format ThixDesk and ThixGate read (AppTokenResponse). What stays the host's own is the page in the browser where the person
    // signs in and allows the app (/app/authorize) - it hands out the code with AppDeviceStore.CreateCode. rateLimitPolicy: the host's policy against guessing
    // codes, put on the token way (Matgate: "login"); null for none.
    public static IEndpointRouteBuilder MapDeskAppSignIn(this IEndpointRouteBuilder app, string? rateLimitPolicy = null)
    {
        var token = app.MapPost(DeskApi.TokenPath, AppTokenAsync).AllowAnonymous();
        if (rateLimitPolicy is not null)
        {
            token.RequireRateLimiting(rateLimitPolicy);
        }

        app.MapPost(DeskApi.LogoutPath, AppLogoutAsync).AllowAnonymous();
        return app;
    }

    private static async Task<IResult> AppTokenAsync(HttpContext context, DeskService desk, DeskServerOptions options, ILoggerFactory loggers)
    {
        AppTokenRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<AppTokenRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        if (await desk.SignInAsync(body, options.ClientAddress(context), context.RequestAborted) is not var (person, issued))
        {
            return Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
        }

        loggers.CreateLogger("Matgate.App").LogInformation("App sign-in: {App} on {Device} signed in for {User}.", issued.Device.App, issued.Device.Name, person.UserName);
        return Results.Json(new AppTokenResponse(issued.Token, issued.Device.Id, new AppUserInfo(person.Id, person.UserName, person.ShownName)), DeskApi.Json);
    }

    private static async Task<IResult> AppLogoutAsync(HttpContext context, DeskService desk, DeskServerOptions options, ILoggerFactory loggers)
    {
        if (await desk.SignOutAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted) is not var (person, device))
        {
            return Results.Unauthorized();
        }

        loggers.CreateLogger("Matgate.App").LogInformation("App sign-in: {App} on {Device} signed out for {User}.", device.App, device.Name, person.UserName);
        return Results.NoContent();
    }

    // The QuickDesk program, renamed for this server and the invitation (QuickDeskFiles). Anonymous: the person who is to be supported has no account - the invitation's
    // code is what lets them have it (the program itself is public anyway).
    private static async Task<IResult> QuickDownloadAsync(string invite, string system, HttpContext context, DeskService desk, QuickDeskFiles files, DeskDownloadLimiter limiter, DeskServerOptions options, ILoggerFactory loggers)
    {
        context.Response.Headers.CacheControl = "no-store";
        var log = loggers.CreateLogger("Matgate.Desk");
        var address = options.ClientAddress(context);

        // Every request counts, a good code as much as a wrong one, before anything else: the answer must not tell a known invitation from an unknown one to somebody who is
        // trying codes (DeskDownloadLimiter).
        if (!limiter.TryAcquire(address))
        {
            log.LogWarning("Too many QuickDesk downloads from {Address}.", address);
            context.Response.Headers.RetryAfter = "60";
            return Results.Text("Too many requests. Try again in a minute.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status429TooManyRequests);
        }

        if (!desk.QuickDeskAllowed)
        {
            return Results.Text("QuickDesk is switched off on this server.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status403Forbidden);
        }

        if (!desk.IsInviteValid(invite))
        {
            await Task.Delay(300, context.RequestAborted);
            return Results.Text("This invitation is unknown or has run out. Ask your support for a new link.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status404NotFound);
        }

        var result = await files.GetAsync(system.ToLowerInvariant(), options.PublicAddress(context), DeskRegistry.NormalizeInvite(invite), context.RequestAborted);
        switch (result.Problem)
        {
            case QuickDeskFiles.Problem.UnknownSystem:
                return Results.Text("Unknown system. Use windows, macos or macos-x64.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status404NotFound);
            case QuickDeskFiles.Problem.NameTooLong:
                return Results.Text("This server's address is too long for the name of a QuickDesk file.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status400BadRequest);
            case QuickDeskFiles.Problem.NotHttps:
                return Results.Text(options.QuickDeskNeedsHttpsMessage, "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status400BadRequest);
            case QuickDeskFiles.Problem.NotAvailable:
                log.LogWarning("QuickDesk for {System} was asked for, but the release is not available (feed {Feed}).", system, files.Feed);
                return Results.Text("QuickDesk is not available on this server right now.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status503ServiceUnavailable);
        }

        var download = result.Download!;
        log.LogInformation("QuickDesk {Version} for {System} handed out as {File} (invitation {Invite}) to {Address}.", download.Version, system, download.FileName, DeskRegistry.NormalizeInvite(invite), address);
        // The file goes out from the data folder (a Windows file as it is, the Mac zip written renamed on the way): nothing is held in memory.
        return download.Rename is null
            ? Results.File(System.IO.Path.GetFullPath(download.Path), download.ContentType, download.FileName)
            : Results.Stream(output => download.WriteAsync(output, context.RequestAborted), download.ContentType, download.FileName);
    }

    private static IResult Info(DeskService desk, DeskServerOptions options) =>
        Results.Json(desk.Info(options.Version()), DeskApi.Json);

    private static async Task<IResult> QuickAsync(HttpContext context, DeskService desk, DeskServerOptions options)
    {
        QuickRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<QuickRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        if (body is null)
        {
            return Results.Json(new { error = "bad_request" }, statusCode: StatusCodes.Status400BadRequest);
        }

        var result = desk.RegisterQuick(body, options.ClientAddress(context));
        return result.Outcome switch
        {
            DeskService.QuickOutcome.Registered => Results.Json(result.Response, DeskApi.Json),
            DeskService.QuickOutcome.TooManyRequests => Results.Json(new { error = "too_many_requests" }, statusCode: StatusCodes.Status429TooManyRequests),
            DeskService.QuickOutcome.Full => Results.Json(new { error = "too_many_hosts" }, statusCode: StatusCodes.Status503ServiceUnavailable),
            DeskService.QuickOutcome.Off => Results.Json(new { error = "quickdesk_off" }, statusCode: StatusCodes.Status403Forbidden),
            DeskService.QuickOutcome.BadPcKey => Results.Json(new { error = QuickErrors.BadPcKey }, statusCode: StatusCodes.Status400BadRequest),
            DeskService.QuickOutcome.IdInUse => Results.Json(new { error = QuickErrors.IdInUse }, statusCode: StatusCodes.Status409Conflict),
            DeskService.QuickOutcome.InviteRequired => Results.Json(new { error = "invite_required" }, statusCode: StatusCodes.Status403Forbidden),
            _ => Results.Json(new { error = "invite_unknown" }, statusCode: StatusCodes.Status403Forbidden),
        };
    }

    // The host's socket. A quick token (mdq_...) is the key of a QuickDesk host; anything else is an agent's token - the same connection as
    // /api/agent/attach, which is what an installed agent with the server's address uses (the host program's AttachAgent).
    private static async Task AttachAsync(HttpContext context, DeskService desk, DeskRelay relay, DeskServerOptions options, ILoggerFactory loggers)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..].Trim() : "";
        if (!token.StartsWith(DeskApi.QuickTokenPrefix, StringComparison.Ordinal))
        {
            if (options.AttachAgent is { } attachAgent)
            {
                await attachAgent(context);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            }

            return;
        }

        if (desk.HostForToken(token) is not { } host)
        {
            loggers.CreateLogger("Matgate.Desk").LogWarning("A desk host with an unknown token tried to connect from {Address}.", options.ClientAddress(context));
            await Task.Delay(500, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await relay.ServeHostAsync(socket, host, context.RequestAborted);
    }

    private static async Task<IResult> SessionsAsync(HttpContext context, DeskService desk, DeskServerOptions options)
    {
        var (person, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            return Results.Unauthorized();
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(await desk.SessionsAsync(person, context.RequestAborted), DeskApi.Json);
    }

    // The groups the signed-in person belongs to (for the choice of "this device is for the group ...").
    private static async Task<IResult> GroupsAsync(HttpContext context, DeskService desk, DeskServerOptions options)
    {
        var (person, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            return Results.Unauthorized();
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(await desk.GroupsAsync(person, context.RequestAborted), DeskApi.Json);
    }

    private static async Task<IResult> DevicesAsync(HttpContext context, DeskService desk, DeskServerOptions options)
    {
        var (person, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            return Results.Unauthorized();
        }

        if (!desk.SupportsDevices)
        {
            return Results.Json(new { error = "not_supported" }, statusCode: StatusCodes.Status501NotImplemented);
        }

        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Query["scope"] == "all")
        {
            return await desk.AllDevicesAsync(person, context.RequestAborted) is { } every
                ? Results.Json(every, DeskApi.Json)
                : Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        }

        return Results.Json(await desk.DevicesAsync(person, context.RequestAborted), DeskApi.Json);
    }

    // The installer on the PC of a person who agreed in a QuickDesk session: the permit for the device (DeskPermanentAccess). The answer carries the agent's token - shown this once - so it is never cached.
    private static async Task<IResult> PermitAsync(HttpContext context, DeskPermanentAccess permanent, DeskServerOptions options, ILoggerFactory loggers)
    {
        PermitRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<PermitRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        context.Response.Headers.CacheControl = "no-store";
        var address = options.ClientAddress(context);
        var result = await permanent.RedeemAsync(body, address, context.RequestAborted);
        if (result.Outcome != DeskPermanentAccess.RedeemOutcome.Done)
        {
            loggers.CreateLogger("Matgate.Desk").LogWarning("Desk permit refused ({Outcome}) for the installer at {Address}.", result.Outcome, address);
        }

        return result.Outcome switch
        {
            DeskPermanentAccess.RedeemOutcome.Done => Results.Json(result.Response, DeskApi.Json),
            DeskPermanentAccess.RedeemOutcome.TooManyRequests => Results.Json(new { error = "too_many_requests" }, statusCode: StatusCodes.Status429TooManyRequests),
            DeskPermanentAccess.RedeemOutcome.Invalid => Results.Json(new { error = PermitErrors.Invalid }, statusCode: StatusCodes.Status403Forbidden),
            DeskPermanentAccess.RedeemOutcome.SessionEnded => Results.Json(new { error = PermitErrors.SessionEnded }, statusCode: StatusCodes.Status410Gone),
            DeskPermanentAccess.RedeemOutcome.Off => Results.Json(new { error = PermitErrors.Off }, statusCode: StatusCodes.Status403Forbidden),
            DeskPermanentAccess.RedeemOutcome.NotAllowed => Results.Json(new { error = PermitErrors.NotAllowed }, statusCode: StatusCodes.Status403Forbidden),
            DeskPermanentAccess.RedeemOutcome.TooManyDevices => Results.Json(new { error = PermitErrors.TooManyDevices }, statusCode: StatusCodes.Status409Conflict),
            DeskPermanentAccess.RedeemOutcome.NotSupported => Results.Json(new { error = "not_supported" }, statusCode: StatusCodes.Status501NotImplemented),
            _ => Results.Json(new { error = "bad_request" }, statusCode: StatusCodes.Status400BadRequest),
        };
    }

    private static async Task<IResult> PermitUndoAsync(HttpContext context, DeskPermanentAccess permanent, DeskServerOptions options)
    {
        PermitUndoRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<PermitUndoRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        context.Response.Headers.CacheControl = "no-store";
        return await permanent.UndoAsync(body, options.ClientAddress(context), context.RequestAborted) ? Results.NoContent() : Results.NotFound();
    }

    // An app is about to install the agent as a service on its computer: the server makes the device and assigns it to the person (or a group of theirs). The answer carries the
    // agent's token - shown this once - so it is never cached.
    private static async Task<IResult> RegisterDeviceAsync(HttpContext context, DeskService desk, DeskServerOptions options, ILoggerFactory loggers)
    {
        var (person, device) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            return Results.Unauthorized();
        }

        DeviceRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<DeviceRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        context.Response.Headers.CacheControl = "no-store";
        var result = await desk.RegisterDeviceAsync(person, body, context.RequestAborted, options.ClientAddress(context));
        var log = loggers.CreateLogger("Matgate.Desk");
        switch (result.Outcome)
        {
            case DeskService.DeviceOutcome.Done:
                log.LogInformation("Desk device {DeskId} ({Name}) registered for {User} from {App} on {Address}.", result.Response!.DeskId, result.Response.Name, person.UserName, device?.Name, options.ClientAddress(context));
                return Results.Json(result.Response, DeskApi.Json);
            case DeskService.DeviceOutcome.NotSupported:
                return Results.Json(new { error = "not_supported" }, statusCode: StatusCodes.Status501NotImplemented);
            case DeskService.DeviceOutcome.UnknownGroup:
                return Results.Json(new { error = "unknown_group" }, statusCode: StatusCodes.Status404NotFound);
            case DeskService.DeviceOutcome.UnknownDevice:
                return Results.Json(new { error = "unknown_device" }, statusCode: StatusCodes.Status404NotFound);
            case DeskService.DeviceOutcome.NotAllowed:
                return Results.Json(new { error = "not_allowed" }, statusCode: StatusCodes.Status403Forbidden);
            case DeskService.DeviceOutcome.TooMany:
                return Results.Json(new { error = "too_many_devices" }, statusCode: StatusCodes.Status409Conflict);
            default:
                return Results.Json(new { error = "bad_request" }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> RemoveDeviceAsync(string deskId, HttpContext context, DeskService desk, DeskServerOptions options, ILoggerFactory loggers)
    {
        var (person, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            return Results.Unauthorized();
        }

        var all = context.Request.Query["scope"] == "all";
        if (all && !person.IsAdmin)
        {
            return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        }

        if (!await desk.RemoveDeviceAsync(person, deskId, context.RequestAborted, options.ClientAddress(context), all))
        {
            return Results.NotFound();
        }

        loggers.CreateLogger("Matgate.Desk").LogInformation("Desk device {DeskId} removed by {User}.", deskId, person.UserName);
        return Results.NoContent();
    }

    private static async Task<IResult> InviteAsync(HttpContext context, DeskService desk, DeskServerOptions options)
    {
        var (person, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            return Results.Unauthorized();
        }

        InviteRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<InviteRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        var (created, problem) = desk.CreateInvite(person.Id, body?.Note, options.PublicAddress(context));
        return created is null
            ? Results.Json(new { error = problem == QuickDeskFiles.Problem.NotHttps ? "address_not_https" : "address_too_long" }, statusCode: StatusCodes.Status400BadRequest)
            : Results.Json(created, DeskApi.Json);
    }

    // The screen of a host for an app. The sign-in is the app's token alone (no cookie counts here); the handshake with the host - the password
    // and the question at the machine - passes through as it is (DeskRelay).
    private static async Task ScreenAsync(string deskId, HttpContext context, DeskService desk, DeskRelay relay, DeskServerOptions options)
    {
        var (person, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), options.ClientAddress(context), context.RequestAborted);
        if (person is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var session = context.Request.Query["session"].ToString();
        if (session.Length == 0)
        {
            session = "d" + Guid.NewGuid().ToString("N");
        }

        if (ScreenRequest(context.Request.Query, session) is not { } request)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var resolution = await desk.ResolveAsync(person, deskId, context.RequestAborted);
        if (resolution.Target is not { } target)
        {
            context.Response.StatusCode = resolution.Problem switch
            {
                DeskService.ResolveProblem.Forbidden => StatusCodes.Status403Forbidden,
                DeskService.ResolveProblem.Unreachable => StatusCodes.Status502BadGateway,
                _ => StatusCodes.Status404NotFound,
            };
            return;
        }

        var viewer = new DeskViewer(person.Id, person.UserName, person.ShownName, options.ClientAddress(context));
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await relay.ServeViewerAsync(socket, viewer, target, request, context.RequestAborted);
    }

    // What a viewer asks for in the address of its screen (ScreenPath, and the same on "/r/{session}"); null for a picture there is none of. defaultMode: the mode when the address names none.
    internal static DeskScreenRequest? ScreenRequest(IQueryCollection query, string session, string defaultMode = DeskModes.Control)
    {
        var picture = query["picture"].ToString();
        if (picture.Length == 0)
        {
            picture = DeskApi.PictureTiles;
        }

        if (!ScreenOps.SessionIdPattern.IsMatch(session) || picture is not (DeskApi.PictureTiles or DeskApi.PictureH264))
        {
            return null;
        }

        var named = query["mode"].ToString();
        return new DeskScreenRequest(
            session,
            picture,
            query["quality"].ToString() is { Length: > 0 and <= 16 } quality ? quality : "auto",
            query["resolution"].ToString() is { Length: > 0 and <= 16 } resolution ? resolution : "native",
            // Without a monitor (or a negative one) the host shows the primary one.
            int.TryParse(query["monitor"], out var monitor) ? monitor : -1,
            int.TryParse(query["maxWidth"], out var maxWidth) ? maxWidth : 2560,
            int.TryParse(query["fitWidth"], out var fitWidth) ? Math.Clamp(fitWidth, 0, 16384) : 0,
            int.TryParse(query["fitHeight"], out var fitHeight) ? Math.Clamp(fitHeight, 0, 16384) : 0,
            DeskModes.Normalize(named.Length > 0 ? named : defaultMode),
            named.Length > 0,
            ScreenFrames.IsMark(query[ScreenFrames.SelfMark]) ? query[ScreenFrames.SelfMark].ToString() : "");
    }

    // The ticket of a socket on "/r/{session}": "Authorization: Bearer <ticket>", or the query "ticket" (a browser cannot set headers on a WebSocket).
    internal static string? TicketOf(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return header[7..].Trim();
        }

        return request.Query["ticket"].ToString() is { Length: > 0 } ticket ? ticket : null;
    }

    // Step 13: an anonymous viewer asks for a session (DeskAnonymous). Errors as AnonymousErrors.
    private static async Task<IResult> AnonymousAsync(HttpContext context, DeskAnonymous anonymous, DeskServerOptions options)
    {
        AnonymousRequest? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<AnonymousRequest>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            body = null;
        }

        context.Response.Headers.CacheControl = "no-store";
        var result = await anonymous.RequestAsync(body, options.ClientAddress(context), options.PublicAddress(context));
        return result.Outcome switch
        {
            DeskAnonymous.Outcome.Ok => Results.Json(result.Response, DeskApi.Json),
            DeskAnonymous.Outcome.TooMany => Results.Json(new { error = AnonymousErrors.TooMany }, statusCode: StatusCodes.Status429TooManyRequests),
            DeskAnonymous.Outcome.Off => Results.Json(new { error = AnonymousErrors.Off }, statusCode: StatusCodes.Status403Forbidden),
            DeskAnonymous.Outcome.NotAnonymous => Results.Json(new { error = AnonymousErrors.NotAnonymous }, statusCode: StatusCodes.Status403Forbidden),
            DeskAnonymous.Outcome.HostTooOld => Results.Json(new { error = AnonymousErrors.HostTooOld }, statusCode: StatusCodes.Status403Forbidden),
            DeskAnonymous.Outcome.Busy => Results.Json(new { error = AnonymousErrors.Busy }, statusCode: StatusCodes.Status409Conflict),
            _ => Results.Json(new { error = AnonymousErrors.UnknownId }, statusCode: StatusCodes.Status404NotFound),
        };
    }

    // Step 13: the anonymous viewer's socket of a session the coordinator serves itself. Whatever is wrong with the ticket, the answer is the same 401. What is wrong with the request
    // itself (no WebSocket, a picture there is none of) is refused before the ticket is looked at: neither the ticket nor the host is used up by a request that cannot be served.
    private static async Task RelaySocketAsync(string session, HttpContext context, DeskAnonymous anonymous)
    {
        if (!context.WebSockets.IsWebSocketRequest || ScreenRequest(context.Request.Query, session) is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (anonymous.TakeViewer(session, TicketOf(context.Request), out var ticket) is not { } reservation || ticket is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        try
        {
            var request = ScreenRequest(context.Request.Query, session, ticket.Mode)!;
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await anonymous.ServeViewerAsync(socket, reservation, request, context.RequestAborted);
        }
        finally
        {
            // Whatever happened (the upgrade failed, the relay never started): the host is free again. After a relay this changes nothing - its end gave the host back.
            anonymous.Abandon(reservation);
        }
    }

    private static async Task<IResult> NodeHeartbeatAsync(HttpContext context, DeskNodes nodes)
    {
        var beat = await ReadAsync<NodeHeartbeat>(context);
        return nodes.Heartbeat(context.Request.Headers.Authorization.ToString(), beat, out var answer) switch
        {
            DeskNodes.KeyCheck.Ok => Results.Json(answer, DeskApi.Json),
            var problem => NodeProblem(problem),
        };
    }

    private static async Task<IResult> NodeReportAsync(HttpContext context, DeskNodes nodes)
    {
        var report = await ReadAsync<NodeSessionReport>(context);
        return nodes.Report(context.Request.Headers.Authorization.ToString(), report) switch
        {
            DeskNodes.KeyCheck.Ok => Results.NoContent(),
            var problem => NodeProblem(problem),
        };
    }

    private static IResult NodeProblem(DeskNodes.KeyCheck problem) => problem switch
    {
        DeskNodes.KeyCheck.NoNodes => Results.NotFound(),
        DeskNodes.KeyCheck.Wrong => Results.Unauthorized(),
        DeskNodes.KeyCheck.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(),
    };

    private static async Task<T?> ReadAsync<T>(HttpContext context)
        where T : class
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(DeskApi.Json, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
