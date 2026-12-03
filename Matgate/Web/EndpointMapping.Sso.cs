using System.Text.Json;
using Matgate.Models;
using Matgate.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;

namespace Matgate.Web;

// Signing in through a sign-in service (SingleSignOn): the button on the sign-in page leads to the service, the
// service back to /login/sso/done, and there Matgate finds the user by the service's account - or makes one (with
// no rights: those come from groups) - or, when a user with that address exists already, asks once for its
// password before linking the two. Then the user is signed in like everyone else (CompleteSignInAsync). The
// groups the service names decide the membership in the groups linked to them, at every sign-in.
public static partial class EndpointMapping
{
    private const string SsoLinkCookie = "Matgate.SsoLink";

    private static void MapSsoEndpoints(WebApplication app)
    {
        app.MapGet("/login/sso/{provider}", SsoStartAsync);
        app.MapGet("/login/sso/done", SsoDoneAsync);
        app.MapGet("/admin/sso", () => Results.Redirect("/admin?tab=sso")).RequireAuthorization();
        app.MapPost("/admin/sso", SsoSaveAsync).RequireAuthorization();
        app.MapPost("/admin/sso/test", SsoTestAsync).RequireAuthorization();
        app.MapPost("/admin/sso/group", SsoGroupAsync).RequireAuthorization();
        // MatIdentity ends sessions here, server to server (OpenID Connect Back-Channel Logout 1.0): anonymous, its signed token
        // is the proof. MatOS registers <Matgate's internal address>/signout-backchannel for it.
        app.MapPost("/signout-backchannel", BackchannelLogoutAsync).AllowAnonymous();
    }

    // Who a sign-in through a service was, for the session it starts (SsoSessions).
    // Capped: MatIdentity bound by a shell - the session lasts at most SsoSessions.Lifetime (SsoSessions).
    private sealed record SsoSignIn(string Provider, string Subject, string? SessionId, string? IdToken, bool Capped);

    // POST /signout-backchannel (form field logout_token), as MatDesign docs/PLATFORM.md "Sign-in with MatIdentity" asks: the token is
    // checked by MatPlatform's MatIdentityLogoutToken (signature with MatIdentity's keys, issuer, audience = the client, age, events, no
    // nonce, not seen before), then the session (sid) or every session of the person (sub) ends at its next request. 404 while
    // MatIdentity is not set up; 400 for a token that is not valid.
    private static async Task<IResult> BackchannelLogoutAsync(
        HttpContext context,
        SsoSettings settings,
        SsoSessions sessions,
        JsonDataStore store,
        DisplayBridge bridge,
        WebsiteSiteService sites,
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions> oidc,
        MatPlatform.MatIdentityLogoutReplayCache replay,
        ILogger<SsoSessions> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        if (settings.Find(SsoProvider.MatIdentity) is not { } service)
        {
            return Results.NotFound();
        }

        string? token = null;
        if (context.Request.HasFormContentType)
        {
            token = (await context.Request.ReadFormAsync(context.RequestAborted))["logout_token"].ToString();
        }

        var check = await MatPlatform.MatIdentityLogoutToken.ValidateAsync(
            token, oidc.Get(SsoProvider.MatIdentity), service.ClientId, TimeSpan.FromMinutes(5), replay, DateTimeOffset.UtcNow, context.RequestAborted);
        if (check.Token is not { } logout)
        {
            logger.LogWarning("Back-channel logout refused: {Reason}", check.Error);
            return Results.Json(new Dictionary<string, string> { ["error"] = "invalid_request", ["error_description"] = check.Error ?? "invalid" }, statusCode: StatusCodes.Status400BadRequest);
        }

        // What ended, ends here too - nothing of it stays:
        //   - its live connections close now (SsoSessions.End);
        //   - what it left running for a browser to come back to (held screens of the own engine, SSH shells) ends - exactly what belongs
        //     to the ended session (by sid) or person (by sub), not what another session of the same user has (SsoSessions.Origin);
        //   - the websites under host names of their own of every user concerned close. Those are the user's, shared by all of the
        //     user's sessions (WebsiteSiteService.Open), so they go for the user; another session of the user opens them anew with its
        //     next tab.
        var users = new HashSet<Guid>(sessions.End(SsoProvider.MatIdentity, logout.Subject, logout.SessionId));
        if (string.IsNullOrEmpty(logout.SessionId) && !string.IsNullOrEmpty(logout.Subject))
        {
            foreach (var user in await store.GetUsersAsync(context.RequestAborted))
            {
                if (user.ExternalLogins.Any(login => login.Provider == SsoProvider.MatIdentity && login.Subject == logout.Subject))
                {
                    users.Add(user.Id);
                }
            }
        }

        var ended = 0;
        foreach (var (session, screen) in bridge.Held.Where(entry => entry.Value.SignIn?.EndedBy(SsoProvider.MatIdentity, logout.Subject, logout.SessionId) == true).ToList())
        {
            users.Add(screen.UserId);
            await EndHeldScreenAsync(bridge, session, screen);
            ended++;
        }

        foreach (var (session, shell) in SshShells.Where(entry => entry.Value.SignIn?.EndedBy(SsoProvider.MatIdentity, logout.Subject, logout.SessionId) == true).ToList())
        {
            users.Add(shell.UserId);
            EndSshShell(session, shell);
            ended++;
        }

        foreach (var userId in users)
        {
            sites.ForgetUser(userId);
        }

        logger.LogInformation("MatIdentity ended the sessions of {Subject} (sid {SessionId}); {Count} session(s) left running and the websites of {Users} user(s) ended with them",
            logout.Subject, logout.SessionId, ended, users.Count);
        return Results.Ok();
    }

