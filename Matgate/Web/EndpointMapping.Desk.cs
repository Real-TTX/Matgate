using System.Net.WebSockets;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Microsoft.AspNetCore.Mvc;

namespace Matgate.Web;

// The Desk-API v1 (docs/thixdesk-plan.md, step 3): how ThixDesk, QuickDesk and a browser find a desk server, how a host gets an id and
// connects, how a supporter sees the waiting hosts and reaches one. These only carry requests in and answers out - who may see what, the
// ids, the invitations and the handshake are in DeskService, DeskRegistry and DeskRelay.
//
//   GET  /app/api/desk/info              anonymous    what this server is
//   POST /api/desk/quick                 anonymous    a host asks for an id (ten a minute for an address; a setting of the server)
//   GET  /api/desk/attach                WebSocket    the host's connection: Bearer mdq_... (QuickDesk) or an agent's token
//   GET  /app/api/desk/sessions          Bearer mgd_  the hosts this user may see
//   POST /app/api/desk/invites           Bearer mgd_  a code for a QuickDesk program (400 address_too_long: the address would not fit in the file's name; 400 address_not_https: it is not an https address)
//   GET  /app/api/desk/{deskId}/screen   WebSocket, Bearer mgd_  the screen of a host (the handshake is passed on to the host)
//   GET  /desk/quick/{invite}/{system}   anonymous    the QuickDesk program of an invitation, renamed for this server (windows, macos, macos-x64; QuickDeskFiles); ten requests a minute for an address (429)
//   GET  /desk/quick, POST /desk/quick   signed in    the page "QuickDesk erstellen": an invitation and its downloads
public static partial class EndpointMapping
{
    public static void MapDeskEndpoints(this WebApplication app)
    {
        app.MapGet(DeskApi.InfoPath, DeskInfo).AllowAnonymous();
        app.MapPost(DeskApi.QuickPath, DeskQuickAsync).AllowAnonymous();
        app.Map(DeskApi.AttachPath, DeskAttachAsync).AllowAnonymous();
        app.MapGet(DeskApi.SessionsPath, DeskSessionsAsync).AllowAnonymous();
        app.MapPost(DeskApi.InvitesPath, DeskInviteAsync).AllowAnonymous();
        app.Map("/app/api/desk/{deskId}/screen", DeskScreenAsync).AllowAnonymous();
        app.MapPost("/admin/desk/settings", DeskSettingsSaveAsync).RequireAuthorization();
        app.MapGet("/desk/quick/{invite}/{system}", DeskQuickDownloadAsync).AllowAnonymous();
        app.MapGet("/desk/quick", DeskQuickPageAsync).RequireAuthorization();
        app.MapPost("/desk/quick", DeskQuickCreateAsync).RequireAuthorization();
    }

    // Administration -> Remote maintenance: QuickDesk on/off/only with an invitation, and the name the apps show. Applies at once.
    private static async Task<IResult> DeskSettingsSaveAsync(HttpContext context, JsonDataStore store, HtmlViews views, DeskSettingsStore deskSettings)
    {
        var currentUser = await RequireAdminAsync(context, store);
        if (currentUser is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, currentUser, views);
        }

