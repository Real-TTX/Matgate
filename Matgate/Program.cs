using Matgate.Platform;
using Matgate.Services;
using Matgate.Web;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Text;
using System.Threading.RateLimiting;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

// Auto-generate persistent secrets into their "*_FILE" path when nothing else provides them, so a
// bare `docker compose up` works with no init container and no manual .env. An explicit env value
// always wins; an existing non-empty file is kept.
static void EnsureSecretFile(string envName, string fileEnvName, string defaultPath, int byteCount)
{
    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envName)))
    {
        return;
    }

    // Fall back to a sensible default path so Matgate generates + persists the key on its own,
    // without the compose having to spell out every *_FILE path. Mount a volume at
    // /run/matgate-secrets to keep the keys (and to share the guac key with the guacamole container).
    var path = Environment.GetEnvironmentVariable(fileEnvName);
    if (string.IsNullOrWhiteSpace(path))
    {
        path = defaultPath;
    }

    try
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            return;
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();
        File.WriteAllText(path, key);
    }
    catch
    {
        // Read-only mount or similar - fall back to whatever the *_FILE / env eventually provides.
    }
}

EnsureSecretFile("MATGATE_GUACAMOLE_JSON_SECRET_KEY", "MATGATE_GUACAMOLE_JSON_SECRET_KEY_FILE", "/run/matgate-secrets/guac.key", 16);
EnsureSecretFile("MATGATE_SECRET_KEY", "MATGATE_SECRET_KEY_FILE", "/run/matgate-secrets/master.key", 32);

var builder = WebApplication.CreateBuilder(args);
var configuredDataDirectory = Environment.GetEnvironmentVariable("MATGATE_DATA_DIR")
    ?? builder.Configuration["Matgate:DataDirectory"];
var dataDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredDataDirectory)
    ? Path.Combine(builder.Environment.ContentRootPath, "data")
    : configuredDataDirectory);
var keyDirectory = Path.Combine(dataDirectory, "keys");
Directory.CreateDirectory(keyDirectory);

builder.WebHost.ConfigureKestrel(options =>
{
    // Uploads/file transfers may be large, so the body size stays uncapped; but keep a lenient
    // minimum data rate so a trickle of bytes can't hold a connection open indefinitely (slowloris).
    options.Limits.MaxRequestBodySize = null;
    options.Limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 80, gracePeriod: TimeSpan.FromSeconds(20));
    options.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(2);
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(15);
});

// Matgate is only reachable through the edge reverse proxy (caddy), so honor its forwarded
// scheme/client-IP: this makes Request.IsHttps correct behind TLS termination (so the auth cookie
// becomes Secure automatically) and lets rate limiting key on the real client address.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // KnownNetworks is called KnownIPNetworks as of .NET 10 - same purpose, new name. Both lists are
    // cleared: every upstream hop counts as trusted. That only holds as long as Matgate really is
    // reachable through the edge proxy alone (in the bundled compose stack only "edge" publishes a
    // port). With the port exposed, a caller could claim their own address and "https" - and with
    // that defeat the login rate limit.
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var requireHttps = string.Equals(
    Environment.GetEnvironmentVariable("MATGATE_REQUIRE_HTTPS"), "true", StringComparison.OrdinalIgnoreCase);

builder.Services
    .Configure<FormOptions>(options =>
    {
        options.MultipartBodyLengthLimit = long.MaxValue;
        options.BufferBody = false;
    })
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "Matgate.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        // Behind TLS the forwarded scheme makes this Secure automatically; set MATGATE_REQUIRE_HTTPS=true
        // to force Secure-only (recommended once TLS is terminated at the edge).
        options.Cookie.SecurePolicy = requireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/forbidden";
        // A session from a sign-in service ends when MatIdentity ends it and after SsoSessions.Lifetime (SsoSessions).
        options.Events.OnValidatePrincipal = SsoSessions.ValidatePrincipalAsync;
    })
    .AddMatgateSso(requireHttps);
builder.Services.AddSingleton<SsoSessions>();
// The logout tokens MatIdentity sent already (POST /signout-backchannel): a token counts once.
builder.Services.AddSingleton<MatIdentityLogoutReplayCache>();

builder.Services.AddSingleton<Matgate.Services.SsoSettingsService>();
// The sign-in services as they are now (set up in the administration): read anew wherever they are asked for.
builder.Services.AddTransient(services => services.GetRequiredService<Matgate.Services.SsoSettingsService>().Current);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
    .SetApplicationName("Matgate");
builder.Services.AddAuthorization();