    // The sign-out of a session that came from MatIdentity: its session there ends too (the end-session endpoint, with the session's
    // ID token), and MatIdentity sends the browser back to /signout-callback-oidc and from there to the sign-in page. Null when there
    // is nothing to end there - a password session, MatIdentity no longer set up, or not reachable (then the local sign-out stands).
    private static async Task<IResult?> SignOutAtServiceAsync(HttpContext context, string? idToken, string? provider)
    {
        if (string.IsNullOrEmpty(idToken) || provider != SsoProvider.MatIdentity
            || context.RequestServices.GetRequiredService<SsoSettings>().Find(SsoProvider.MatIdentity) is null)
        {
            return null;
        }

        var properties = new AuthenticationProperties { RedirectUri = "/login?signedOut=1" };
        properties.Items[SingleSignOn.IdTokenHintItem] = idToken;
        try
        {
            await context.SignOutAsync(SsoProvider.MatIdentity, properties);
            return Results.Empty;
        }
        catch (Exception exception) when (!context.Response.HasStarted && exception is InvalidOperationException or HttpRequestException or IOException or TaskCanceledException)
        {
            context.RequestServices.GetRequiredService<ILogger<SsoSessions>>()
                .LogWarning(exception, "Sign-out at MatIdentity: the service cannot be reached; signed out in Matgate only");
            return null;
        }
    }

    // One group of a service (Administration -> Sign-in, "Groups of the services"): its name, and which group of
    // Matgate stands for it. "keep" leaves the links as they are (it is linked to several), "" links it to none.
    private static async Task<IResult> SsoGroupAsync(HttpContext context, JsonDataStore store, HtmlViews views, SsoSettingsService sso)
    {
        var admin = await RequireAdminAsync(context, store);
        if (admin is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, admin, views);
        }

        var value = form["value"].ToString().Trim();
        var colon = value.IndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
        {
            return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=sso"));
        }

        var config = sso.Load();
        var name = form["name"].ToString().Trim();
        if (name.Length > 0)
        {
            config.GroupNames[value] = name.Length > 80 ? name[..80] : name;
        }
        else
        {
            config.GroupNames.Remove(value);
        }

