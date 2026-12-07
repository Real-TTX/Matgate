using System.Net.WebSockets;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;

namespace Matgate.Web;

// The Desk-API v1 (docs/thixdesk-plan.md, step 3): how ThixDesk, QuickDesk and a browser find a desk server, how a host gets an id and
// connects, how a supporter sees the waiting hosts and reaches one. These only carry requests in and answers out - who may see what, the
// ids, the invitations and the handshake are in DeskService, DeskRegistry and DeskRelay.
//
//   GET  /app/api/desk/info              anonymous    what this server is
//   POST /api/desk/quick                 anonymous    a host asks for an id (ten a minute for an address; a setting of the server)
//   GET  /api/desk/attach                WebSocket    the host's connection: Bearer mdq_... (QuickDesk) or an agent's token
//   GET  /app/api/desk/sessions          Bearer mgd_  the hosts this user may see
//   POST /app/api/desk/invites           Bearer mgd_  a code for a QuickDesk program
//   GET  /app/api/desk/{deskId}/screen   WebSocket, Bearer mgd_  the screen of a host (the handshake is passed on to the host)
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

    private static async Task<IResult> DeskInviteAsync(HttpContext context, DeskService desk)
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

        return Results.Json(desk.CreateInvite(user, body?.Note), DeskApi.Json);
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