// Throttle login attempts per client IP to blunt password brute-forcing.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0
            }));
    // The device sign-in of the apps (/app/api/device/*): a start costs a little memory for ten minutes, so few per address; the app asks every
    // five seconds while the person signs in - many phones behind one address of a mobile network must not run into each other.
    options.AddPolicy("device-start", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.AddPolicy("device-poll", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddSingleton<JsonDataStore>();
builder.Services.AddSingleton<GuacamoleConfigWriter>();
builder.Services.AddSingleton<ThemeService>();
builder.Services.AddSingleton<HtmlViews>();
builder.Services.AddSingleton<FileShareService>();
builder.Services.AddHostedService<FileShareReaper>();
builder.Services.AddSingleton<GuacamoleLauncher>();
builder.Services.AddSingleton<EphemeralServerStore>();
builder.Services.AddSingleton<BrowserFarmClient>();
builder.Services.AddSingleton<DisplayBridge>();
builder.Services.AddSingleton<ShellStateStore>();
builder.Services.AddSingleton<WebsiteSiteService>();
builder.Services.AddSingleton<BrowserFarmSessionManager>();
builder.Services.AddHostedService<BrowserFarmReaper>();
builder.Services.AddSingleton<NetworkToolsService>();
builder.Services.AddSingleton<Matgate.Agent.AgentClientPool>();
builder.Services.AddSingleton<Matgate.Services.TunnelService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Matgate.Agent.AgentUpdates>();
builder.Services.AddHostedService<Matgate.Agent.AgentAutoUpdater>();
builder.Services.AddSingleton<IFileGatewayService, FileGatewayService>();
builder.Services.AddSingleton<WorkspaceService>();
builder.Services.AddSingleton<WebsiteProxyService>();
// The desk side (the library Mat.Desk.Server: ids, invitations, the passing on between host and viewer, the tokens of apps, QuickDesk) with Matgate's files, users and rights.
builder.Services.AddMatgateDesk();

// The platform contract of the Mat apps (MatDesign docs/PLATFORM.md): GET /api describes Matgate and what it adds to the home screen of
// a shell such as MatOS (Matgate, its Terminal and its views SSH, Remote Desktop and VNC), GET /api/health, the values for MAT_API_KEY, and the
// headers of MAT_FRAME_ANCESTORS so MatOS may show Matgate in its window. Without any of the variables Matgate stays what it was.
var platform = builder.AddMatPlatform<MatgatePlatform>(MatgatePlatform.Describe, options =>
{
    options.DataDirectory = dataDirectory;
    // Matgate draws no Connections area of its own (its administration has the page of the sign-in services); the JSON of
    // GET /api/connections is for a broker.
    options.ConnectionsAccess = http => Task.FromResult(http.User.IsInRole("admin"));
});

// The headers of MAT_FRAME_ANCESTORS, but not for a website under a host name of its own (MATGATE_WEBSITE_HOST): such a site is
// shown in a frame of Matgate's own page and must not be told that only MatOS and the site itself may frame it. MatPlatform's
// own filter (for every answer) gives way to Matgate's, which leaves those hosts alone (MatgateFrameAncestors).
var platformFrameFilters = builder.Services.Where(descriptor => descriptor.ServiceType == typeof(IStartupFilter) && descriptor.ImplementationType?.Name == "MatFrameAncestorsStartupFilter").ToList();
if (platformFrameFilters.Count == 0)
{
    // A newer copy of MatPlatform names it otherwise: then both would write the header, and the websites would break again.
    throw new InvalidOperationException("MatPlatform's filter of MAT_FRAME_ANCESTORS was not found - see MatgateFrameAncestors.");
}

foreach (var descriptor in platformFrameFilters)
{
    builder.Services.Remove(descriptor);
}

builder.Services.AddSingleton<IStartupFilter, MatgateFrameAncestors>();

// Tokens of MatIdentity on /api/* (GET /api names MatIdentity as a way in when MATIDENTITY_AUTHORITY is set): the bearer scheme
// MatPlatform's MatApiAccess asks for, the audience being Matgate's client.
if (platform.IdentityEnabled)
{
    builder.Services.AddAuthentication().AddJwtBearer(MatApiAccess.BearerScheme, options =>
    {
        options.Authority = platform.Authority;
        options.Audience = platform.ClientId;
        options.RequireHttpsMetadata = platform.Authority!.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        options.MapInboundClaims = false;
        options.TokenValidationParameters.NameClaimType = "name";
        if (platform.InternalUrl is { } internalUrl)
        {
            options.BackchannelHttpHandler = new MatIdentityBackchannelHandler(new Uri(platform.Authority), new Uri(internalUrl));
        }
    });
}

var app = builder.Build();
GuacamoleLauncher.Configure(app.Configuration);
app.Logger.LogInformation("Remote sessions: Matgate's own engine (RDP, VNC) {Display}, Guacamole {Guacamole}.",
    DisplayBridge.Available ? "available" : "not available (" + DisplayBridge.UnavailableReason + ")",
    GuacamoleLauncher.Available ? "available" : "switched off");

app.UseForwardedHeaders();

// Never let a browser / installed PWA serve a stale app shell: HTML pages carry the whole app
// (CSS + JS are inlined), so mark every HTML response no-store. Assets served with their own
// cache headers (manifest, icons, proxied content) are text/* or binary and unaffected.
// A file-access error used to arrive as an empty 500: nothing happened on screen, and the reason
// was only in the server log. Yet the most common cases - no permission, path gone - are exactly
// the ones that can be told to the user, since they named the path themselves. Everything else
// stays a line without detail; what went wrong belongs in the log, not in the response.
app.Use(async (context, next) =>
{
    if (!(context.Request.Path.Value ?? "").StartsWith("/api/files", StringComparison.OrdinalIgnoreCase))
    {
        await next();
        return;
    }

    try
    {
        await next();
    }
    catch (Exception exception) when (!context.Response.HasStarted)
    {
        // The message is read by a person, so it follows their language like every other text.
        var de = Matgate.Web.HtmlViews.Language(context) == "de";
        var (status, message) = exception switch
        {
            Renci.SshNet.Common.SftpPermissionDeniedException => (StatusCodes.Status403Forbidden,
                de ? "Keine Berechtigung für diesen Pfad." : "No permission for this path."),
            UnauthorizedAccessException => (StatusCodes.Status403Forbidden,
                de ? "Keine Berechtigung für diesen Pfad." : "No permission for this path."),
            Renci.SshNet.Common.SftpPathNotFoundException => (StatusCodes.Status404NotFound,
                de ? "Dieser Pfad existiert nicht." : "This path does not exist."),
            FileNotFoundException => (StatusCodes.Status404NotFound,
                de ? "Dieser Pfad existiert nicht." : "This path does not exist."),
            DirectoryNotFoundException => (StatusCodes.Status404NotFound,
                de ? "Dieser Pfad existiert nicht." : "This path does not exist."),
            InvalidOperationException => (StatusCodes.Status400BadRequest, exception.Message),
            _ => (StatusCodes.Status500InternalServerError,
                de ? "Der Dateizugriff ist fehlgeschlagen." : "File access failed."),
        };

        context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Matgate.Files")
            .LogWarning(exception, "File access failed with {Status} on {Path}.", status, context.Request.Path);

        context.Response.Clear();
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error = message });
    }
});