        sso.Save(config);
        var target = form["group"].ToString();
        if (target != "keep")
        {
            Guid.TryParse(target, out var groupId);
            var provider = value[..colon];
            var signedIn = (await store.GetUsersAsync(context.RequestAborted))
                .SelectMany(user => user.ExternalLogins
                    .Where(login => string.Equals(login.Provider, provider, StringComparison.OrdinalIgnoreCase) && login.LastSignInAt is not null && !login.LastGroupsIncomplete)
                    .Select(login => (user.Id, (IReadOnlyCollection<string>)login.LastGroups)))
                .ToList();
            await store.UpdateGroupsAsync(groups =>
            {
                foreach (var group in groups)
                {
                    var had = group.ExternalGroups.RemoveAll(key => string.Equals(key, value, StringComparison.OrdinalIgnoreCase)) > 0;
                    var wants = group.Id == groupId;
                    if (wants)
                    {
                        group.ExternalGroups.Add(value);
                    }

                    if (had != wants)
                    {
                        group.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                }

                // Whoever signed in through the service already is sorted in now, by what it named last time -
                // not only at the next sign-in.
                foreach (var (userId, named) in signedIn)
                {
                    SingleSignOn.SyncGroups(userId, provider, named, groups);
                }
            }, context.RequestAborted);
        }

        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=sso#sso-groups"));
    }

    // What the form says, with a secret left empty meaning: keep the one there is.
    private static SsoConfig SsoFormConfig(IFormCollection form, SsoConfig before) => new()
    {
        MatIdentityEnabled = IsChecked(form, "matIdentityEnabled"),
        MatIdentityAuthority = form["matIdentityAuthority"].ToString().Trim(),
        MatIdentityClientId = form["matIdentityClientId"].ToString().Trim(),
        MatIdentityClientSecret = form["matIdentityClientSecret"].ToString() is { Length: > 0 } matSecret ? matSecret : before.MatIdentityClientSecret,
        MatIdentityInternalUrl = form["matIdentityInternalUrl"].ToString().Trim(),
        EntraEnabled = IsChecked(form, "entraEnabled"),
        EntraTenantId = form["entraTenantId"].ToString().Trim(),
        EntraClientId = form["entraClientId"].ToString().Trim(),
        EntraClientSecret = form["entraClientSecret"].ToString() is { Length: > 0 } entraSecret ? entraSecret : before.EntraClientSecret,
        SsoOnly = IsChecked(form, "ssoOnly"),
        GroupNames = before.GroupNames,
    };

    private static async Task<IResult> SsoSaveAsync(HttpContext context, JsonDataStore store, HtmlViews views, SsoSettingsService sso)
    {
        var admin = await RequireAdminAsync(context, store);
        if (admin is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, admin, views);
        }

        var config = SsoFormConfig(form, sso.Load());
        if (sso.MatIdentityFixed)
        {
            // MatIdentity is set by a shell (its fields are not in the form): what the administration saved for it before stays.
            var stored = sso.Stored();
            config.MatIdentityEnabled = stored.MatIdentityEnabled;
            config.MatIdentityAuthority = stored.MatIdentityAuthority;
            config.MatIdentityClientId = stored.MatIdentityClientId;
            config.MatIdentityClientSecret = stored.MatIdentityClientSecret;
            config.MatIdentityInternalUrl = stored.MatIdentityInternalUrl;
        }

