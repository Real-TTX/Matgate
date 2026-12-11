using System.Text.Json;
using Mat.Desk.Server;
using Matgate.Services;

namespace Matgate.Web;

// The device sign-in of the app API (RFC 8628, as every Mat app on a phone signs in - MatKit's DeviceSignIn): for an app that cannot receive the
// redirect of /app/authorize, such as MatGate on the iPhone and iPad. The app asks for a pair of codes (device/start), shows the short one and opens
// /app/device in a browser; there the user signs in as always (password, second factor, MatIdentity, Entra), checks the code and allows the device;
// the app, asking with the long code (device/poll), then gets its device token - the same mgd_ token as ThixGate's, with the same rights.
// Only the apps in AppClients.DeviceSignIn may sign in this way.
public static partial class EndpointMapping
{
    private static void MapAppDeviceEndpoints(WebApplication app)
    {
        app.MapPost("/app/api/device/start", AppDeviceStartAsync).RequireRateLimiting("device-start");
        app.MapPost("/app/api/device/poll", AppDevicePollAsync).RequireRateLimiting("device-poll");
        app.MapGet("/app/device", AppDevicePageAsync).RequireAuthorization();
        app.MapPost("/app/device", AppDeviceAnswerAsync).RequireAuthorization();
    }

    private sealed record DeviceStartRequest(string? Client, string? DeviceName);

    private sealed record DevicePollRequest(string? DeviceCode);

    // {client, deviceName} -> {deviceCode, userCode, verificationUrl, interval, expiresIn}.
    private static async Task<IResult> AppDeviceStartAsync(HttpContext context, AppDeviceStore devices, IConfiguration configuration)
    {
        var request = await ReadJsonAsync<DeviceStartRequest>(context);
        var client = request?.Client?.Trim() ?? "";
        if (!AppClients.DeviceSignIn.Contains(client))
        {
            return DeviceError(StatusCodes.Status400BadRequest, "invalid_client", "Matgate does not know this app.", "client");
        }

        var now = DateTimeOffset.UtcNow;
        var start = devices.StartDeviceSignIn(client, request?.DeviceName ?? "", now);
        if (start is null)
        {
            return DeviceError(StatusCodes.Status503ServiceUnavailable, "busy", "Too many sign-ins at once. Please try again in a few minutes.", null);
        }

        var verification = $"{PublicBase(context, configuration)}/app/device?code={Uri.EscapeDataString(start.UserCode)}";
        return Results.Json(new
        {
            deviceCode = start.DeviceCode,
            userCode = start.UserCode,
            verificationUrl = verification,
            interval = AppDeviceStore.DeviceSignInInterval,
            expiresIn = (int)AppDeviceStore.DeviceSignInLifetime.TotalSeconds,
        });
    }

    // {deviceCode} -> 428 while the user has not answered, 400 for no/run out, 200 {token, accountName, deviceId, user} once.
    private static async Task<IResult> AppDevicePollAsync(HttpContext context, JsonDataStore store, AppDeviceStore devices)
    {
        var request = await ReadJsonAsync<DevicePollRequest>(context);
        var now = DateTimeOffset.UtcNow;
        var (result, pending) = devices.PollDeviceSignIn(request?.DeviceCode, now);
        switch (result)
        {
            case AppDeviceStore.DevicePollResult.Pending:
                return DeviceError(StatusCodes.Status428PreconditionRequired, "authorization_pending", "Waiting for the approval in the browser.", null);
            case AppDeviceStore.DevicePollResult.Denied:
                return DeviceError(StatusCodes.Status400BadRequest, "access_denied", "The sign-in was refused in the browser.", "deviceCode");
            case AppDeviceStore.DevicePollResult.Expired:
                return DeviceError(StatusCodes.Status400BadRequest, "expired_token", "The sign-in has run out. Please start it again.", "deviceCode");
        }

        var user = await store.FindUserByIdAsync(pending!.UserId, context.RequestAborted);
        if (user is null || !user.IsEnabled)
        {
            return DeviceError(StatusCodes.Status400BadRequest, "access_denied", "The account that allowed the sign-in cannot sign in.", "deviceCode");
        }

        var issued = devices.AddDevice(pending, ClientAddress(context), now, replaceSameName: true);
        AppLog(context).LogInformation("App sign-in: {App} on {Device} signed in as {User} (device code).", pending.App, pending.DeviceName, user.UserName);
        var who = AppUser(user);
        return Results.Json(new
        {
            token = issued.Token,
            accountName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName,
            deviceId = issued.Device.Id,
            user = who,
        });
    }

    // The approval page: with ?code= the question for that code, without (or with one that is no longer open) a field to type the code.
    private static async Task<IResult> AppDevicePageAsync(HttpContext context, JsonDataStore store, AppDeviceStore devices, HtmlViews views)
    {
        var user = await RequireUserAsync(context, store);
        if (user is null)
        {
            return Results.Redirect("/login");
        }

        var typed = context.Request.Query["code"].ToString();
        var signIn = devices.FindDeviceSignIn(typed, DateTimeOffset.UtcNow);
        if (signIn is null)
        {
            return Results.Content(views.AppDeviceCode(context, user, typed.Length > 0), "text/html");
        }

        var appName = AppClients.Allowed.TryGetValue(signIn.App, out var name) ? name : signIn.App;
        return Results.Content(views.AppDeviceAuthorize(context, user, signIn.UserCode, signIn.DeviceName, appName), "text/html");
    }

    private static async Task<IResult> AppDeviceAnswerAsync(HttpContext context, JsonDataStore store, AppDeviceStore devices, HtmlViews views)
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

        var code = form["code"].ToString();
        var now = DateTimeOffset.UtcNow;
        var signIn = devices.FindDeviceSignIn(code, now);
        var allow = form["decision"].ToString() == "allow";
        if (signIn is null || !devices.AnswerDeviceSignIn(code, user.Id, allow, now))
        {
            return Results.Content(views.AppDeviceCode(context, user, wrong: true), "text/html");
        }

        AppLog(context).LogInformation(
            allow ? "App sign-in: {User} allowed {App} on {Device} (device code)." : "App sign-in: {User} refused {App} on {Device} (device code).",
            user.UserName, signIn.App, signIn.DeviceName);
        var appName = AppClients.Allowed.TryGetValue(signIn.App, out var name) ? name : signIn.App;
        return Results.Content(views.AppDeviceDone(context, user, appName, signIn.DeviceName, allow), "text/html");
    }

    // Errors of the device routes as the Mat apps read them: {error, message, field}.
    private static IResult DeviceError(int status, string error, string message, string? field) =>
        Results.Json(new { error, message, field }, statusCode: status);

    private static async Task<T?> ReadJsonAsync<T>(HttpContext context) where T : class
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web), context.RequestAborted);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return null;
        }
    }

    // The address the browser of the user can open: MAT_PUBLIC_URL where it is set (behind a proxy), else the address of this request.
    private static string PublicBase(HttpContext context, IConfiguration configuration)
    {
        if (configuration[MatPlatform.MatPlatformSettings.PublicUrlVariable] is { Length: > 0 } configured
            && Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var address))
        {
            return address.ToString().TrimEnd('/');
        }

        return $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}".TrimEnd('/');
    }
}
