using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;

namespace Matgate.Services;

// A host that registered itself with POST /api/desk/quick: QuickDesk, or ThixDesk sharing "this PC". Lives in memory only - its id
// is good as long as it is connected and for two minutes after (a restart of Matgate loses it; the host asks for a new one).
public sealed class QuickHost
{
    internal QuickHost(string deskId, string tokenHash, string name, string os, string version, string address, DeskInvite? invite, DateTimeOffset now)
    {
        DeskId = deskId;
        TokenHash = tokenHash;
        Name = name;
        Os = os;
        Version = version;
        Address = address;
        Invite = invite?.Code;
        InviteOwnerId = invite?.UserId;
        Created = now;
        LastSeen = now;
    }

    public string DeskId { get; }

    internal string TokenHash { get; }

    public string Name { get; }

    public string Os { get; }

    public string Version { get; }

    // Where it registered from, for the log.
    public string Address { get; }

    // The invitation it started with, and whose it is (the supporter who made it).
    public string? Invite { get; }

    public Guid? InviteOwnerId { get; }

    public DateTimeOffset Created { get; }

    // Set while a socket is open; when the socket ends, the time the id has left starts.
    public AgentLink? Link { get; internal set; }

    public DateTimeOffset LastSeen { get; internal set; }

    public DateTimeOffset? Connected { get; internal set; }

    public bool IsConnected => Link is { IsOpen: true };
}

// The desk side of Matgate: the ids of hosts, the invitations, who may see what. In memory for hosts (they come and go), in files for what
// has to outlive a restart: the invitations (desk-invites.json, seven days) and the fixed ids of installed devices (desk-devices.json).
// Time and the source of the ids are parameters so that a test sets them.
public sealed class DeskRegistry
{
    // An id without a socket lives this long (a host that reconnects keeps its id).
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    public const int MaxNoteLength = 80;

    // Hosts that live at once (connected or within their two minutes). Ids are cheap to ask for, so something has to stop a flood from many addresses.
    public const int MaxHosts = 5000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _invitesPath;
    private readonly string _devicesPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _newId;
    private readonly Dictionary<string, QuickHost> _hosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QuickHost> _byToken = new(StringComparer.Ordinal);
    private readonly HashSet<string> _watched = new(StringComparer.Ordinal);
    private List<DeskInvite> _invites;
    private Dictionary<Guid, string> _devices;

    public DeskRegistry(JsonDataStore store)
        : this(store.DataDirectory)
    {
    }

    public DeskRegistry(string dataDirectory, Func<DateTimeOffset>? clock = null, Func<string>? newId = null)
    {
        _invitesPath = Path.Combine(dataDirectory, "desk-invites.json");
        _devicesPath = Path.Combine(dataDirectory, "desk-devices.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _newId = newId ?? RandomId;
        _invites = Read<List<DeskInvite>>(_invitesPath) ?? [];
        _devices = Read<Dictionary<Guid, string>>(_devicesPath) ?? [];
    }

    // Why a host got no id.
    public enum RegisterProblem
    {
        None,
        Off,
        InviteRequired,
        InviteUnknown,
        Full,
    }

    public sealed record Registration(QuickHost? Host, string? Token, RegisterProblem Problem);

    // A host asks for an id. "mode" is the server's setting; an invitation must be one of a supporter and still count.
    public Registration Register(QuickRequest request, string mode, string address)
    {
        if (mode == DeskApi.QuickOff)
        {
            return new Registration(null, null, RegisterProblem.Off);
        }

        var code = NormalizeInvite(request.Invite);
        lock (_gate)
        {
            var now = _clock();
            Sweep(now);
            if (_hosts.Count >= MaxHosts)
            {
                return new Registration(null, null, RegisterProblem.Full);
            }

            DeskInvite? invite = null;
            if (code.Length > 0)
            {
                invite = _invites.FirstOrDefault(candidate => candidate.Expires > now && candidate.Code == code);
                if (invite is null)
                {
                    return new Registration(null, null, RegisterProblem.InviteUnknown);
                }
            }
            else if (mode == DeskApi.QuickInvite)
            {
                return new Registration(null, null, RegisterProblem.InviteRequired);
            }

            var token = DeskApi.QuickTokenPrefix + AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
            var host = new QuickHost(
                UniqueId(),
                AppDeviceStore.Hash(token),
                CleanText(request.Name, 60, "?"),
                CleanText(request.Os, 20, "?").ToLowerInvariant(),
                CleanText(request.Version, 30, ""),
                address,
                invite,
                now);
            _hosts[host.DeskId] = host;
            _byToken[host.TokenHash] = host;
            return new Registration(host, token, RegisterProblem.None);
        }
    }

    // The host a quick token belongs to (null: no such token, or its id has run out).
    public QuickHost? FindByToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(DeskApi.QuickTokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        lock (_gate)
        {
            Sweep(_clock());
            return _byToken.GetValueOrDefault(AppDeviceStore.Hash(token.Trim()));
        }
    }

    public QuickHost? Find(string? deskId)
    {
        if (deskId is null)
        {
            return null;
        }

        lock (_gate)
        {
            Sweep(_clock());
            return _hosts.GetValueOrDefault(deskId);
        }
    }

    // The host's socket is open: it holds its id. A second socket of the same host replaces the first.
    public void Attach(QuickHost host, AgentLink link)
    {
        AgentLink? before;
        lock (_gate)
        {
            before = host.Link;
            host.Link = link;
            host.Connected = _clock();
            host.LastSeen = host.Connected.Value;
        }

        if (before is not null && !ReferenceEquals(before, link))
        {
            before.Dispose();
        }
    }

    // The socket ended: from now on the id has two minutes left.
    public void Detach(QuickHost host, AgentLink link)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(host.Link, link))
            {
                return;
            }

