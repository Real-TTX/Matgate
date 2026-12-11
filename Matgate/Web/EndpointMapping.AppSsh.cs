using System.Net.WebSockets;
using Mat.Desk.Server;
using Matgate.Models;
using Matgate.Services;

namespace Matgate.Web;

// An SSH connection as a terminal on Matgate for an app (MatGate on iPhone and iPad): the same terminal as the browser's
// page (EndpointMapping.Ssh.cs, ServeSshTerminalAsync) - Matgate signs in with its stored login or asks IN the terminal
// ("login as:", "password:"), the shell stays for the user's "keep session" time and the app gets it back with the same
// `session` - but authenticated by the device token (Bearer) instead of the browser's cookie, so without the Origin check.
// The login stays on Matgate, as for the screen socket.
public static partial class EndpointMapping
{
    private static async Task AppSshTerminalAsync(Guid id, HttpContext context, JsonDataStore store, AppDeviceStore devices)
    {
        var (user, device) = await AppUserAsync(context, store, devices);
        if (user is null || device is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var stored = await store.FindServerByIdAsync(id, context.RequestAborted);
        if (stored is null || !AppLibrary.CanOpenTerminal(user, stored))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Through its tunnel, if it has one.
        var server = await ResolveServerForUserAsync(id, user, context, store) ?? stored;
        var log = AppLog(context);
        var started = DateTimeOffset.UtcNow;
        log.LogInformation("App terminal opened: {User} ({App} on {Device}) to {Server} ({Host}:{Port}){WatchOnly}.",
            user.UserName, device.App, device.Name, stored.Name, stored.Host, stored.Port, IsReadOnlyFor(user, stored) ? ", watching only" : "");
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = TimeSpan.FromSeconds(30) });
            await ServeSshTerminalAsync(socket, user, server, id, context, store);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
        }
        finally
        {
            log.LogInformation("App terminal closed: {User} to {Server} after {Seconds:0}s.", user.UserName, stored.Name, (DateTimeOffset.UtcNow - started).TotalSeconds);
        }
    }
}
