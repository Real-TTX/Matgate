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

    // The hash of the PC's key when the host registered with one (its id is then the PC's fixed id), else null.
    public string? PcKeyHash { get; internal set; }

    // The key of a PC whose id is not in the table yet: it is entered when this host connects (an id that nobody ever connected with is not kept - DeskRegistry.Attach).
    internal string? PendingKeyHash { get; set; }

    // The program says in its hello that it knows the modes (DeskApi.HostFeatureViewMode): it can be asked for "view".
    public bool SupportsViewMode => Link is { IsOpen: true } link && link.Hello.DeskFeatures.Contains(DeskApi.HostFeatureViewMode);
}

// The desk side of a server: the ids of hosts, the invitations, who may see what. In memory for hosts (they come and go), in the IDeskStore for what
// has to outlive a restart: the invitations (seven days), the fixed ids of installed devices and the fixed ids of PCs (step 10: the hash of the PC's key, the id, the last use - 90 days
// without use and the id expires; an expired id is not given to another PC for a year). Time and the source of the ids are parameters so that a test sets them.
public sealed class DeskRegistry
{
    // The most PCs whose id is kept (an anonymous way makes entries; beyond this a host still gets an id, but not one that is kept).
    public const int MaxPcIds = 200_000;

    // The most PCs that get a new entry per day by way of the anonymous registration (a device of a person does not count against it). Beyond it a host still gets an id, but not one that is kept:
    // whoever asks for ids by the thousand cannot fill the table within days (and a real PC is not turned away for good - it is kept from the next day on).
    public const int MaxNewPcIdsPerDay = 5000;

    // A use that only repeats is written to the store at most this often per entry ...
    private static readonly TimeSpan UseSaveInterval = TimeSpan.FromHours(1);

    // ... and the whole table at most this often (a new or an expired entry is written at once). The last use is only good to a day, so a few minutes lost in a crash cost nothing.
    private static readonly TimeSpan PcSaveGap = TimeSpan.FromMinutes(5);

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
    private List<DeskInvite> _invites;
    private Dictionary<Guid, string> _devices;
    private DateTimeOffset _nextCleanup;
    private DateTimeOffset _newDayStart;
    private int _newToday;
    private bool _pcDirty;
    private bool _pcStale;
    private DateTimeOffset _lastPcSave = DateTimeOffset.MinValue;

    // The clock and the source of the ids are parameters so that a test sets them.
    public DeskRegistry(IDeskStore store, Func<DateTimeOffset>? clock = null, Func<string>? newId = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _newId = newId ?? RandomId;
        _invites = [.. store.LoadInvites()];
        _devices = new Dictionary<Guid, string>(store.LoadDeviceIds());
        foreach (var pc in store.LoadPcIds().Where(pc => pc.KeyHash.Length > 0 && pc.DeskId.Length > 0))
        {
            pc.Saved = pc.LastUsed;
            _pcByKey[pc.KeyHash] = pc;
            _pcById[pc.DeskId] = pc;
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
                (id, kept) = PcIdFor(keyHash, now, create: false, reuseId: waitingId);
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
            ClaimLocked(host, host.LastSeen);
            Touch(host.DeskId, host.LastSeen);
        }

        if (before is not null && !ReferenceEquals(before, link))
        {
            before.Dispose();
        }
    }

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
        _pendingByKey.Remove(key);
        if (!_pcByKey.ContainsKey(key) && !_pcById.ContainsKey(host.DeskId) && _pcByKey.Count < MaxPcIds)
        {
            AddPcId(key, host.DeskId, now);
        }
        else
        {
            // Taken in the meantime (a device of the same PC made the entry): this id stays what it is, not kept.
            host.PcKeyHash = null;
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
    // (Attach). Beyond MaxPcIds - or beyond MaxNewPcIdsPerDay for an anonymous way - the id is new and not kept.
    private (string Id, bool Kept) PcIdFor(string keyHash, DateTimeOffset now, Guid? forDevice = null, bool create = true, string? reuseId = null)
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

        if (_pcByKey.Count >= MaxPcIds || (forDevice is null && NewIdsExhausted(now)))
        {
            return (UniqueId(), false);
        }

        var id = reuseId ?? UniqueId();
        if (create)
        {
            AddPcId(keyHash, id, now);
        }

        return (id, true);
    }

    private void AddPcId(string keyHash, string id, DateTimeOffset now)
    {
        var created = new DeskPcId { KeyHash = keyHash, DeskId = id, Created = now, LastUsed = now, Saved = now };
        _pcByKey[keyHash] = created;
        _pcById[id] = created;
        if (now - _newDayStart >= TimeSpan.FromDays(1))
        {
            _newDayStart = now;
            _newToday = 0;
        }

        _newToday++;
        SavePcIds(now);
    }