            host.Link = null;
            host.LastSeen = _clock();
        }
    }

    // Drops what has run out. Run whenever the registry is asked, so nothing needs a timer.
    private void Sweep(DateTimeOffset now)
    {
        foreach (var host in _hosts.Values.Where(host => !host.IsConnected && now - host.LastSeen >= IdleLifetime).ToList())
        {
            _hosts.Remove(host.DeskId);
            _byToken.Remove(host.TokenHash);
            _watched.Remove(host.DeskId);
        }

        if (_invites.RemoveAll(invite => invite.Expires <= now) > 0)
        {
            SaveInvites();
        }
    }

    // ---- invitations

    public DeskInvite CreateInvite(Guid userId, string? note)
    {
        lock (_gate)
        {
            var now = _clock();
            Sweep(now);
            string code;
            do
            {
                code = new string(Enumerable.Range(0, DeskApi.InviteLength)
                    .Select(_ => DeskApi.InviteAlphabet[RandomNumberGenerator.GetInt32(DeskApi.InviteAlphabet.Length)]).ToArray());
            }
            while (_invites.Any(invite => invite.Code == code));

            var invite = new DeskInvite
            {
                Code = code,
                UserId = userId,
                Note = CleanText(note, MaxNoteLength, ""),
                Created = now,
                Expires = now + InviteLifetime,
            };
            _invites.Add(invite);
            SaveInvites();
            return invite;
        }
    }

    public IReadOnlyList<DeskInvite> InvitesOf(Guid userId)
    {
        lock (_gate)
        {
            Sweep(_clock());
            return [.. _invites.Where(invite => invite.UserId == userId).OrderByDescending(invite => invite.Created)];
        }
    }

    // Whether an invitation (a code as typed or taken from a download address) is known and has not run out.
    public bool IsInviteValid(string? code)
    {
        var normalized = NormalizeInvite(code);
        lock (_gate)
        {
            var now = _clock();
            return normalized.Length > 0 && _invites.Any(invite => invite.Expires > now && invite.Code == normalized);
        }
    }

    // What a person typed as a code ("k7q2", " K7Q2 ") in the form it is stored in.
    public static string NormalizeInvite(string? code) =>
        new string((code ?? "").Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();

    // ---- ids of installed devices

    // The fixed id of an installed device (an agent that Matgate knows as a connection): made when first asked, kept in a file.
    public string DeviceId(Guid serverId)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(serverId, out var id))
            {
                return id;
            }

            Sweep(_clock());
            id = UniqueId();
            _devices[serverId] = id;
            SaveDevices();
            return id;
        }
    }

    // The connection an id belongs to, when it is a device's.
    public Guid? DeviceOf(string? deskId)
    {
        if (deskId is null)
        {
            return null;
        }

        lock (_gate)
        {
            return _devices.Where(pair => pair.Value == deskId).Select(pair => (Guid?)pair.Key).FirstOrDefault();
        }
    }

    // A device that is no longer a connection loses its id.
    public void ForgetDevice(Guid serverId)
    {
        lock (_gate)
        {
            if (_devices.Remove(serverId))
            {
                SaveDevices();
            }
        }
    }

    // ---- who may see what

    // The hosts this user may see in their list: QuickDesk hosts with one of their own invitations (everybody's with the right to see all
    // sessions - admins have it), and installed devices they may connect to that are online right now.
    public IReadOnlyList<DeskSessionEntry> SessionsFor(MatgateUser user, IEnumerable<ServerEndpoint> servers, AgentClientPool agents)
    {
        var entries = new List<DeskSessionEntry>();
        var seeAll = SeesAll(user);
        lock (_gate)
        {
            Sweep(_clock());
            foreach (var host in _hosts.Values.Where(host => host.IsConnected))
            {
                if (seeAll || (host.InviteOwnerId == user.Id))
                {
                    entries.Add(new DeskSessionEntry(host.DeskId, host.Name, host.Os, "quick", host.Connected ?? host.Created, host.Invite, _watched.Contains(host.DeskId)));
                }
            }
        }

        foreach (var server in servers.Where(server => server.Protocol == ServerProtocol.Agent && server.IsEnabled))
        {
            if (AccessResolver.Level(user, server) < AccessLevel.Connect || agents.AttachedLink(server.Id) is not { } link)
            {
                continue;
            }

            var id = DeviceId(server.Id);
            lock (_gate)
            {
                entries.Add(new DeskSessionEntry(id, server.Name.Length > 0 ? server.Name : link.Hello.Name, OsOf(link.Hello), "device", link.Since, null, _watched.Contains(id)));
            }
        }

        return [.. entries.OrderBy(entry => entry.Kind).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static bool SeesAll(MatgateUser user) => user.IsAdmin || user.CanSeeAllDesk;

    private static string OsOf(AgentHello hello) => hello.Platform switch
    {
        { } platform when platform.StartsWith("win", StringComparison.OrdinalIgnoreCase) => "windows",
        { } platform when platform.StartsWith("osx", StringComparison.OrdinalIgnoreCase) => "macos",
        { } platform when platform.StartsWith("linux", StringComparison.OrdinalIgnoreCase) => "linux",
        _ => hello.Os.ToLowerInvariant(),
    };

    // ---- one viewer at a time

    // A viewer takes the host; false when somebody else has it. It gives it back with EndViewer.
    public bool TryBeginViewer(string deskId)
    {
        lock (_gate)
        {
            return _watched.Add(deskId);
        }
    }

    public void EndViewer(string deskId)
    {
        lock (_gate)
        {
            _watched.Remove(deskId);
        }
    }

    // ---- ids

    // Nine digits, random, the first not 0 (so that nothing shortens them), used by no live host and no device.
    private string UniqueId()
    {
        while (true)
        {
            var id = _newId();
            if (!_hosts.ContainsKey(id) && !_devices.ContainsValue(id))
            {
                return id;
            }
        }
    }

    private static string RandomId()
    {
        var digits = new char[DeskApi.IdLength];
        digits[0] = (char)('1' + RandomNumberGenerator.GetInt32(9));
        for (var index = 1; index < digits.Length; index++)
        {
            digits[index] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        return new string(digits);
    }

    private static string CleanText(string? value, int maxLength, string fallback)
    {
        var text = new string((value ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (text.Length > maxLength)
        {
            text = text[..maxLength].Trim();
        }

        return text.Length == 0 ? fallback : text;
    }

    // ---- files

    private static T? Read<T>(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) : default;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // A file that cannot be read holds nothing: invitations are made again, devices get new ids.
            return default;
        }
    }

    private void SaveInvites() => Write(_invitesPath, _invites);

    private void SaveDevices() => Write(_devicesPath, _devices);

    private static void Write<T>(string path, T value)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Kept in memory until the next restart.
        }
    }
}

