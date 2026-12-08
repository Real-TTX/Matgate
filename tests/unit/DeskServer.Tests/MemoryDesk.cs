using Matgate.Agent;

namespace Mat.Desk.Server.Tests;

// What a host program other than Matgate gives the library: its store and its journal (here in memory), and its people.
internal sealed class MemoryDesk : IDeskStore, IDeskAudit
{
    private readonly object _gate = new();

    public List<DeskInvite> Invites { get; private set; } = [];

    public Dictionary<Guid, string> DeviceIds { get; private set; } = [];

    public DeskSettings Settings { get; private set; } = new();

    public List<AppDevice> AppDevices { get; private set; } = [];

    public List<DeskLogEntry> Log { get; } = [];

    public List<DeskPcId> PcIds { get; private set; } = [];

    public List<DeskRetiredId> Retired { get; private set; } = [];

    // How often the table of PCs was written whole.
    public int PcIdWrites { get; private set; }

    public IReadOnlyList<DeskInvite> LoadInvites() => [.. Invites];

    public void SaveInvites(IReadOnlyList<DeskInvite> invites)
    {
        lock (_gate)
        {
            Invites = [.. invites];
        }
    }

    public IReadOnlyDictionary<Guid, string> LoadDeviceIds() => new Dictionary<Guid, string>(DeviceIds);

    public void SaveDeviceIds(IReadOnlyDictionary<Guid, string> ids)
    {
        lock (_gate)
        {
            DeviceIds = new Dictionary<Guid, string>(ids);
        }
    }

    public DeskSettings LoadSettings() => new() { QuickDesk = Settings.QuickDesk, DisplayName = Settings.DisplayName };

    public void SaveSettings(DeskSettings settings)
    {
        lock (_gate)
        {
            Settings = new DeskSettings { QuickDesk = settings.QuickDesk, DisplayName = settings.DisplayName };
        }
    }

    public IReadOnlyList<AppDevice> LoadAppDevices() => [.. AppDevices];

    public void SaveAppDevices(IReadOnlyList<AppDevice> devices)
    {
        lock (_gate)
        {
            AppDevices = [.. devices];
        }
    }

    // What the library hands over is a snapshot of its own objects: copied here, as a host program that keeps it must.
    public IReadOnlyList<DeskPcId> LoadPcIds() => [.. PcIds.Select(pc => new DeskPcId { KeyHash = pc.KeyHash, DeskId = pc.DeskId, Created = pc.Created, LastUsed = pc.LastUsed, Proven = pc.Proven })];

    // A test can make the store fail (or wait) before the table of PCs is written.
    public Action? BeforeSavePcIds { get; set; }

    public void SavePcIds(IReadOnlyList<DeskPcId> ids)
    {
        BeforeSavePcIds?.Invoke();
        lock (_gate)
        {
            PcIdWrites++;
            PcIds = [.. ids.Select(pc => new DeskPcId { KeyHash = pc.KeyHash, DeskId = pc.DeskId, Created = pc.Created, LastUsed = pc.LastUsed, Proven = pc.Proven })];
        }
    }

    public IReadOnlyList<DeskRetiredId> LoadRetiredIds() => [.. Retired.Select(retired => new DeskRetiredId { IdHash = retired.IdHash, Retired = retired.Retired })];

    public void SaveRetiredIds(IReadOnlyList<DeskRetiredId> ids)
    {
        lock (_gate)
        {
            Retired = [.. ids.Select(retired => new DeskRetiredId { IdHash = retired.IdHash, Retired = retired.Retired })];
        }
    }

    public void Record(DeskLogEntry entry)
    {
        lock (_gate)
        {
            Log.Add(entry);
        }
    }

    public IReadOnlyList<DeskLogEntry> Recent(int count)
    {
        lock (_gate)
        {
            return [.. Enumerable.Reverse(Log).Take(count)];
        }
    }
}

// Three supporters (one of them with the right to see all sessions), a person who is switched off, and - once an agent has attached itself (DeskServerTests) - one installed device
// that everybody but Pat may see and that Pat may only watch.
internal sealed class MemoryDirectory : IDeskDirectory
{
    public static readonly DeskPerson Supporter = new(Guid.Parse("00000000-0000-0000-0000-000000000001"), "sue", "Sue Support", true, SeesAllSessions: false);

    public static readonly DeskPerson Boss = new(Guid.Parse("00000000-0000-0000-0000-000000000002"), "boss", "", true, SeesAllSessions: true);

    public static readonly DeskPerson Pat = new(Guid.Parse("00000000-0000-0000-0000-000000000004"), "pat", "Pat Other", true, SeesAllSessions: false);

    public static readonly DeskPerson Gone = new(Guid.Parse("00000000-0000-0000-0000-000000000003"), "gone", "Gone", false, SeesAllSessions: false);

    public static readonly Guid DeviceKey = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    private static readonly DeskPerson[] People = [Supporter, Boss, Pat, Gone];

    // The connection of the installed device, while it is attached.
    public AgentLink? Device { get; set; }

    public Task<DeskPerson?> FindPersonAsync(Guid userId, CancellationToken cancellationToken) =>
        Task.FromResult(People.FirstOrDefault(person => person.Id == userId));

    public bool IsDeviceOnline(Guid deviceKey) => deviceKey == DeviceKey && Device is { IsOpen: true };

    public Task<IReadOnlyList<DeskDeviceOffer>> OnlineDevicesAsync(DeskPerson person, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DeskDeviceOffer>>(Device is { IsOpen: true } link ? [new DeskDeviceOffer(DeviceKey, "Buchhaltung", link)] : []);

    public Task<DeskDeviceAccess> OpenDeviceAsync(DeskPerson person, Guid deviceKey, CancellationToken cancellationToken) =>
        Task.FromResult(deviceKey == DeviceKey && Device is { IsOpen: true } link
            ? new DeskDeviceAccess(DeskDeviceProblem.None, "Buchhaltung", link, WatchOnly: person == Pat)
            : new DeskDeviceAccess(DeskDeviceProblem.NotFound));
}
