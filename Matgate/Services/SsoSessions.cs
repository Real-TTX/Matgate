using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Matgate.Services;

// The Matgate sessions that came from a sign-in service (SingleSignOn), and what ends them before their time. MatIdentity decides who may
// use Matgate and with which role (MatDesign docs/PLATFORM.md "Sign-in with MatIdentity"); a password session of Matgate's own knows
// nothing of that. So a session from a service:
//   - ends at once when MatIdentity says so through its back-channel logout (POST /signout-backchannel: a session by its "sid", or every
//     session of a person by "sub") - its next request is nobody's, and its live connections (WebSockets: terminals, remote screens)
//     close at once (Track);
//   - when MatIdentity was bound by a shell (MatOS: MATIDENTITY_* set, SsoSettingsService.MatIdentityFixed) also lasts at most Lifetime
//     and does not slide: then the next request goes through the sign-in again - without a word, the sign-in page goes straight on to
//     MatIdentity there - and reads the person's access and role anew; its live connections close at that moment too. A service set up
//     by hand keeps the cookie's own time (30 days, sliding), as before: without the shell nothing signs the person in again unasked.
// What was ended is kept in sso-sessions.json for Retention, so a restart does not bring an ended session back; so is which user each
// session (by sid) signed in, so a logout by sid after a restart still names the user.
public sealed class SsoSessions
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    // Longer than any cookie lives without being used (30 days, sliding) and then some: an ended session never comes back.
    public static readonly TimeSpan Retention = TimeSpan.FromDays(400);

    // How many sign-ins by sid are remembered with their user.
    private const int MaxSessionUsers = 5000;

    // The claims of the cookie of such a session. Every one of them is carried over when the cookie is issued anew (EndpointMapping
    // ReissueCookieAsync): a session that loses them is a password session to everything here.
    public const string ProviderClaim = "mg_sso";
    public const string SubjectClaim = "mg_sub";
    public const string SessionClaim = "mg_sid";
    public const string IssuedClaim = "mg_iat";
    public const string CappedClaim = "mg_cap";

    public static readonly IReadOnlyList<string> Claims = [ProviderClaim, SubjectClaim, SessionClaim, IssuedClaim, CappedClaim];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly ILogger<SsoSessions> _logger;
    private readonly object _gate = new();
    private readonly List<Tracked> _live = [];
    private State _state;

    public SsoSessions(JsonDataStore store, ILogger<SsoSessions> logger, TimeProvider? time = null)
    {
        _path = Path.Combine(store.DataDirectory, "sso-sessions.json");
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _state = Load();
    }

    // The claims a session from a service carries: who it is at the service, its session there, when it began, and whether it lasts at
    // most Lifetime (capped). The user is remembered with the session, so ending the session can end what the user left running.
    public IEnumerable<Claim> ClaimsFor(string provider, string subject, string? sessionId, Guid userId, bool capped)
    {
        var now = _time.GetUtcNow();
        if (!string.IsNullOrEmpty(sessionId))
        {
            // Kept with the ended sessions, so a logout by sid after a restart still names the user (its websites end with it).
            lock (_gate)
            {
                _state.SessionUsers[provider + ":" + sessionId] = new SessionUser { UserId = userId, Seen = now };
                Prune(now);
                Save();
            }
        }

        var claims = new List<Claim> { new(ProviderClaim, provider), new(SubjectClaim, subject) };
        if (!string.IsNullOrEmpty(sessionId))
        {
            claims.Add(new Claim(SessionClaim, sessionId));
        }

        claims.Add(new Claim(IssuedClaim, now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (capped)
        {
            claims.Add(new Claim(CappedClaim, "1"));
        }

        return claims;
    }

    // MatIdentity ended a session (sid) or every session of a person (subject alone). The live connections of what ended close now;
    // the answer names the users whose session ended as far as known here (by sid; the live connections), for what is theirs alone (websites).
    public IReadOnlySet<Guid> End(string provider, string? subject, string? sessionId)
    {
        var now = _time.GetUtcNow();
        var users = new HashSet<Guid>();
        List<Tracked> close;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(sessionId))
            {
                _state.EndedSessions[provider + ":" + sessionId] = now;
                if (_state.SessionUsers.TryGetValue(provider + ":" + sessionId, out var known))
                {
                    users.Add(known.UserId);
                }
            }
            else if (!string.IsNullOrEmpty(subject))
            {
                _state.SignedOut[provider + ":" + subject] = now;
            }
            else
            {
                return users;
            }

            Prune(now);
            Save();
            close = _live.Where(live => !HoldsLocked(live.Principal, now)).ToList();
        }

        foreach (var live in close)
        {
            users.Add(live.UserId);
            live.Close();
        }

        return users;
    }

    // Whether the session of this cookie still holds. A cookie without the claims is a password session of Matgate's own: it does.
    public bool Holds(ClaimsPrincipal principal)
    {
        lock (_gate)
        {
            return HoldsLocked(principal, _time.GetUtcNow());
        }
    }

    // A live connection of a session from a service (a WebSocket: Program.cs tracks every one): it is closed when the session ends -
    // through MatIdentity or at the end of its Lifetime - not only at the next request. Dispose when the connection is over.
    public IDisposable Track(ClaimsPrincipal principal, Guid userId, Action close)
    {
        var tracked = new Tracked(this, principal, userId, close);
        var now = _time.GetUtcNow();
        bool holds;
        // One lock for the check and the adding: an End in between would otherwise miss this connection.
        lock (_gate)
        {
            holds = HoldsLocked(principal, now);
            if (holds)
            {
                _live.Add(tracked);
            }
        }

        if (!holds)
        {
            tracked.Close();
            return tracked;
        }

        if (IsCapped(principal) && IssuedAt(principal) is { } issued)
        {
            var left = issued + Lifetime - now;
            tracked.Timer = _time.CreateTimer(_ => tracked.Close(), null, left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }

        return tracked;
    }

    // The cookie's check at every request (Program.cs): an ended session is signed out, and the request goes on as nobody's.
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        if (context.Principal is null)
        {
            return;
        }

        var sessions = context.HttpContext.RequestServices.GetRequiredService<SsoSessions>();
        if (!sessions.Holds(context.Principal))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }

    // The sign-in a session left running for a browser (a held screen, an SSH shell) belongs to: the session from a service that opened or
    // last viewed it; null for a password session. A back-channel logout ends exactly what belongs to the session (sid) or the person (sub)
    // it names - a second browser of the same person, signed in another way or with another session at MatIdentity, keeps its own.
    public sealed record Origin(string Provider, string Subject, string? Session)
    {
        public bool EndedBy(string provider, string? subject, string? session) =>
            Provider == provider && (!string.IsNullOrEmpty(session) ? Session == session : !string.IsNullOrEmpty(subject) && Subject == subject);
    }

    public static Origin? OriginOf(ClaimsPrincipal principal) =>
        principal.FindFirst(ProviderClaim)?.Value is { Length: > 0 } provider
            ? new Origin(provider, principal.FindFirst(SubjectClaim)?.Value ?? "", principal.FindFirst(SessionClaim)?.Value)
            : null;

    public static bool IsCapped(ClaimsPrincipal principal) => principal.FindFirst(CappedClaim)?.Value == "1";

    // When a capped session ends (its Lifetime after it began); null for every other session.
    public static DateTimeOffset? CapEnd(ClaimsPrincipal principal) => IsCapped(principal) && IssuedAt(principal) is { } issued ? issued + Lifetime : null;

    private static DateTimeOffset? IssuedAt(ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirst(IssuedClaim)?.Value, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    private bool HoldsLocked(ClaimsPrincipal principal, DateTimeOffset now)
    {
        var provider = principal.FindFirst(ProviderClaim)?.Value;
        if (string.IsNullOrEmpty(provider))
        {
            return true;
        }

        if (IssuedAt(principal) is not { } issued)
        {
            return false;
        }

        if (IsCapped(principal) && now - issued > Lifetime)
        {
            return false;
        }

        var subject = principal.FindFirst(SubjectClaim)?.Value ?? "";
        var session = principal.FindFirst(SessionClaim)?.Value;
        if (session is not null && _state.EndedSessions.ContainsKey(provider + ":" + session))
        {
            return false;
        }

        // Signed out everywhere after this session began. (A second, not a tick: the claim keeps whole seconds.)
        return !(_state.SignedOut.TryGetValue(provider + ":" + subject, out var signedOut) && signedOut.ToUnixTimeSeconds() >= issued.ToUnixTimeSeconds());
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _state.EndedSessions.Where(entry => now - entry.Value > Retention).Select(entry => entry.Key).ToList())
        {
            _state.EndedSessions.Remove(key);
        }

        foreach (var key in _state.SignedOut.Where(entry => now - entry.Value > Retention).Select(entry => entry.Key).ToList())
        {
            _state.SignedOut.Remove(key);
        }

        foreach (var key in _state.SessionUsers.Where(entry => now - entry.Value.Seen > Retention).Select(entry => entry.Key).ToList())
        {
            _state.SessionUsers.Remove(key);
        }

        // Not without end either: the newest MaxSessionUsers sign-ins are enough to name a user.
        foreach (var key in _state.SessionUsers.OrderByDescending(entry => entry.Value.Seen).Skip(MaxSessionUsers).Select(entry => entry.Key).ToList())
        {
            _state.SessionUsers.Remove(key);
        }
    }

    private void Forget(Tracked tracked)
    {
        lock (_gate)
        {
            _live.Remove(tracked);
        }
    }

    private State Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), JsonOptions) ?? new State();
                return new State
                {
                    EndedSessions = new(state.EndedSessions ?? [], StringComparer.Ordinal),
                    SignedOut = new(state.SignedOut ?? [], StringComparer.Ordinal),
                    SessionUsers = new(state.SessionUsers ?? [], StringComparer.Ordinal),
                };
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(exception, "The ended sign-in sessions could not be read; starting without them");
        }

        return new State();
    }

    private void Save()
    {
        try
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Kept in memory still: it holds until a restart.
            _logger.LogWarning(exception, "The ended sign-in sessions could not be saved");
        }
    }

    private sealed class Tracked(SsoSessions owner, ClaimsPrincipal principal, Guid userId, Action close) : IDisposable
    {
        private int _closed;

        public ClaimsPrincipal Principal { get; } = principal;

        public Guid UserId { get; } = userId;

        public ITimer? Timer { get; set; }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                close();
            }
        }

        public void Dispose()
        {
            Timer?.Dispose();
            owner.Forget(this);
        }
    }

    private sealed class State
    {
        public Dictionary<string, DateTimeOffset> EndedSessions { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, DateTimeOffset> SignedOut { get; set; } = new(StringComparer.Ordinal);

        // Which user a session (provider:sid) signed in, for a logout by sid.
        public Dictionary<string, SessionUser> SessionUsers { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class SessionUser
    {
        public Guid UserId { get; set; }

        public DateTimeOffset Seen { get; set; }
    }
}
