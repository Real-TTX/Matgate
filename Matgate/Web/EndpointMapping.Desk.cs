using Mat.Desk.Server;
using Matgate.Models;
using Matgate.Services;
using Microsoft.AspNetCore.Mvc;

namespace Matgate.Web;

// The Desk-API v1 (docs/thixdesk-plan.md) is the library Mat.Desk.Server's (DeskEndpoints.MapDeskApi): the ways for ThixDesk, QuickDesk and the QuickDesk download
//
//   GET  /app/api/desk/info, POST /api/desk/quick, GET /api/desk/attach, GET /app/api/desk/sessions, POST /app/api/desk/invites,
//   GET  /app/api/desk/{deskId}/screen, GET /desk/quick/{invite}/{system}
//
// stay at the addresses they always had. What is Matgate's own is here: the settings form of Administration -> Remote maintenance and the page "QuickDesk erstellen"
// (the pages need Matgate's sign-in, its look and its language). Matgate tells the library what it needs in MatgateDesk.AddMatgateDesk.
//
//   POST /admin/desk/settings            admin        QuickDesk on/off/only with an invitation, the name the apps show, devices per account, permanent access from QuickDesk,
//                                                     anonymous connections (step 13)
//   POST /admin/desk/close               admin        step 13: "Beenden" - ends an anonymous session or one on a relay node (form field "session")
//   GET  /desk/quick, POST /desk/quick   signed in    the page "QuickDesk erstellen": an invitation and its downloads
public static partial class EndpointMapping
{
    public static void MapDeskEndpoints(this WebApplication app)
    {
        app.MapDeskApi();
        // POST /app/api/token and /app/api/logout: the end of the app sign-in is the library's; the page that asks the person (/app/authorize) is in EndpointMapping.App.cs.
        app.MapDeskAppSignIn("login");
        app.MapPost("/admin/desk/settings", DeskSettingsSaveAsync).RequireAuthorization();
        app.MapPost("/admin/desk/close", DeskSessionCloseAsync).RequireAuthorization();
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

        deskSettings.Save(new DeskSettings
        {
            QuickDesk = form["quickDesk"].ToString(),
            DisplayName = form["displayName"].ToString(),
            MaxDevicesPerAccount = int.TryParse(form["maxDevices"], out var maxDevices) ? maxDevices : deskSettings.Current.MaxDevicesPerAccount,
            // A checkbox: sent when ticked, absent when not (the form always has it, so absent means off).
            QuickDeskUnattended = form["quickDeskUnattended"].ToString() == "on",
            // Step 13: "Anonyme Verbindungen" - a checkbox as well.
            AnonymousConnections = form["anonymousConnections"].ToString() == "on",
        });
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=desk"));
    }

    // Administration -> Remote maintenance, a running anonymous session: "Beenden" (the viewer is told, the host is free again).
    private static async Task<IResult> DeskSessionCloseAsync(HttpContext context, JsonDataStore store, HtmlViews views, DeskService desk)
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

        desk.CloseSession(form["session"].ToString());
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=desk"));
    }

    private static async Task<IResult> DeskQuickPageAsync(HttpContext context, JsonDataStore store, [FromServices] HtmlViews views, DeskService desk, DeskServerOptions options)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        return Results.Content(views.DeskQuickPage(context, user, options.PublicAddress(context), desk.InvitesOf(user.Id), null, null, desk.QuickDeskAllowed), "text/html");
    }

    private static async Task<IResult> DeskQuickCreateAsync(HttpContext context, JsonDataStore store, [FromServices] HtmlViews views, DeskService desk, DeskServerOptions options)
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

        var address = options.PublicAddress(context);
        var (created, problem) = desk.CreateInvite(user.Id, form["note"].ToString(), address);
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
            return Results.Content(views.DeskQuickPage(context, user, address, desk.InvitesOf(user.Id), null, error, desk.QuickDeskAllowed), "text/html");
        }

        var invite = desk.InvitesOf(user.Id).FirstOrDefault(candidate => candidate.Code == created.Code);
        return Results.Content(views.DeskQuickPage(context, user, address, desk.InvitesOf(user.Id), invite, null, desk.QuickDeskAllowed), "text/html");
    }
}
