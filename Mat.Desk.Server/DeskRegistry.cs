using System.Security.Cryptography;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;

namespace Mat.Desk.Server;

// A host that registered itself with POST /api/desk/quick: QuickDesk, or ThixDesk sharing "this PC". Lives in memory only - its id
// is good as long as it is connected and for two minutes after (a restart of the server loses it; the host asks for a new one).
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
        AddressGroup = DeskRegistry.AddressGroup(address);
    }

    public string DeskId { get; }

    // Who counts as the same sender for the quota of new entries (DeskRegistry.AddressGroup): an IPv4 address, an IPv6 /64.
    internal string AddressGroup { get; }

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

    // The hash of the PC's key when the host registered with one (its id is then the PC's fixed id), else null.
    public string? PcKeyHash { get; internal set; }

    // The hash of the key the host registered with, whether or not the id is kept (PcKeyHash is null when it is not): what a permit for permanent access is bound to (step 11 B).
    public string? BoundKeyHash { get; internal set; }

    // The key of a PC whose id is not in the table yet: it is entered when this host connects (an id that nobody ever connected with is not kept - DeskRegistry.Attach).
    internal string? PendingKeyHash { get; set; }

    // The program says in its hello that it knows the modes (DeskApi.HostFeatureViewMode): it can be asked for "view".
    public bool SupportsViewMode => Link is { IsOpen: true } link && link.Hello.DeskFeatures.Contains(DeskApi.HostFeatureViewMode);

    // Step 13: what listens on the host's attach socket for one session (the coordinator's desk.relayFailed of a session handed to a node) - on whatever attach socket the host has
    // now: a socket that replaces the one the order went out on takes them over (DeskRegistry.Attach), so a host that reconnected in between is still heard.
    private readonly Dictionary<string, IAgentScreenListener> _attachListeners = new(StringComparer.Ordinal);

    internal void ListenAttach(string session, IAgentScreenListener listener)
    {
        lock (_attachListeners)
        {
            _attachListeners[session] = listener;
            Link?.ListenScreen(session, listener);
        }
    }

    internal void StopListeningAttach(string session, IAgentScreenListener listener)
    {
        lock (_attachListeners)
        {
            if (_attachListeners.TryGetValue(session, out var current) && ReferenceEquals(current, listener))
            {
                _attachListeners.Remove(session);
            }

            Link?.StopListeningScreen(session, listener);
        }
    }

    // A new attach socket of this host: the listeners move over to it.
    internal void ListenAttachOn(AgentLink link)
    {
        lock (_attachListeners)
        {
            foreach (var (session, listener) in _attachListeners)
            {
                link.ListenScreen(session, listener);
            }
        }
    }
}

// The desk side of a server: the ids of hosts, the invitations, who may see what. In memory for hosts (they come and go), in the IDeskStore for what
// has to outlive a restart: the invitations (seven days), the fixed ids of installed devices and the fixed ids of PCs (step 10: the hash of the PC's key, the id, the last use - 90 days
// without use and the id expires; an expired id is not given to another PC for a year). Time and the source of the ids are parameters so that a test sets them.
public sealed class DeskRegistry
{
    // The most PCs whose id is kept (an anonymous way makes entries). When the table is full, a new PC takes the place of the entry that was used least recently and never proved itself
    // (see DeskPcId.Proven: a person looked at it); only when every entry is proven does a host still get an id, but not one that is kept.
    public const int MaxPcIds = 200_000;

    // The most PCs that get a new entry per day from one address (an IPv4 address, an IPv6 /64) by way of the anonymous registration; a device of a person does not count against it.
    // Beyond it a host still gets an id, but not one that is kept (it is kept from the next day on). There is no limit for all addresses together: that would let one sender with many
    // addresses shut every real new PC out for the day; what many addresses fill is only what has not proved itself, and a real PC takes its place.
    public const int MaxNewPcIdsPerAddressPerDay = 50;

    // A use that only repeats is written to the store at most this often per entry ...
    private static readonly TimeSpan UseSaveInterval = TimeSpan.FromHours(1);

    // ... and the whole table at most this often by the registry itself (a new, an expired, an evicted or a proven entry makes the table due as well; the service DeskIdCleanup writes what is
    // due every few minutes, off the registry's lock - this is only the fallback for a host program that does not run it). The last use is only good to a day, and an id that was made and
    // not written yet is only lost in a crash (the host asks for a new one), so a few minutes cost nothing - and an anonymous flood of new entries cannot make the registry write 36 MB each.
    private static readonly TimeSpan PcSaveGap = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan CleanupInterval = TimeSpan.FromDays(1);

