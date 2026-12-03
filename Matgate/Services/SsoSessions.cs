using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Matgate.Services;

// The Matgate sessions that came from a sign-in service (SingleSignOn), and what ends them before their time. MatIdentity decides who may
// use Matgate and with which role (MatDesign docs/PLATFORM.md "Sign-in with MatIdentity"); a password session of Matgate's own knows
// nothing of that. So a session from a service:
//   - lasts at most Lifetime and does not slide - then the next request goes through the sign-in again, which with MatIdentity set by a
//     shell happens without a word, and reads the person's access and role anew;
//   - ends at once when MatIdentity says so through its back-channel logout (POST /signout-backchannel: a session by its "sid", or
//     every session of a person by "sub").
// What was ended is kept in sso-sessions.json, so a restart does not bring an ended session back; entries older than Lifetime go, the
// sessions they ended are over by then anyway.
public sealed class SsoSessions
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    // The claims of the cookie of such a session.
    public const string ProviderClaim = "mg_sso";
    public const string SubjectClaim = "mg_sub";
    public const string SessionClaim = "mg_sid";
    public const string IssuedClaim = "mg_iat";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly ILogger<SsoSessions> _logger;
    private readonly object _gate = new();
    private State _state;

    public SsoSessions(JsonDataStore store, ILogger<SsoSessions> logger, TimeProvider? time = null)
    {
        _path = Path.Combine(store.DataDirectory, "sso-sessions.json");
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _state = Load();
    }

    // The claims a session from a service carries: who it is at the service, its session there, and when it began.
    public IEnumerable<Claim> ClaimsFor(string provider, string subject, string? sessionId)
    {
        yield return new Claim(ProviderClaim, provider);
        yield return new Claim(SubjectClaim, subject);
        if (!string.IsNullOrEmpty(sessionId))
        {
            yield return new Claim(SessionClaim, sessionId);
        }

        yield return new Claim(IssuedClaim, _time.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // MatIdentity ended a session (sid) or every session of a person (subject alone).
    public void End(string provider, string? subject, string? sessionId)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(sessionId))
            {
                _state.EndedSessions[provider + ":" + sessionId] = now;
            }
            else if (!string.IsNullOrEmpty(subject))
            {
                _state.SignedOut[provider + ":" + subject] = now;
            }
            else
            {
                return;
            }

            Prune(now);
            Save();
        }
    }

    // Whether the session of this cookie still holds. A cookie without the claims is a password session of Matgate's own: it does.
    public bool Holds(ClaimsPrincipal principal)
    {
        var provider = principal.FindFirst(ProviderClaim)?.Value;
        if (string.IsNullOrEmpty(provider))
        {
            return true;
        }

        if (!long.TryParse(principal.FindFirst(IssuedClaim)?.Value, out var issuedSeconds))
        {
            return false;
        }

        var issued = DateTimeOffset.FromUnixTimeSeconds(issuedSeconds);
        if (_time.GetUtcNow() - issued > Lifetime)
        {
            return false;
        }

        var subject = principal.FindFirst(SubjectClaim)?.Value ?? "";
        var session = principal.FindFirst(SessionClaim)?.Value;
        lock (_gate)
        {
            if (session is not null && _state.EndedSessions.ContainsKey(provider + ":" + session))
            {
                return false;
            }

            // Signed out everywhere after this session began. (A second, not a tick: the claim keeps whole seconds.)
            return !(_state.SignedOut.TryGetValue(provider + ":" + subject, out var signedOut) && signedOut.ToUnixTimeSeconds() >= issuedSeconds);
        }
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

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _state.EndedSessions.Where(entry => now - entry.Value > Lifetime).Select(entry => entry.Key).ToList())
        {
            _state.EndedSessions.Remove(key);
        }

        foreach (var key in _state.SignedOut.Where(entry => now - entry.Value > Lifetime).Select(entry => entry.Key).ToList())
        {
            _state.SignedOut.Remove(key);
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

    private sealed class State
    {
        public Dictionary<string, DateTimeOffset> EndedSessions { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, DateTimeOffset> SignedOut { get; set; } = new(StringComparer.Ordinal);
    }
}