// POST /api/desk/quick is open to everybody, so it is slowed: ten a minute for an address (the plan's number). A sliding window per address,
// forgotten when it has gone quiet.
public sealed class DeskQuickLimiter
{
    public const int PerMinute = 10;

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _recent = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _perMinute;

    public DeskQuickLimiter()
        : this(null)
    {
    }

    public DeskQuickLimiter(Func<DateTimeOffset>? clock)
        : this(clock, PerMinute)
    {
    }

    public DeskQuickLimiter(Func<DateTimeOffset>? clock, int perMinute)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _perMinute = perMinute;
    }

    // True: this one may go on (and counts).
    public bool TryAcquire(string address)
    {
        var now = _clock();
        var queue = _recent.GetOrAdd(address, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() >= TimeSpan.FromMinutes(1))
            {
                queue.Dequeue();
            }

            if (queue.Count >= _perMinute)
            {
                return false;
            }

            queue.Enqueue(now);
        }

        // Now and then forget the addresses that went quiet.
        if (_recent.Count > 1000)
        {
            foreach (var pair in _recent.ToList())
            {
                lock (pair.Value)
                {
                    if (pair.Value.Count == 0 || now - pair.Value.Peek() >= TimeSpan.FromMinutes(1))
                    {
                        _recent.TryRemove(pair.Key, out _);
                    }
                }
            }
        }

        return true;
    }
}

// GET /desk/quick/{invite}/{system} is open to everybody too, and it tells a known invitation from an unknown one - so every request counts, whatever the code,
// before anything is looked at: ten a minute for an address (the same number as for POST /api/desk/quick). Without it a stranger could try the four-character
// codes until one is alive, and with it sign in as that invitation's host (who then shows up for the supporter as the customer).
public sealed class DeskDownloadLimiter
{
    public const int PerMinute = 10;

    private readonly DeskQuickLimiter _limiter;

    public DeskDownloadLimiter()
        : this(null)
    {
    }

    public DeskDownloadLimiter(Func<DateTimeOffset>? clock)
    {
        _limiter = new DeskQuickLimiter(clock, PerMinute);
    }

    // True: this one may go on (and counts).
    public bool TryAcquire(string address) => _limiter.TryAcquire(address);
}