    // An id without a socket lives this long (a host that reconnects keeps its id).
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    public const int MaxNoteLength = 80;

    // Hosts that live at once (connected or within their two minutes). Ids are cheap to ask for, so something has to stop a flood from many addresses.
    public const int MaxHosts = 5000;

    private readonly object _gate = new();
    private readonly IDeskStore _store;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _newId;
    private readonly Dictionary<string, QuickHost> _hosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QuickHost> _byToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeskActiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeskPcId> _pcByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeskPcId> _pcById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QuickHost> _pendingByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeskRetiredId> _retired = new(StringComparer.Ordinal);

    // The entries that are not proven, the one used longest ago first: what a full table drops. An entry's LastUsed is only changed through SetLastUsed, which keeps the order.
    private readonly SortedSet<DeskPcId> _unproven = new(Comparer<DeskPcId>.Create((left, right) =>
    {
        var byUse = left.LastUsed.CompareTo(right.LastUsed);
        return byUse != 0 ? byUse : string.CompareOrdinal(left.KeyHash, right.KeyHash);
    }));

    private List<DeskInvite> _invites;
    private Dictionary<Guid, string> _devices;
    private HashSet<string> _deviceIds = [];
    private DateTimeOffset _nextCleanup;
    private DateTimeOffset _newDayStart;
    private readonly Dictionary<string, int> _newByAddress = new(StringComparer.Ordinal);
    private readonly int _maxPcIds;
    private bool _pcDirty;
    private bool _pcStale;
    private bool _retiredDirty;
    private DateTimeOffset _lastPcSave = DateTimeOffset.MinValue;

    // The writes of the two big lists go through this lock, in the order of their versions: Flush writes outside the registry's lock, and an older snapshot never replaces a newer one.
    private readonly object _writeGate = new();
    private long _pcVersion;
    private long _pcWritten;
    private long _retiredVersion;
    private long _retiredWritten;

    // A write that failed, noted without the registry's lock (Write holds _writeGate and must never wait for _gate: WriteIfDue takes the two the other way round). Snapshot folds them back
    // into the dirty flags under the lock.
    private int _pcWriteFailed;
    private int _retiredWriteFailed;

    // The clock and the source of the ids are parameters so that a test sets them (and the size of the table, which is too big to fill in a test).
    public DeskRegistry(IDeskStore store, Func<DateTimeOffset>? clock = null, Func<string>? newId = null, int maxPcIds = MaxPcIds)
    {
        _maxPcIds = maxPcIds;
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _newId = newId ?? RandomId;
        _invites = [.. store.LoadInvites()];
        _devices = new Dictionary<Guid, string>(store.LoadDeviceIds());
        RebuildDeviceIds();
        foreach (var pc in store.LoadPcIds().Where(pc => pc.KeyHash.Length > 0 && pc.DeskId.Length > 0))
        {
            pc.Saved = pc.LastUsed;
            _pcByKey[pc.KeyHash] = pc;
            _pcById[pc.DeskId] = pc;
            if (!pc.Proven)
            {
                _unproven.Add(pc);
            }
        }

        foreach (var retired in store.LoadRetiredIds().Where(retired => retired.IdHash.Length > 0))
        {
            _retired[retired.IdHash] = retired;
        }

        _nextCleanup = _clock();
        _newDayStart = _nextCleanup;
    }

    // Why a host got no id.
    public enum RegisterProblem
    {
        None,
        Off,
        InviteRequired,
        InviteUnknown,
        Full,

        // The PcKey is not a key.
        BadPcKey,

        // This PC's id is connected right now (a live host, or the PC's installed agent): 409 id_in_use.
        IdInUse,
    }

    public sealed record Registration(QuickHost? Host, string? Token, RegisterProblem Problem)
    {
        // The id is the PC's fixed one (the request carried a PcKey and the entry is kept).
        public bool PcId { get; init; }
    }