        // A service switched on without what it needs would only fail at the next sign-in: switched off instead.
        config.MatIdentityEnabled &= config.MatIdentityAuthority.Length > 0 && config.MatIdentityClientId.Length > 0;
        config.EntraEnabled &= config.EntraTenantId.Length > 0 && config.EntraClientId.Length > 0;
        sso.Save(config);
        return Results.Redirect(EmbedAwareRedirect(context, "/admin?tab=sso"));
    }

    // "Check the connection": the service's discovery document, read from where Matgate reads it - with the values in
    // the form (not yet saved). Says what the service calls itself, or why it could not be reached.
    private static async Task<IResult> SsoTestAsync(HttpContext context, JsonDataStore store, SsoSettingsService sso)
    {
        var admin = await RequireAdminAsync(context, store);
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var german = HtmlViews.Language(context) == "de";
        if (admin is null || !ValidateCsrf(context, form))
        {
            return Results.Json(new { ok = false, message = german ? "Nicht erlaubt." : "Not allowed." });
        }

        var config = SsoFormConfig(form, sso.Load());
        string address;
        if (form["provider"] == "entra")
        {
            if (config.EntraTenantId.Length == 0 || config.EntraClientId.Length == 0)
            {
                return Results.Json(new { ok = false, message = german ? "Mandanten-ID und Anwendungs-ID fehlen." : "Tenant ID and client ID are missing." });
            }

            address = $"https://login.microsoftonline.com/{Uri.EscapeDataString(config.EntraTenantId)}/v2.0/.well-known/openid-configuration";
        }
        else
        {
            if (!Uri.TryCreate(config.MatIdentityAuthority, UriKind.Absolute, out var authority) || config.MatIdentityClientId.Length == 0)
            {
                return Results.Json(new { ok = false, message = german ? "Adresse und Client-ID fehlen." : "Address and client ID are missing." });
            }

            var basis = config.MatIdentityInternalUrl.Length > 0 && Uri.TryCreate(config.MatIdentityInternalUrl, UriKind.Absolute, out var inner) ? inner : authority;
            address = basis.ToString().TrimEnd('/') + "/.well-known/openid-configuration";
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await http.GetAsync(address, context.RequestAborted);
            if (!response.IsSuccessStatusCode)
            {
                return Results.Json(new { ok = false, message = $"{(int)response.StatusCode} {response.ReasonPhrase} - {address}" });
            }

            using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.RequestAborted));
            var issuer = document.RootElement.TryGetProperty("issuer", out var value) ? value.GetString() : null;
            return Results.Json(new { ok = issuer is not null, message = issuer is null ? (german ? "Kein Anmeldedienst unter dieser Adresse." : "No sign-in service at this address.") : (german ? "Erreicht: " : "Reached: ") + issuer });
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return Results.Json(new { ok = false, message = (german ? "Nicht erreicht: " : "Not reached: ") + exception.Message });
        }
    }

    private static async Task<IResult> SsoStartAsync(string provider, HttpContext context, SsoSettings settings, ILogger<SsoSettings> logger)
    {
        var service = settings.Find(provider);
        if (service is null)
        {
            return Results.Redirect("/login");
        }

        var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
        var properties = new AuthenticationProperties { RedirectUri = "/login/sso/done?returnUrl=" + Uri.EscapeDataString(returnUrl) };
        properties.Items["provider"] = service.Key;
        try
        {
            await context.ChallengeAsync(service.Key, properties);
            return Results.Empty;
        }
        catch (Exception exception) when (!context.Response.HasStarted && exception is InvalidOperationException or HttpRequestException or IOException or TaskCanceledException)
        {
            // The service cannot be reached (its discovery document): back to the sign-in page with its password form and a word -
            // with the sign-in going straight on to MatIdentity, an error page would leave nobody a way in.
            logger.LogWarning(exception, "Sign-in through {Provider}: the service cannot be reached", service.Key);
            return Results.Redirect("/login?sso=unreachable&returnUrl=" + Uri.EscapeDataString(returnUrl));
        }
    }

    private static async Task<IResult> SsoDoneAsync(
        HttpContext context,
        JsonDataStore store,
        PasswordHasher hasher,
        IDataProtectionProvider protection,
        GuacamoleConfigWriter configWriter,
        SsoSettings settings,
        ILogger<SsoSettings> logger)
    {
        var result = await context.AuthenticateAsync(SingleSignOn.ExternalScheme);
        await context.SignOutAsync(SingleSignOn.ExternalScheme);
        var provider = result.Properties?.Items.TryGetValue("provider", out var key) == true ? key : null;
        if (!result.Succeeded || result.Principal is null || settings.Find(provider) is null
            || SingleSignOn.Read(provider!, result.Principal) is not { } identity)
        {
            return Results.Redirect("/login?sso=failed");
        }

        var returnUrl = NormalizeReturnUrl(context.Request.Query["returnUrl"].ToString());
        var users = await store.GetUsersAsync(context.RequestAborted);
        var user = users.FirstOrDefault(candidate => candidate.ExternalLogins.Any(login => login.Provider == identity.Provider && login.Subject == identity.Subject));

        if (user is null && identity.Email.Length > 0
            && users.FirstOrDefault(candidate => string.Equals(candidate.Email, identity.Email, StringComparison.OrdinalIgnoreCase)) is { } existing
            && existing.PasswordHash.Length > 0)
        {
            // A user with this address exists already. The address alone does not prove that it is the same
            // person: whoever signs in with its password once links the two.
            AppendSsoLink(context, protection, identity, existing.Id);
            logger.LogInformation("Sign-in through {Provider}: an account with that address exists, waiting for its password to link", identity.Provider);
            return Results.Redirect("/login?link=1&returnUrl=" + Uri.EscapeDataString(returnUrl));
        }

        if (user is null)
        {
            var now = DateTimeOffset.UtcNow;
            var created = new MatgateUser
            {
                Email = identity.Email,
                DisplayName = identity.Name.Length > 0 ? identity.Name : identity.UserName,
                // No password of its own: this user signs in through the service.
                PasswordHash = "",
                GuacamolePassword = hasher.GenerateSecret(),
                PreferredLanguage = HtmlViews.Language(context) == "de" ? "de" : "en",
                RememberLoginByDefault = true,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            await store.UpdateUsersAsync(all =>
            {
                created.UserName = SingleSignOn.NewUserName(identity, name => all.Any(other => string.Equals(other.UserName, name, StringComparison.OrdinalIgnoreCase)));
                if (identity.Email.Length > 0 && all.Any(other => string.Equals(other.Email, identity.Email, StringComparison.OrdinalIgnoreCase)))
                {
                    created.Email = "";
                }

                all.Add(created);
            }, context.RequestAborted);
            user = created;
            logger.LogInformation("Sign-in through {Provider}: made the user {User}", identity.Provider, created.UserName);
        }

        if (!user.IsEnabled)
        {
            return Results.Redirect("/login?sso=disabled");
        }

        await RecordExternalLoginAsync(store, user.Id, identity, BoundByShell(context, identity), context.RequestAborted);
        await configWriter.SynchronizeAsync(context.RequestAborted);
        var fresh = await store.FindUserByIdAsync(user.Id, context.RequestAborted) ?? user;
        // The service vouches for the person; a second factor is the service's business. The session remembers where it came from
        // (SsoSessions): MatIdentity can end it, and its sign-out ends MatIdentity's too.
        var sso = new SsoSignIn(identity.Provider, identity.Subject, result.Principal.FindFirst("sid")?.Value, result.Properties?.GetTokenValue(SingleSignOn.IdTokenName), BoundByShell(context, identity));
        return await CompleteSignInAsync(context, fresh, hasher, returnUrl, sso);
    }

    // The account linked (or its last sign-in noted), and the user put into and out of the groups linked to what
    // the service named.
    // A sign-in through MatIdentity bound by a shell (MatOS): its role counts (SingleSignOn.AdminAfterSignIn) and its session is capped (SsoSessions).
    private static bool BoundByShell(HttpContext context, ExternalIdentity identity) =>
        identity.Provider == SsoProvider.MatIdentity && context.RequestServices.GetRequiredService<SsoSettingsService>().MatIdentityFixed;

    private static async Task RecordExternalLoginAsync(JsonDataStore store, Guid userId, ExternalIdentity identity, bool followRole, CancellationToken cancellationToken)
    {
        await store.UpdateUsersAsync(all =>
        {
            if (all.FirstOrDefault(candidate => candidate.Id == userId) is not { } user)
            {
                return;
            }

            var login = user.ExternalLogins.FirstOrDefault(candidate => candidate.Provider == identity.Provider && candidate.Subject == identity.Subject);
            if (login is null)
            {
                login = new ExternalLogin { Provider = identity.Provider, Subject = identity.Subject };
                user.ExternalLogins.Add(login);
            }

            login.Issuer = identity.Issuer;
            login.Email = identity.Email;
            login.LastSignInAt = DateTimeOffset.UtcNow;
            // MatIdentity decides the role when MatOS bound it (the person who installed Matgate is its administrator): followed at every sign-in.
            user.IsAdmin = SingleSignOn.AdminAfterSignIn(user, identity.Role, all, followRole);
            // More groups than the service sent: the list from before stays, and so do the memberships.
            login.LastGroupsIncomplete = identity.GroupsIncomplete;
            if (!identity.GroupsIncomplete)
            {
                login.LastGroups = [.. identity.Groups];
            }
        }, cancellationToken);
        if (identity.GroupsIncomplete)
        {
            return;
        }

        await store.UpdateGroupsAsync(groups => SingleSignOn.SyncGroups(userId, identity.Provider, identity.Groups, groups), cancellationToken);
    }

    private sealed record SsoLink(Guid UserId, string Provider, string Issuer, string Subject, string Email, bool EmailVerified, string Name, string UserName, List<string> Groups, DateTimeOffset Expires, bool GroupsIncomplete = false, string Role = "");

    private static IDataProtector SsoLinkProtector(IDataProtectionProvider protection) => protection.CreateProtector("Matgate.SsoLink.v1");

    private static void AppendSsoLink(HttpContext context, IDataProtectionProvider protection, ExternalIdentity identity, Guid userId)
    {
        var link = new SsoLink(userId, identity.Provider, identity.Issuer, identity.Subject, identity.Email, identity.EmailVerified, identity.Name, identity.UserName, [.. identity.Groups], DateTimeOffset.UtcNow.AddMinutes(10), identity.GroupsIncomplete, identity.Role);
        context.Response.Cookies.Append(SsoLinkCookie, SsoLinkProtector(protection).Protect(JsonSerializer.Serialize(link)), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            Expires = link.Expires,
        });
    }

    // The account waiting to be linked, when the one who just proved a password is the user it waits for.
    private static async Task LinkPendingSsoAsync(HttpContext context, MatgateUser user, JsonDataStore store)
    {
        var raw = context.Request.Cookies[SsoLinkCookie];
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        context.Response.Cookies.Delete(SsoLinkCookie);
        SsoLink? link;
        try
        {
            var protection = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
            link = JsonSerializer.Deserialize<SsoLink>(SsoLinkProtector(protection).Unprotect(raw));
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return;
        }

        if (link is null || link.UserId != user.Id || link.Expires < DateTimeOffset.UtcNow)
        {
            return;
        }

        var identity = new ExternalIdentity(link.Provider, link.Issuer, link.Subject, link.Email, link.EmailVerified, link.Name, link.UserName, link.Groups, link.GroupsIncomplete, link.Role ?? "");
        await RecordExternalLoginAsync(store, user.Id, identity, BoundByShell(context, identity), context.RequestAborted);
    }

    // The account of a service taken off a user (the user page): from then on that account no longer signs in as
    // this user. A user without a password of its own then cannot sign in at all until it gets one.
    private static async Task<IResult> UnlinkExternalLoginAsync(Guid id, HttpContext context, JsonDataStore store, HtmlViews views)
    {
        var admin = await RequireAdminAsync(context, store);
        if (admin is null)
        {
            return Results.Redirect("/forbidden");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!ValidateCsrf(context, form))
        {
            return BadRequest(context, admin, views);
        }

        var provider = form["provider"].ToString();
        var subject = form["subject"].ToString();
        await store.UpdateUsersAsync(all =>
        {
            all.FirstOrDefault(candidate => candidate.Id == id)?.ExternalLogins.RemoveAll(login => login.Provider == provider && login.Subject == subject);
        }, context.RequestAborted);
        return Results.Redirect(EmbedAwareRedirect(context, $"/admin/users/{id}"));
    }
}
