using Matgate.Models;
using Matgate.Platform;
using Matgate.Services;

namespace Matgate.Web;

// The focused views (Platform/Viewers.cs): /view/ssh, /view/rdp and /view/vnc show Matgate for one kind of connection - the list of
// those connections on the left (search, favourites, recently used, folders), the sessions as tabs on the right, on a phone the list
// first and then the session over the whole screen. It is the session shell of the start page, with the same connections, engine,
// credentials and rights; only what is shown is narrowed. A shell such as MatOS puts each on its home screen as an app of its own.
// ?quick=1 opens the quick connect of the view's kind (the page's script), and /view/terminal (only with MATGATE_TERMINAL_HOST) is the
// SSH view that opens a shell on this machine at once (Platform/TerminalHost.cs).
public static partial class EndpointMapping
{
    private static void MapViewEndpoints(WebApplication app)
    {
        app.MapGet("/view/{kind}", ViewAsync).RequireAuthorization();
        // The picture of each view on a home screen: no sign-in, a home screen draws it before anyone opens the view. The Terminal's
        // too, also where there is none: a picture says nothing about the machine.
        app.MapMethods("/launcher/{kind}.svg", ["GET", "HEAD"], (string kind, HttpContext context) =>
        {
            if (Viewer.Find(kind, withTerminal: true) is not { } viewer)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.Text(viewer.Icon(), "image/svg+xml");
        });
    }

    private static async Task<IResult> ViewAsync(string kind, HttpContext context, JsonDataStore store, HtmlViews views)
    {
        if (Viewer.Find(kind) is not { } viewer)
        {
            return Results.NotFound();
        }

        // The address in lower case, the way a home screen names it: the tabs of a view are kept under its key.
        if (!string.Equals(kind, viewer.Key, StringComparison.Ordinal))
        {
            return Results.Redirect(viewer.Path + context.Request.QueryString);
        }

        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login?returnUrl=" + Uri.EscapeDataString(viewer.Path));
        }

        var servers = await ViewerServersAsync(viewer, user, context, store);
        Guid? openServerId = null;
        if (Guid.TryParse(context.Request.Query["open"], out var requestedOpen) && servers.Any(server => server.Id == requestedOpen))
        {
            openServerId = requestedOpen;
        }

        return Results.Content(views.SessionsWorkspace(context, user, servers, [], openServerId, null, viewer), "text/html");
    }

    // The connections of one kind this user may open, in the order of the start page. No places, shares or folders that stand on their
    // own: a folder shows in a view when a connection of its kind lies in it.
    private static async Task<List<ServerEndpoint>> ViewerServersAsync(Viewer viewer, MatgateUser user, HttpContext context, JsonDataStore store)
    {
        context.Items[HtmlViews.FolderObjectsKey] = new List<string>();
        return viewer.Select(await store.GetServersAsync(context.RequestAborted), server => CanAccessServer(user, server));
    }
}