    // A host asks for an id. "mode" is the server's setting; an invitation must be one of a supporter and still count. With a PcKey the id is the PC's fixed one: the same as the last time
    // while the last use is under 90 days ago (every registration is a use), else a new random one - and the old one is not given again for a year. Nobody picks an id: it comes from
    // the key or from the random source, never from the request. deviceOnline tells whether the installed agent of a device is connected (the PC's installed agent holds the same id).
    public Registration Register(QuickRequest request, string mode, string address, Func<Guid, bool>? deviceOnline = null)
    {
        if (mode == DeskApi.QuickOff)
        {
            return new Registration(null, null, RegisterProblem.Off);
        }

        string? keyHash = null;
        if (request.PcKey is not null)
        {
            if (!PcKey.IsValid(request.PcKey))
            {
                return new Registration(null, null, RegisterProblem.BadPcKey);
            }

            keyHash = PcKey.Hash(request.PcKey);
        }

        var code = NormalizeInvite(request.Invite);
        lock (_gate)
        {
            var now = _clock();
            Sweep(now);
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

            string id;
            var kept = false;
            string? waitingId = null;
            if (keyHash is not null)
            {
                // A host of this PC that is still there (not connected, in its two minutes) is replaced; one that lives is not.
                if (_pcByKey.TryGetValue(keyHash, out var known) && !IsExpired(known, now))
                {
                    if (_hosts.TryGetValue(known.DeskId, out var held) && held.IsConnected)
                    {
                        return new Registration(null, null, RegisterProblem.IdInUse);
                    }

                    if (deviceOnline is not null && _devices.Any(pair => pair.Value == known.DeskId && deviceOnline(pair.Key)))
                    {
                        return new Registration(null, null, RegisterProblem.IdInUse);
                    }

                    if (held is not null)
                    {
                        RemoveHost(held);
                    }
                }
                else if (_pendingByKey.TryGetValue(keyHash, out var waiting))
                {
                    // The same PC asked before and has not connected yet: that one is replaced (a host that connected has its entry, and is handled above) and the id stays.
                    waitingId = waiting.DeskId;
                    RemoveHost(waiting);
                }
            }

            if (_hosts.Count >= MaxHosts)
            {
                return new Registration(null, null, RegisterProblem.Full);
            }

            string? pendingKey = null;
            if (keyHash is not null)
            {
                // No entry is made by the registration alone (anybody can register): the id is the one that will be kept, and the entry follows when the host connects.
                (id, kept) = PcIdFor(keyHash, now, create: false, reuseId: waitingId, group: AddressGroup(address));
                if (kept && !_pcByKey.ContainsKey(keyHash))
                {
                    pendingKey = keyHash;
                }
            }
            else
            {
                id = UniqueId();
            }

            var token = DeskApi.QuickTokenPrefix + AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
            var host = new QuickHost(
                id,
                AppDeviceStore.Hash(token),
                CleanText(request.Name, 60, "?"),
                CleanText(request.Os, 20, "?").ToLowerInvariant(),
                CleanText(request.Version, 30, ""),
                address,
                invite,
                now)
            {
                PcKeyHash = kept ? keyHash : null,
                BoundKeyHash = keyHash,
                PendingKeyHash = pendingKey,
            };
            if (pendingKey is not null)
            {
                _pendingByKey[pendingKey] = host;
            }

            _hosts[host.DeskId] = host;
            _byToken[host.TokenHash] = host;
            return new Registration(host, token, RegisterProblem.None) { PcId = kept };
        }
    }