    private bool NewIdsExhausted(DateTimeOffset now) => now - _newDayStart < TimeSpan.FromDays(1) && _newToday >= MaxNewPcIdsPerDay;

    // 90 days without use - unless an installed device holds the id (it is the person's until they take the device away).
    private bool IsExpired(DeskPcId entry, DateTimeOffset now) => now - entry.LastUsed >= DeskApi.IdKeepTime && !_devices.ContainsValue(entry.DeskId);

    // The id of a PC that expired (or was replaced) is not given again for a year. A caller that retires many does not save: it saves once.
    private void Retire(DeskPcId entry, DateTimeOffset now, bool save = true)
    {
        _pcByKey.Remove(entry.KeyHash);
        _pcById.Remove(entry.DeskId);
        _retired[PcKey.HashId(entry.DeskId)] = new DeskRetiredId { IdHash = PcKey.HashId(entry.DeskId), Retired = now };
        if (save)
        {
            SavePcIds(now);
            SaveRetired();
        }
    }

    // The id of a device that went over to the PC's id is not given again for a year either (supporters have it noted; it must not lead to another machine).
    private void BarId(string id, DateTimeOffset now)
    {
        if (!_pcById.ContainsKey(id))
        {
            _retired[PcKey.HashId(id)] = new DeskRetiredId { IdHash = PcKey.HashId(id), Retired = now };
            SaveRetired();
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
        entry.LastUsed = now;
        _pcStale = true;
        if (now - entry.Saved >= UseSaveInterval)
        {
            _pcDirty = true;
        }

        if (_pcDirty && now - _lastPcSave >= PcSaveGap)
        {
            SavePcIds(now);
        }
    }

    // Writes the table when uses are waiting to be written (when the server stops: no use is lost).
    public void Flush()
    {
        lock (_gate)
        {
            if (_pcStale)
            {
                SavePcIds(_clock());
            }
        }
    }

    // The daily clean-up: the ids that nobody used for 90 days expire (the PC gets a new one when it comes back), the retired ones are forgotten after a year. An id that is in use
    // right now (a connected host, an installed device that has it) does not expire. Returns how many ids expired.
    public int Cleanup()
    {
        lock (_gate)
        {
            return CleanupIds(_clock());
        }
    }

    private int CleanupIds(DateTimeOffset now)
    {
        _nextCleanup = now + CleanupInterval;
        var expired = _pcByKey.Values.Where(entry => IsExpired(entry, now) && !(_hosts.TryGetValue(entry.DeskId, out var host) && host.IsConnected)).ToList();
        foreach (var entry in expired)
        {
            Retire(entry, now, save: false);
        }

        if (expired.Count > 0)
        {
            SavePcIds(now);
            SaveRetired();
        }

        var forgotten = _retired.Values.Where(retired => now - retired.Retired >= DeskApi.IdBarTime).Select(retired => retired.IdHash).ToList();
        foreach (var hash in forgotten)
        {
            _retired.Remove(hash);
        }

        if (forgotten.Count > 0)
        {
            SaveRetired();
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

    // A viewer takes the host and a session starts (waiting for the answer of the host: Mode is null). Null when somebody else has it. It gives it back with EndViewer.
    public DeskActiveSession? BeginSession(string deskId, string hostName, string viewer)
    {
        lock (_gate)
        {
            if (_sessions.ContainsKey(deskId))
            {
                return null;
            }

            var session = new DeskActiveSession { DeskId = deskId, HostName = hostName, Viewer = viewer, Started = _clock() };
            _sessions[deskId] = session;
            Touch(deskId, session.Started);
            return session;
        }
    }

    // The mode the session runs in now (the host said yes; or it changed: control granted or taken back).
    public void SetSessionMode(string deskId, string mode)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(deskId, out var session))
            {
                session.StartMode ??= mode;
                session.Mode = mode;
                session.ControlGranted |= mode == DeskModes.Control && session.StartMode == DeskModes.View;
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
            if (!_hosts.ContainsKey(id) && !_devices.ContainsValue(id) && !_pcById.ContainsKey(id) && !_retired.ContainsKey(PcKey.HashId(id)))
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

    private void SavePcIds(DateTimeOffset now)
    {
        foreach (var entry in _pcByKey.Values)
        {
            entry.Saved = entry.LastUsed;
        }

        _pcDirty = false;
        _pcStale = false;
        _lastPcSave = now;
        _store.SavePcIds([.. _pcByKey.Values]);
    }

    private void SaveRetired() => _store.SaveRetiredIds([.. _retired.Values]);
}
