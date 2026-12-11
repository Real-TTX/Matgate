using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Mat.Desk.Server;

// The devices apps were allowed on (kept in the IDeskStore) and the sign-ins under way. An app signs in the way a
// desktop app does with OAuth: it opens /app/authorize in the browser, the user signs in as always (password, second
// factor, MatIdentity, Entra) and allows the device; the server sends a one-time code back to the app's own address on
// this computer (127.0.0.1), and the app trades it - together with the secret only it knows (PKCE) - for its token.
// Every request of the app reads the device by the token's hash, so the list is kept in memory.
public sealed class AppDeviceStore
{
    public const int MaxNameLength = 80;

    public const string TokenPrefix = "mgd_";

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private readonly IDeskStore _store;
    private readonly ConcurrentDictionary<string, PendingCode> _codes = new(StringComparer.Ordinal);
    private List<AppDevice> _devices;

    public AppDeviceStore(IDeskStore store)
    {
        _store = store;
        _devices = [.. store.LoadAppDevices()];
    }

    // A sign-in the user allowed, waiting for the app to trade its code.
    public sealed record PendingCode(Guid UserId, string App, string DeviceName, string RedirectUri, string CodeChallenge, DateTimeOffset Expires);

    // What the app gets for its code.
    public sealed record IssuedToken(AppDevice Device, string Token);

    public IReadOnlyList<AppDevice> ForUser(Guid userId)
    {
        lock (_gate)
        {
            return [.. _devices.Where(device => device.UserId == userId).OrderByDescending(device => device.LastUsedAt ?? device.CreatedAt)];
        }
    }