app.Use(async (context, next) =>
{
    // The offline page is the one HTML the service worker has to be able to keep: it holds nothing
    // of anyone's, and a copy of it is the whole point.
    var isOfflinePage = string.Equals(context.Request.Path.Value, "/offline", StringComparison.OrdinalIgnoreCase);
    context.Response.OnStarting(() =>
    {
        var contentType = context.Response.ContentType;
        if (!isOfflinePage && contentType is not null && contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            context.Response.Headers.Pragma = "no-cache";
        }

        return Task.CompletedTask;
    });

    await next();
});

if (requireHttps)
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseWebSockets();
// A website under a host name of its own is answered here, whole: it never meets Matgate's own routes.
app.UseWebsiteSites();
app.UseRateLimiter();

// First-run setup gate: while NO user exists at all, every page routes to the setup wizard,
// where the admin account (username + email + password) is created. Runs BEFORE the auth
// middlewares so protected pages redirect straight to /setup instead of bouncing via /login.
// Asset-ish paths (contain a dot: manifest, icons) and internal auth checks stay untouched;
// once a user exists the check is a cheap in-memory count.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    if (!path.StartsWith("/setup", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/internal/", StringComparison.OrdinalIgnoreCase)
        // The platform contract (/api, /api/health, ...) answers before the first account exists: a shell installs Matgate and asks
        // whether it is well long before anyone has signed in. Matgate's own /api/... need a sign-in anyway.
        && !string.Equals(path, "/api", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && !path.Contains('.'))
    {
        var dataStore = context.RequestServices.GetRequiredService<JsonDataStore>();
        if (!await dataStore.HasUsersAsync(context.RequestAborted))
        {
            context.Response.Redirect("/setup");
            return;
        }
    }

    await next();
});

app.UseAuthentication();
app.UseAuthorization();

// A live connection (a WebSocket: a terminal, a remote screen, an agent) of a session from a sign-in service closes when that session
// ends - MatIdentity's back-channel logout, or the end of a capped session - not only at the session's next request (SsoSessions.Track).
app.Use(async (context, next) =>
{
    if (context.WebSockets.IsWebSocketRequest
        && context.User.FindFirst(SsoSessions.ProviderClaim) is not null
        && Guid.TryParse(context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var userId))
    {
        using var tracked = context.RequestServices.GetRequiredService<SsoSessions>().Track(context.User, userId, context.Abort);
        await next();
        return;
    }

    await next();
});

var hasher = app.Services.GetRequiredService<PasswordHasher>();
var store = app.Services.GetRequiredService<JsonDataStore>();
await store.EnsureSeedAdminAsync(hasher, app.Logger, app.Lifetime.ApplicationStopping);
await store.EnsureGuacamoleSecretsAsync(hasher, app.Lifetime.ApplicationStopping);
await store.MigrateServerSecretsAsync(app.Lifetime.ApplicationStopping);
await store.EnsureWorkspacePublicAccessDefaultsAsync(TimeSpan.FromHours(24), app.Lifetime.ApplicationStopping);
await store.RemoveLegacyGatewayServersAsync(app.Lifetime.ApplicationStopping);
await store.MigrateAccessAsync(app.Lifetime.ApplicationStopping);
await app.Services.GetRequiredService<GuacamoleConfigWriter>()
    .SynchronizeAsync(app.Lifetime.ApplicationStopping);

app.MapMatPlatform();
app.MapMatgateEndpoints();

await app.RunAsync();