    private void RemoveHost(QuickHost host)
    {
        _hosts.Remove(host.DeskId);
        _byToken.Remove(host.TokenHash);
        _sessions.Remove(host.DeskId);
        if (host.PendingKeyHash is { } key && _pendingByKey.TryGetValue(key, out var waiting) && ReferenceEquals(waiting, host))
        {
            _pendingByKey.Remove(key);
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

    // The host's socket is open: it holds its id. A second socket of the same host replaces the first. False when the host is not the one registered for its id any more (a newer
    // registration of the same PC replaced it, or its two minutes ran out): then nothing changes, and the caller closes the socket.
    public bool Attach(QuickHost host, AgentLink link)
    {
        AgentLink? before;
        lock (_gate)
        {
            if (!IsRegistered(host))
            {
                return false;
            }

            before = host.Link;
            host.Link = link;
            host.Connected = _clock();
            host.LastSeen = host.Connected.Value;
            ClaimLocked(host, host.LastSeen);
            Touch(host.DeskId, host.LastSeen);
        }

        host.ListenAttachOn(link);
        if (before is not null && !ReferenceEquals(before, link))
        {
            before.Dispose();
        }

        return true;
    }

    private bool IsRegistered(QuickHost host) => _hosts.TryGetValue(host.DeskId, out var current) && ReferenceEquals(current, host);

    // The host connected: now the id is the PC's (an entry that nobody ever connected with would only fill the table). Attach does this; the tests that have no socket call it.
    internal void Claim(QuickHost host)
    {
        lock (_gate)
        {
            ClaimLocked(host, _clock());
        }
    }

    private void ClaimLocked(QuickHost host, DateTimeOffset now)
    {
        if (host.PendingKeyHash is not { } key)
        {
            return;
        }

        host.PendingKeyHash = null;
        if (_pendingByKey.TryGetValue(key, out var waiting) && ReferenceEquals(waiting, host))
        {
            _pendingByKey.Remove(key);
        }

        if (!IsRegistered(host))
        {
            // Replaced by a newer registration of the same PC: that one makes the entry.
            host.PcKeyHash = null;
            return;
        }

        if (_pcByKey.TryGetValue(key, out var entry))
        {
            // A device of the same PC made the entry meanwhile (and took this very id, see DeviceId): it is the PC's id. With another id this one stays what it is, not kept.
            if (entry.DeskId == host.DeskId)
            {
                MarkUsed(entry, now);
            }
            else
            {
                host.PcKeyHash = null;
            }

            return;
        }

        if (_pcById.ContainsKey(host.DeskId) || QuotaFull(host.AddressGroup, now, 0) || !MakeRoom(now, evict: true, reserved: 0))
        {
            host.PcKeyHash = null;
            return;
        }

        AddPcId(key, host.DeskId, now, host.AddressGroup);
    }

    // The same sender (an IPv4 address, an IPv6 /64) counts as one for the quota of new entries; whatever is no address (a test) counts as it is.
    internal static string AddressGroup(string address)
    {
        if (!System.Net.IPAddress.TryParse(address, out var ip))
        {
            return address;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return ip.ToString();
        }

        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    // Whether this sender has made its share of new entries today. "waiting" counts the entries that its hosts have reserved and not yet made (a registration answers "kept" only when the entry will be made).
    private bool QuotaFull(string group, DateTimeOffset now, int waiting)
    {
        RollDay(now);
        return _newByAddress.GetValueOrDefault(group) + waiting >= MaxNewPcIdsPerAddressPerDay;
    }

    // The quota is per day: a day after its start the counts begin again.
    private void RollDay(DateTimeOffset now)
    {
        if (now - _newDayStart >= TimeSpan.FromDays(1))
        {
            _newDayStart = now;
            _newByAddress.Clear();
        }
    }

    private int ReservedBy(string group) => _pendingByKey.Values.Count(host => host.AddressGroup == group);

    // The entries a new PC may take the place of, the one used longest ago first: not proven (a person never looked at it), not held by an installed device and without a host that lives
    // (connected, or within its two minutes). Walks the ordered set and stops when the caller does, so a full table costs a few steps, not a pass over every entry.
    private IEnumerable<DeskPcId> Evictable()
    {
        foreach (var entry in _unproven)
        {
            if (_deviceIds.Contains(entry.DeskId) || _hosts.ContainsKey(entry.DeskId))
            {
                continue;
            }

            yield return entry;
        }
    }

    // Room for one more entry, with "reserved" more that hosts hold a place for (they registered and have not connected yet): there is when the table is not full or enough entries that never
    // proved themselves can go (with evict they go now - their ids are not barred: no person ever looked at them, so no note or favourite can point at them). The registration counts the
    // reservations, so that it says "kept" only to as many hosts as there are places to take.
    private bool MakeRoom(DateTimeOffset now, bool evict, int reserved)
    {
        var needed = _pcByKey.Count + reserved + 1 - _maxPcIds;
        if (needed <= 0)
        {
            return true;
        }

        var victims = Evictable().Take(needed).ToList();
        if (victims.Count < needed)
        {
            return false;
        }

        if (evict)
        {
            foreach (var victim in victims)
            {
                Retire(victim, now, bar: false);
            }
        }

        return true;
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
            Touch(host.DeskId, host.LastSeen);
        }
    }

    // Drops what has run out. Run whenever the registry is asked, so nothing needs a timer (the ids of PCs: once a day, see Cleanup).
    private void Sweep(DateTimeOffset now)
    {
        foreach (var host in _hosts.Values.Where(host => !host.IsConnected && now - host.LastSeen >= IdleLifetime).ToList())
        {
            RemoveHost(host);
        }

        if (_invites.RemoveAll(invite => invite.Expires <= now) > 0)
        {
            SaveInvites();
        }

        if (now >= _nextCleanup)
        {
            CleanupIds(now);
        }
    }

    // ---- the fixed ids of PCs (step 10)

    // The id of the PC with this key hash and whether it is kept: its entry when it is under 90 days old - the id then stays, the use is now -, else (no entry, or one that expired: its id
    // is retired) a new random id. With create the entry is made at once (an installed device of a person); without, the id is only chosen and the registry makes the entry when the host connects
    // (Attach). An open reservation of the same PC lends its id to the device (the host that waits for its connection then has the PC's id, not another one). The anonymous way (no device) is
    // held to the quota of its sender (group), and a full table takes in a new PC only by dropping an entry that never proved itself; otherwise the id is new and not kept.
    private (string Id, bool Kept) PcIdFor(string keyHash, DateTimeOffset now, Guid? forDevice = null, bool create = true, string? reuseId = null, string? group = null)
    {
        if (_pcByKey.TryGetValue(keyHash, out var entry))
        {
            if (!IsExpired(entry, now))
            {
                // Another installed device holds this id (a device of somebody else on the same PC): this one does not take it from it.
                if (forDevice is { } device && _devices.Any(pair => pair.Value == entry.DeskId && pair.Key != device))
                {
                    return (UniqueId(), false);
                }

                MarkUsed(entry, now);
                return (entry.DeskId, true);
            }

            Retire(entry, now);
        }

        if (forDevice is null && group is not null && QuotaFull(group, now, ReservedBy(group)))
        {
            return (UniqueId(), false);
        }

        // An installed device makes its entry now, a host later: the places that hosts have reserved already are not for this one.
        if (!MakeRoom(now, evict: create, reserved: create ? 0 : _pendingByKey.Count))
        {
            return (UniqueId(), false);
        }

        var id = reuseId ?? (forDevice is not null && _pendingByKey.TryGetValue(keyHash, out var waiting) ? waiting.DeskId : UniqueId());
        if (create)
        {
            // An installed device is a person's own: its entry does not count against any sender's quota.
            AddPcId(keyHash, id, now, group: null);
        }

        return (id, true);
    }

    // group: the sender's quota the entry counts against (the anonymous way); null for a device.
    private void AddPcId(string keyHash, string id, DateTimeOffset now, string? group)
    {
        var created = new DeskPcId { KeyHash = keyHash, DeskId = id, Created = now, LastUsed = now, Saved = now };
        _pcByKey[keyHash] = created;
        _pcById[id] = created;
        _unproven.Add(created);
        if (group is not null)
        {
            RollDay(now);
            _newByAddress[group] = _newByAddress.GetValueOrDefault(group) + 1;
        }

        PcChanged(now);
    }

    // 90 days without use - unless an installed device holds the id (it is the person's until they take the device away).
    private bool IsExpired(DeskPcId entry, DateTimeOffset now) => now - entry.LastUsed >= DeskApi.IdKeepTime && !_deviceIds.Contains(entry.DeskId);

    private void RebuildDeviceIds() => _deviceIds = [.. _devices.Values];

    // The id of a PC that expired (or was replaced) is not given again for a year (bar); the entry of a PC that never proved itself, dropped for a new one, does not need that.
    private void Retire(DeskPcId entry, DateTimeOffset now, bool bar = true)
    {
        _pcByKey.Remove(entry.KeyHash);
        _pcById.Remove(entry.DeskId);
        _unproven.Remove(entry);
        if (bar)
        {
            _retired[PcKey.HashId(entry.DeskId)] = new DeskRetiredId { IdHash = PcKey.HashId(entry.DeskId), Retired = now };
            _retiredDirty = true;
        }

        PcChanged(now);
    }

    // The id of a device that went over to the PC's id is not given again for a year either (supporters have it noted; it must not lead to another machine).
    private void BarId(string id, DateTimeOffset now)
    {
        if (!_pcById.ContainsKey(id))
        {
            _retired[PcKey.HashId(id)] = new DeskRetiredId { IdHash = PcKey.HashId(id), Retired = now };
            _retiredDirty = true;
            PcChanged(now);
        }
    }

    // The id was used (a host connected or left, a viewer connected, an installed device listed): the last use of the PC is now.
    private void Touch(string deskId, DateTimeOffset now)
    {
        if (_pcById.TryGetValue(deskId, out var entry))
        {
            MarkUsed(entry, now);
        }
    }

    // A use that only repeats makes the table due after an hour (per entry) and is written when the last write is a few minutes back: a server with many PCs does not write
    // the whole table for every use.
    private void MarkUsed(DeskPcId entry, DateTimeOffset now)
    {
        SetLastUsed(entry, now);
        _pcStale = true;
        if (now - entry.Saved >= UseSaveInterval)
        {
            _pcDirty = true;
        }

        WriteIfDue(now);
    }

    // The only way to change the last use of an entry: the unproven ones are ordered by it.
    private void SetLastUsed(DeskPcId entry, DateTimeOffset now)
    {
        if (entry.Proven)
        {
            entry.LastUsed = now;
            return;
        }

        _unproven.Remove(entry);
        entry.LastUsed = now;
        _unproven.Add(entry);
    }

    // A person looked at the PC and its host said yes: from now on its entry is not dropped for a new PC.
    private void MarkProven(string deskId, DateTimeOffset now)
    {
        if (_pcById.TryGetValue(deskId, out var entry) && !entry.Proven)
        {
            _unproven.Remove(entry);
            entry.Proven = true;
            PcChanged(now);
        }
    }

    // The table (or the list of barred ids) changed in a way that has to be written: a new, an expired, an evicted or a proven entry. Written when the last write is a while back; else
    // the service writes it with the next flush.
    private void PcChanged(DateTimeOffset now)
    {
        _pcDirty = true;
        _pcStale = true;
        WriteIfDue(now);
    }

    private void WriteIfDue(DateTimeOffset now)
    {
        if ((_pcDirty || _retiredDirty || Volatile.Read(ref _pcWriteFailed) != 0 || Volatile.Read(ref _retiredWriteFailed) != 0) && now - _lastPcSave >= PcSaveGap)
        {
            // The fallback: under the registry's lock, at most every few minutes. The service's flush does the same work outside it.
            var (pcs, pcVersion, retired, retiredVersion) = Snapshot(now);
            try
            {
                Write(pcs, pcVersion, retired, retiredVersion);
            }
            catch (Exception)
            {
                // A store that cannot write must not fail the registration or the connection of a host: what it was given is due again, and the flush of the service tries again (and logs it).
            }
        }
    }

    // What has to be written, copied (the entries go on changing); the flags are cleared. Under the lock.
    private (DeskPcId[]? Pcs, long PcVersion, DeskRetiredId[]? Retired, long RetiredVersion) Snapshot(DateTimeOffset now)
    {
        DeskPcId[]? pcs = null;
        DeskRetiredId[]? retired = null;
        if (Interlocked.Exchange(ref _pcWriteFailed, 0) != 0)
        {
            _pcDirty = true;
        }

        if (Interlocked.Exchange(ref _retiredWriteFailed, 0) != 0)
        {
            _retiredDirty = true;
        }

        if (_pcDirty || _pcStale)
        {
            pcs = new DeskPcId[_pcByKey.Count];
            var index = 0;
            foreach (var entry in _pcByKey.Values)
            {
                entry.Saved = entry.LastUsed;
                pcs[index++] = new DeskPcId { KeyHash = entry.KeyHash, DeskId = entry.DeskId, Created = entry.Created, LastUsed = entry.LastUsed, Proven = entry.Proven, Saved = entry.LastUsed };
            }

            _pcDirty = false;
            _pcStale = false;
            _lastPcSave = now;
            _pcVersion++;
        }

        if (_retiredDirty)
        {
            retired = [.. _retired.Values.Select(item => new DeskRetiredId { IdHash = item.IdHash, Retired = item.Retired })];
            _retiredDirty = false;
            _retiredVersion++;
        }

        return (pcs, _pcVersion, retired, _retiredVersion);
    }

    // The writes, one after the other and never an older snapshot after a newer one. The barred ids go first: after a crash between the two, an id is never free and unbarred at once.
    // Each list is tried even if the other failed; a store that throws: what it was given is due again (noted without the registry's lock), and the caller hears of the first failure.
    private void Write(DeskPcId[]? pcs, long pcVersion, DeskRetiredId[]? retired, long retiredVersion)
    {
        lock (_writeGate)
        {
            Exception? failure = null;
            try
            {
                if (retired is not null && retiredVersion > _retiredWritten)
                {
                    _store.SaveRetiredIds(retired);
                    _retiredWritten = retiredVersion;
                }
            }
            catch (Exception exception)
            {
                Interlocked.Exchange(ref _retiredWriteFailed, 1);
                failure = exception;
            }

            try
            {
                if (pcs is not null && pcVersion > _pcWritten)
                {
                    _store.SavePcIds(pcs);
                    _pcWritten = pcVersion;
                }
            }
            catch (Exception exception)
            {
                Interlocked.Exchange(ref _pcWriteFailed, 1);
                failure ??= exception;
            }

            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }

    // Writes what is due (uses waiting, new or expired entries, barred ids): the service does it every few minutes and when the server stops. The registry's lock is held only to copy the
    // table; the store is called outside it, so a big table does not hold up the hosts and viewers that ask the registry meanwhile.
    public void Flush()
    {
        DeskPcId[]? pcs;
        DeskRetiredId[]? retired;
        long pcVersion;
        long retiredVersion;
        lock (_gate)
        {
            (pcs, pcVersion, retired, retiredVersion) = Snapshot(_clock());
        }

        Write(pcs, pcVersion, retired, retiredVersion);
    }

    // The daily clean-up: the ids that nobody used for 90 days expire (the PC gets a new one when it comes back), the retired ones are forgotten after a year. An id that is in use
    // right now (a connected host, an installed device that has it) does not expire. Returns how many ids expired.
    public int Cleanup()
    {
        int expired;
        lock (_gate)
        {
            expired = CleanupIds(_clock());
        }

        // Outside the lock: the lists are written whole.
        Flush();
        return expired;
    }

    private int CleanupIds(DateTimeOffset now)
    {
        _nextCleanup = now + CleanupInterval;
        var expired = _pcByKey.Values.Where(entry => IsExpired(entry, now) && !(_hosts.TryGetValue(entry.DeskId, out var host) && host.IsConnected)).ToList();
        foreach (var entry in expired)
        {
            Retire(entry, now);
        }

        var forgotten = _retired.Values.Where(retired => now - retired.Retired >= DeskApi.IdBarTime).Select(retired => retired.IdHash).ToList();
        foreach (var hash in forgotten)
        {
            _retired.Remove(hash);
        }

        if (forgotten.Count > 0)
        {
            _retiredDirty = true;
            WriteIfDue(now);
        }

        return expired.Count;
    }

    // How many PCs have a fixed id, and how many ids are barred (for the pages and the tests).
    public (int Pcs, int Barred) IdCounts()
    {
        lock (_gate)
        {
            return (_pcByKey.Count, _retired.Count);
        }
    }

    // The id a PC has, by its key, when it counts (a test, a page); null when none.
    public string? PcIdOf(string pcKey)
    {
        lock (_gate)
        {
            return _pcByKey.TryGetValue(PcKey.Hash(pcKey), out var entry) && !IsExpired(entry, _clock()) ? entry.DeskId : null;
        }
    }

    // ---- running sessions (for the pages of the host program and the journal)

    // A viewer takes the host and a session starts (waiting for the answer of the host: Mode is null). Null when somebody else has it. It gives it back with EndViewer (or EndSession).
    // Step 13: the session's id, whether the viewer has no account and the relay node it runs on, for the pages of the host program.
    public DeskActiveSession? BeginSession(string deskId, string hostName, string viewer, Guid viewerId = default, string? session = null, bool anonymous = false, string? node = null)
    {
        lock (_gate)
        {
            if (_sessions.ContainsKey(deskId))
            {
                return null;
            }

            var active = new DeskActiveSession { DeskId = deskId, HostName = hostName, Viewer = viewer, ViewerId = viewerId, Started = _clock(), Session = session, Anonymous = anonymous, Node = node };
            _sessions[deskId] = active;
            Touch(deskId, active.Started);
            return active;
        }
    }

    // Whether somebody has the host right now (a viewer, or an anonymous session that is being opened).
    public bool HasSession(string deskId)
    {
        lock (_gate)
        {
            return _sessions.ContainsKey(deskId);
        }
    }

    // Gives back this very session (a newer one of the same host is left alone).
    public void EndSession(string deskId, DeskActiveSession active)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(deskId, out var current) && ReferenceEquals(current, active))
            {
                _sessions.Remove(deskId);
            }
        }
    }