        deskSettings.Save(form["quickDesk"].ToString(), form["displayName"].ToString());
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=desk"));
    }


    // This server's address as the person who loads QuickDesk will reach it: MAT_PUBLIC_URL where it is set (behind a proxy, in MatOS), else the address of the request.
    // It goes into the name of the file, so it has to be the one the other computer can use.
    private static Uri DeskPublicAddress(HttpContext context, IConfiguration configuration)
    {
        if (configuration[MatPlatform.MatPlatformSettings.PublicUrlVariable] is { Length: > 0 } configured
            && Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var address))
        {
            return address;
        }

        return new Uri($"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}");
    }

    // The QuickDesk program, renamed for this server and the invitation (QuickDeskFiles). Anonymous: the person who is to be supported has no account - the invitation's
    // code is what lets them have it (the program itself is public anyway).
    private static async Task<IResult> DeskQuickDownloadAsync(string invite, string system, HttpContext context, DeskService desk, [FromServices] QuickDeskFiles files, [FromServices] DeskDownloadLimiter limiter, IConfiguration configuration, ILoggerFactory loggers)
    {
        context.Response.Headers.CacheControl = "no-store";
        var log = loggers.CreateLogger("Matgate.Desk");

        // Every request counts, a good code as much as a wrong one, before anything else: the answer must not tell a known invitation from an unknown one to somebody who is
        // trying codes (DeskDownloadLimiter).
        if (!limiter.TryAcquire(ClientAddress(context)))
        {
            log.LogWarning("Too many QuickDesk downloads from {Address}.", ClientAddress(context));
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

        var result = await files.GetAsync(system.ToLowerInvariant(), DeskPublicAddress(context, configuration), DeskRegistry.NormalizeInvite(invite), context.RequestAborted);
        switch (result.Problem)
        {
            case QuickDeskFiles.Problem.UnknownSystem:
                return Results.Text("Unknown system. Use windows, macos or macos-x64.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status404NotFound);
            case QuickDeskFiles.Problem.NameTooLong:
                return Results.Text("This server's address is too long for the name of a QuickDesk file.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status400BadRequest);
            case QuickDeskFiles.Problem.NotHttps:
                return Results.Text("QuickDesk needs the https address of this server (MAT_PUBLIC_URL).", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status400BadRequest);
            case QuickDeskFiles.Problem.NotAvailable:
                log.LogWarning("QuickDesk for {System} was asked for, but the release is not available (feed {Feed}).", system, QuickDeskFiles.Feed);
                return Results.Text("QuickDesk is not available on this server right now.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status503ServiceUnavailable);
        }

        var download = result.Download!;
        log.LogInformation("QuickDesk {Version} for {System} handed out as {File} (invitation {Invite}) to {Address}.", download.Version, system, download.FileName, DeskRegistry.NormalizeInvite(invite), ClientAddress(context));
        // The file goes out from the data folder (a Windows file as it is, the Mac zip written renamed on the way): nothing is held in memory.
        return download.Rename is null
            ? Results.File(System.IO.Path.GetFullPath(download.Path), download.ContentType, download.FileName)
            : Results.Stream(output => download.WriteAsync(output, context.RequestAborted), download.ContentType, download.FileName);
    }

    private static async Task<IResult> DeskQuickPageAsync(HttpContext context, JsonDataStore store, [FromServices] HtmlViews views, DeskService desk, IConfiguration configuration)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        return Results.Content(views.DeskQuickPage(context, user, DeskPublicAddress(context, configuration), desk.InvitesOf(user), null, null, desk.QuickDeskAllowed), "text/html");
    }

    private static async Task<IResult> DeskQuickCreateAsync(HttpContext context, JsonDataStore store, [FromServices] HtmlViews views, DeskService desk, IConfiguration configuration)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, user, views);
        }

        var address = DeskPublicAddress(context, configuration);
        var (created, problem) = desk.CreateInvite(user, form["note"].ToString(), address);
        if (created is null)
        {
            var de = HtmlViews.Language(context) == "de";
            var error = problem == QuickDeskFiles.Problem.NotHttps
                ? (de
                    ? "QuickDesk braucht die https-Adresse dieses Servers. Stell die öffentliche Adresse ein (MAT_PUBLIC_URL), so wie der Kunde sie erreicht."
                    : "QuickDesk needs the https address of this server. Set the public address (MAT_PUBLIC_URL) the way the customer reaches it.")
                : de
                    ? "Die Adresse dieses Servers ist zu lang für den Namen einer QuickDesk-Datei. Stell die öffentliche Adresse kürzer ein (MAT_PUBLIC_URL)."
                    : "This server's address is too long for the name of a QuickDesk file. Use a shorter public address (MAT_PUBLIC_URL).";
            return Results.Content(views.DeskQuickPage(context, user, address, desk.InvitesOf(user), null, error, desk.QuickDeskAllowed), "text/html");
        }

        var invite = desk.InvitesOf(user).FirstOrDefault(candidate => candidate.Code == created.Code);
        return Results.Content(views.DeskQuickPage(context, user, address, desk.InvitesOf(user), invite, null, desk.QuickDeskAllowed), "text/html");
    }

    private static IResult DeskInfo(DeskService desk) =>
        Results.Json(desk.Info(HtmlViews.ApplicationVersion()), DeskApi.Json);

    private static async Task<IResult> DeskQuickAsync(HttpContext context, DeskService desk)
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

        var result = desk.RegisterQuick(body, ClientAddress(context));
        return result.Outcome switch
        {
            DeskService.QuickOutcome.Registered => Results.Json(result.Response, DeskApi.Json),
            DeskService.QuickOutcome.TooManyRequests => Results.Json(new { error = "too_many_requests" }, statusCode: StatusCodes.Status429TooManyRequests),
            DeskService.QuickOutcome.Full => Results.Json(new { error = "too_many_hosts" }, statusCode: StatusCodes.Status503ServiceUnavailable),
            DeskService.QuickOutcome.Off => Results.Json(new { error = "quickdesk_off" }, statusCode: StatusCodes.Status403Forbidden),
            DeskService.QuickOutcome.InviteRequired => Results.Json(new { error = "invite_required" }, statusCode: StatusCodes.Status403Forbidden),
            _ => Results.Json(new { error = "invite_unknown" }, statusCode: StatusCodes.Status403Forbidden),
        };
    }

    // The host's socket. A quick token (mdq_...) is the key of a QuickDesk host; anything else is an agent's token - the same connection as
    // /api/agent/attach, which is what an installed agent with Matgate's address uses.
    private static async Task DeskAttachAsync(HttpContext context, DeskService desk, DeskRelay relay, JsonDataStore store, AgentClientPool agents, ILoggerFactory loggers)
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
            await AgentAttachAsync(context, store, agents, loggers);
            return;
        }

        if (desk.HostForToken(token) is not { } host)
        {
            loggers.CreateLogger("Matgate.Desk").LogWarning("A desk host with an unknown token tried to connect from {Address}.", ClientAddress(context));
            await Task.Delay(500, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await relay.ServeHostAsync(socket, host, context.RequestAborted);
    }

    private static async Task<IResult> DeskSessionsAsync(HttpContext context, DeskService desk)
    {
        var (user, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), ClientAddress(context), context.RequestAborted);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(await desk.SessionsAsync(user, context.RequestAborted), DeskApi.Json);
    }

    private static async Task<IResult> DeskInviteAsync(HttpContext context, DeskService desk, IConfiguration configuration)
    {
        var (user, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), ClientAddress(context), context.RequestAborted);
        if (user is null)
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

        var (created, problem) = desk.CreateInvite(user, body?.Note, DeskPublicAddress(context, configuration));
        return created is null
            ? Results.Json(new { error = problem == QuickDeskFiles.Problem.NotHttps ? "address_not_https" : "address_too_long" }, statusCode: StatusCodes.Status400BadRequest)
            : Results.Json(created, DeskApi.Json);
    }

    // The screen of a host for an app. The sign-in is the app's token alone (no cookie counts here); the handshake with the host - the password
    // and the question at the machine - passes through as it is (DeskRelay).
    private static async Task DeskScreenAsync(string deskId, HttpContext context, DeskService desk, DeskRelay relay)
    {
        var (user, _) = await desk.ViewerAsync(context.Request.Headers.Authorization.ToString(), ClientAddress(context), context.RequestAborted);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var query = context.Request.Query;
        var session = query["session"].ToString();
        if (session.Length == 0)
        {
            session = "d" + Guid.NewGuid().ToString("N");
        }

        var picture = query["picture"].ToString();
        if (picture.Length == 0)
        {
            picture = DeskApi.PictureTiles;
        }

        if (!SessionIdPattern.IsMatch(session) || picture is not (DeskApi.PictureTiles or DeskApi.PictureH264))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var resolution = await desk.ResolveAsync(user, deskId, context.RequestAborted);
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

        var request = new DeskScreenRequest(
            session,
            picture,
            query["quality"].ToString() is { Length: > 0 and <= 16 } quality ? quality : "auto",
            query["resolution"].ToString() is { Length: > 0 and <= 16 } resolution2 ? resolution2 : "native",
            int.TryParse(query["monitor"], out var monitor) ? monitor : 0,
            int.TryParse(query["maxWidth"], out var maxWidth) ? maxWidth : 2560,
            int.TryParse(query["fitWidth"], out var fitWidth) ? Math.Clamp(fitWidth, 0, 16384) : 0,
            int.TryParse(query["fitHeight"], out var fitHeight) ? Math.Clamp(fitHeight, 0, 16384) : 0);
        var viewer = new DeskViewer(user.Id, user.UserName, string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName);
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await relay.ServeViewerAsync(socket, viewer, target, request, context.RequestAborted);
    }
}