    // The device of a token, or null.
    public AppDevice? FindByToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Hash(token);
        lock (_gate)
        {
            return _devices.FirstOrDefault(device => CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(device.TokenHash), Encoding.ASCII.GetBytes(hash)));
        }
    }

    // The user allowed the device: a one-time code for the app.
    public string CreateCode(Guid userId, string app, string deviceName, string redirectUri, string codeChallenge, DateTimeOffset now)
    {
        foreach (var expired in _codes.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToList())
        {
            _codes.TryRemove(expired, out _);
        }

        var code = Base64Url(RandomNumberGenerator.GetBytes(32));
        _codes[code] = new PendingCode(userId, app, CleanName(deviceName), redirectUri, codeChallenge, now + CodeLifetime);
        return code;
    }

    // The app trades its code (once) and proves with the verifier that it is the one that asked. Null: no such code,
    // used already, run out, another address, or the wrong verifier - the app learns no more than that.
    public PendingCode? RedeemCode(string? code, string? codeVerifier, string? redirectUri, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(code) || !_codes.TryRemove(code, out var pending))
        {
            return null;
        }

        if (pending.Expires <= now
            || !string.Equals(pending.RedirectUri, redirectUri, StringComparison.Ordinal)
            || !PkceMatches(pending.CodeChallenge, codeVerifier))
        {
            return null;
        }

        return pending;
    }

    // A device sign-in (RFC 8628, the way the Mat apps on a phone sign in): the app asks for a pair of codes, shows the short one and opens the
    // address of the approval page; the user signs in in the browser as always, sees the code there and allows the device; the app, asking every
    // few seconds with the long code, then gets its token - once. Nothing is sent back to an address, so it works where an app cannot receive a
    // redirect (iOS, a TV). Only the hash of the long code is kept; the short one only has to be unique while it lives.
    public static readonly TimeSpan DeviceSignInLifetime = TimeSpan.FromMinutes(10);

    public const int DeviceSignInInterval = 5;

    public const int MaxDeviceSignIns = 1000;

    private const string UserCodeLetters = "ABCDEFGHJKMNPQRSTUVWXYZ";

    private readonly ConcurrentDictionary<string, DeviceSignIn> _signIns = new(StringComparer.Ordinal);

    public enum DeviceSignInState
    {
        Pending,
        Allowed,
        Denied,
    }

    // A device sign-in under way: who asked (the app and the name of the device) and, once answered, the answer and who gave it.
    public sealed class DeviceSignIn
    {
        public required string DeviceCodeHash { get; init; }

        public required string UserCode { get; init; }

        public required string App { get; init; }

        public required string DeviceName { get; init; }

        public required DateTimeOffset Expires { get; init; }

        // When and from which address the app asked - shown on the approval page, so a sign-in someone else started stands out.
        public DateTimeOffset StartedAt { get; init; }

        public string StartAddress { get; init; } = "";

        public DeviceSignInState State { get; set; }

        public Guid? UserId { get; set; }
    }

    // What the app hears when it asks with its long code.
    public enum DevicePollResult
    {
        Pending,
        Denied,
        Expired,
        Allowed,
    }

    public sealed record DeviceSignInStart(string DeviceCode, string UserCode, DateTimeOffset Expires);

    // A new device sign-in; null when too many are under way (someone is asking far too often).
    public DeviceSignInStart? StartDeviceSignIn(string app, string deviceName, DateTimeOffset now, string address = "")
    {
        SweepDeviceSignIns(now);
        if (_signIns.Count >= MaxDeviceSignIns)
        {
            return null;
        }

        var deviceCode = Base64Url(RandomNumberGenerator.GetBytes(32));
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var userCode = NewUserCode();
            if (_signIns.Values.Any(signIn => signIn.UserCode == userCode))
            {
                continue;
            }

            var signIn = new DeviceSignIn
            {
                DeviceCodeHash = Hash(deviceCode),
                UserCode = userCode,
                App = app,
                DeviceName = CleanName(deviceName),
                Expires = now + DeviceSignInLifetime,
                StartedAt = now,
                StartAddress = address.Length > 64 ? address[..64] : address,
            };
            if (_signIns.TryAdd(signIn.DeviceCodeHash, signIn))
            {
                return new DeviceSignInStart(deviceCode, userCode, signIn.Expires);
            }
        }

        return null;
    }

    // The sign-in of a short code as the user typed it (any case, with or without the dash), while it is still open; null for none.
    public DeviceSignIn? FindDeviceSignIn(string? userCode, DateTimeOffset now)
    {
        var code = NormalizeUserCode(userCode);
        if (code is null)
        {
            return null;
        }

        return _signIns.Values.FirstOrDefault(signIn => signIn.UserCode == code && signIn.Expires > now && signIn.State == DeviceSignInState.Pending);
    }

    // The user's answer to a short code. False: no such sign-in open (wrong, run out or answered already).
    public bool AnswerDeviceSignIn(string? userCode, Guid userId, bool allow, DateTimeOffset now)
    {
        var signIn = FindDeviceSignIn(userCode, now);
        if (signIn is null)
        {
            return false;
        }

        lock (signIn)
        {
            if (signIn.State != DeviceSignInState.Pending)
            {
                return false;
            }

            signIn.UserId = userId;
            signIn.State = allow ? DeviceSignInState.Allowed : DeviceSignInState.Denied;
        }

        return true;
    }

    // The app asks with its long code. Allowed comes exactly once, with what AddDevice needs; after that the code is gone (Expired).
    public (DevicePollResult Result, PendingCode? Pending) PollDeviceSignIn(string? deviceCode, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 200 || !_signIns.TryGetValue(Hash(deviceCode), out var signIn))
        {
            return (DevicePollResult.Expired, null);
        }

        if (signIn.Expires <= now)
        {
            _signIns.TryRemove(signIn.DeviceCodeHash, out _);
            return (DevicePollResult.Expired, null);
        }

        switch (signIn.State)
        {
            case DeviceSignInState.Pending:
                return (DevicePollResult.Pending, null);
            case DeviceSignInState.Denied:
                _signIns.TryRemove(signIn.DeviceCodeHash, out _);
                return (DevicePollResult.Denied, null);
        }

        // Allowed: whoever removes it gets it - two polls at once cannot both get a token.
        if (!_signIns.TryRemove(new KeyValuePair<string, DeviceSignIn>(signIn.DeviceCodeHash, signIn)) || signIn.UserId is not { } userId)
        {
            return (DevicePollResult.Expired, null);
        }

        return (DevicePollResult.Allowed, new PendingCode(userId, signIn.App, signIn.DeviceName, "", "", signIn.Expires));
    }

    // "ABCD-1234" as the user may type it: "abcd1234", " abcd-1234 " - null when it cannot be one.
    public static string? NormalizeUserCode(string? value)
    {
        var plain = new string((value ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        if (plain.Length != 8 || !plain[..4].All(character => UserCodeLetters.Contains(character)) || !plain[4..].All(char.IsAsciiDigit))
        {
            return null;
        }

        return plain[..4] + "-" + plain[4..];
    }

    private static string NewUserCode()
    {
        var letters = new string(Enumerable.Range(0, 4).Select(_ => UserCodeLetters[RandomNumberGenerator.GetInt32(UserCodeLetters.Length)]).ToArray());
        var digits = RandomNumberGenerator.GetInt32(10000).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        return letters + "-" + digits;
    }

    private void SweepDeviceSignIns(DateTimeOffset now)
    {
        foreach (var expired in _signIns.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToList())
        {
            _signIns.TryRemove(expired, out _);
        }
    }

    // replaceSameName: a device signing in again under the same name (the phone after a reinstall) takes the place of its earlier sign-in, so the
    // list does not fill with tokens nobody holds any more.
    public IssuedToken AddDevice(PendingCode pending, string address, DateTimeOffset now, bool replaceSameName = false)
    {
        var token = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var device = new AppDevice
        {
            UserId = pending.UserId,
            App = pending.App,
            Name = pending.DeviceName,
            TokenHash = Hash(token),
            CreatedAt = now,
            LastUsedAt = now,
            LastAddress = address,
        };
        lock (_gate)
        {
            if (replaceSameName)
            {
                _devices.RemoveAll(earlier => earlier.UserId == pending.UserId && earlier.App == pending.App
                    && string.Equals(earlier.Name, pending.DeviceName, StringComparison.Ordinal));
            }

            _devices.Add(device);
            Save();
        }

        return new IssuedToken(device, token);
    }

    // Notes the use - at most once a minute per device, so a busy app does not write the file all the time.
    public void Touch(AppDevice device, string address, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (device.LastUsedAt is { } last && now - last < TimeSpan.FromMinutes(1) && device.LastAddress == address)
            {
                return;
            }

            device.LastUsedAt = now;
            device.LastAddress = address;
            Save();
        }
    }

    // Removes a device of this user. False: there is none with this id (or it is someone else's).
    public bool Remove(Guid userId, Guid deviceId)
    {
        lock (_gate)
        {
            var removed = _devices.RemoveAll(device => device.Id == deviceId && device.UserId == userId) > 0;
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    // Every device of a user (the user was deleted).
    public void RemoveUser(Guid userId)
    {
        lock (_gate)
        {
            if (_devices.RemoveAll(device => device.UserId == userId) > 0)
            {
                Save();
            }
        }
    }

    // The address an app may be sent back to: its own on this computer, plain http on a loopback address with a port
    // (RFC 8252 7.3). Anything else could hand the code to someone else.
    public static bool IsLoopbackRedirect(string? redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp
            || uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        return uri.Host is "127.0.0.1" or "[::1]" or "localhost";
    }

    // S256 only: the challenge is base64url(SHA-256(verifier)); a verifier has 43 to 128 characters (RFC 7636 4.1).
    public static bool PkceMatches(string challenge, string? verifier)
    {
        if (verifier is null || verifier.Length is < 43 or > 128 || verifier.Any(character => !IsUnreserved(character)))
        {
            return false;
        }

        var computed = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    public static bool IsValidChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    // A device's name as it is stored: no control characters, nothing around it, not endlessly long.
    public static string CleanName(string? value)
    {
        var name = new string((value ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (name.Length > MaxNameLength)
        {
            name = name[..MaxNameLength].Trim();
        }

        return name.Length == 0 ? "?" : name;
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsUnreserved(char character) => char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~';

    private void Save() => _store.SaveAppDevices([.. _devices]);
}