    // Changes what the pages show of a running session (its end, its mode on a node) under the registry's lock.
    internal void UpdateSession(Action change)
    {
        lock (_gate)
        {
            change();
        }
    }

    // The mode the session runs in now (the host said yes; or it changed: control granted or taken back).
    // prove: the session proves the PC's id (DeskPcId.Proven) - not one of a viewer without an account (step 13): whoever registers a host could connect to it anonymously himself.
    public void SetSessionMode(string deskId, string mode, bool prove = true)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(deskId, out var session))
            {
                session.StartMode ??= mode;
                session.Mode = mode;
                session.ControlGranted |= mode == DeskModes.Control && session.StartMode == DeskModes.View;
                if (prove)
                {
                    MarkProven(deskId, _clock());
                }
            }
        }
    }

    // The sessions that run or wait right now, the oldest first.
    public IReadOnlyList<DeskActiveSession> ActiveSessions()
    {
        lock (_gate)
        {
            return [.. _sessions.Values.OrderBy(session => session.Started)];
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

    // The fixed id of an installed device (an agent the host program knows as a connection): made when first asked, kept in the store. With the key of the PC (step 10) the id is the
    // PC's fixed one - the same QuickDesk and ThixDesk show for it: for a new device, and for one that has a random id (the app registers it again with the key) when the PC's id is free.
    // Another device that holds the PC's id keeps it; this one then has a random id as before. A use of the id counts for the PC.
    public string DeviceId(Guid serverId, string? pcKey = null)
    {
        lock (_gate)
        {
            var now = _clock();
            string? keyHash = PcKey.IsValid(pcKey) ? PcKey.Hash(pcKey!) : null;
            if (_devices.TryGetValue(serverId, out var id))
            {
                if (keyHash is not null && !(_pcByKey.TryGetValue(keyHash, out var current) && current.DeskId == id))
                {
                    var (pcId, kept) = PcIdFor(keyHash, now, serverId);
                    if (kept && pcId != id)
                    {
                        BarId(id, now);
                        id = _devices[serverId] = pcId;
                        RebuildDeviceIds();
                        SaveDevices();
                    }
                }

                Touch(id, now);
                return id;
            }

            Sweep(now);
            if (keyHash is not null)
            {
                var (pcId, kept) = PcIdFor(keyHash, now, serverId);
                id = pcId;
                _ = kept;
            }
            else
            {
                id = UniqueId();
            }

            _devices[serverId] = id;
            RebuildDeviceIds();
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
                RebuildDeviceIds();
                SaveDevices();
            }
        }
    }

    // ---- who may see what

    // The hosts this person may see in their list: QuickDesk hosts with one of their own invitations (everybody's with the right to see all
    // sessions - admins have it) and the installed devices passed in: the ones they may connect to that are online right now (IDeskDirectory.OnlineDevicesAsync).
    // A PC whose installed agent and whose QuickDesk host are both connected (same id) shows once, as the host: that is the one that asks the person at the PC.
    public IReadOnlyList<DeskSessionEntry> SessionsFor(DeskPerson person, IEnumerable<DeskDeviceOffer> devices)
    {
        var entries = new List<DeskSessionEntry>();
        lock (_gate)
        {
            Sweep(_clock());
            foreach (var host in _hosts.Values.Where(host => host.IsConnected))
            {
                if (person.SeesAllSessions || (host.InviteOwnerId == person.Id))
                {
                    entries.Add(new DeskSessionEntry(host.DeskId, host.Name, host.Os, "quick", host.Connected ?? host.Created, host.Invite, _sessions.ContainsKey(host.DeskId))
                    {
                        ViewMode = host.SupportsViewMode,
                        ActiveMode = _sessions.GetValueOrDefault(host.DeskId)?.Mode,
                    });
                }
            }
        }

        foreach (var device in devices)
        {
            var id = DeviceId(device.Key);
            lock (_gate)
            {
                if (_hosts.TryGetValue(id, out var host) && host.IsConnected)
                {
                    continue;
                }

                entries.Add(new DeskSessionEntry(id, device.Name, OsOf(device.Link.Hello), "device", device.Link.Since, null, _sessions.ContainsKey(id))
                {
                    ViewMode = true,
                    ActiveMode = _sessions.GetValueOrDefault(id)?.Mode,
                });
            }
        }

        return [.. entries.OrderBy(entry => entry.Kind).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static string OsOf(AgentHello hello) => hello.Platform switch
    {
        { } platform when platform.StartsWith("win", StringComparison.OrdinalIgnoreCase) => "windows",
        { } platform when platform.StartsWith("osx", StringComparison.OrdinalIgnoreCase) => "macos",
        { } platform when platform.StartsWith("linux", StringComparison.OrdinalIgnoreCase) => "linux",
        _ => hello.Os.ToLowerInvariant(),
    };

    // ---- one viewer at a time

    // A viewer takes the host; false when somebody else has it. It gives it back with EndViewer.
    public bool TryBeginViewer(string deskId) => BeginSession(deskId, "", "") is not null;

    public void EndViewer(string deskId)
    {
        lock (_gate)
        {
            _sessions.Remove(deskId);
        }
    }

    // ---- ids

    // Nine digits, random, the first not 0 (so that nothing shortens them), used by no live host, no device and no PC, and not one that expired less than a year ago.
    private string UniqueId()
    {
        while (true)
        {
            var id = _newId();
            if (!_hosts.ContainsKey(id) && !_deviceIds.Contains(id) && !_pcById.ContainsKey(id) && !_retired.ContainsKey(PcKey.HashId(id)))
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

    private void SaveInvites() => _store.SaveInvites([.. _invites]);

    private void SaveDevices() => _store.SaveDeviceIds(new Dictionary<Guid, string>(_devices));
}
