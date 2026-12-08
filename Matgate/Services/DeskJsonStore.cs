using System.Text.Json;
using Mat.Desk.Server;

namespace Matgate.Services;

// What Matgate keeps for the desk side, in files of its data folder - the same files and the same format as before the desk side became the library
// Mat.Desk.Server, so that what was stored is read as it was:
//
//   desk-invites.json    the invitations
//   desk-devices.json    the fixed ids of installed devices
//   desk-settings.json   QuickDesk on/off/only with an invitation, the name the apps show
//   desk-pcids.json      the fixed Desk-ID of each PC (step 10): the hash of its key, the id, the last use - never the key itself
//   desk-retired.json    the hashes of the ids that expired (not given to another PC for a year)
//   desk-log.json        the journal of desk sessions (the last 500)
//   app-devices.json     the devices apps were allowed on (only the hash of a token)
//
// Small files, read once, written whole (beside and moved into place). A file of the desk side that cannot be read holds nothing (invitations are made again,
// devices get new ids), and one that cannot be written stays in memory until the next restart; the tokens of apps are stricter, as they always were:
// a damaged app-devices.json is an error, not an empty list.
public sealed class DeskJsonStore : IDeskStore, IDeskAudit
{
    // The journal keeps this many sessions, the newest.
    public const int MaxLogEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _invitesPath;
    private readonly string _devicesPath;
    private readonly string _settingsPath;
    private readonly string _pcIdsPath;
    private readonly string _retiredPath;
    private readonly string _logPath;
    private readonly string _appDevicesPath;
    private List<DeskLogEntry>? _log;

    public DeskJsonStore(JsonDataStore store)
        : this(store.DataDirectory)
    {
    }

    public DeskJsonStore(string dataDirectory)
    {
        _invitesPath = Path.Combine(dataDirectory, "desk-invites.json");
        _devicesPath = Path.Combine(dataDirectory, "desk-devices.json");
        _settingsPath = Path.Combine(dataDirectory, "desk-settings.json");
        _logPath = Path.Combine(dataDirectory, "desk-log.json");
        _pcIdsPath = Path.Combine(dataDirectory, "desk-pcids.json");
        _retiredPath = Path.Combine(dataDirectory, "desk-retired.json");
        _appDevicesPath = Path.Combine(dataDirectory, "app-devices.json");
    }

    public IReadOnlyList<DeskInvite> LoadInvites() => Read<List<DeskInvite>>(_invitesPath) ?? [];

    public void SaveInvites(IReadOnlyList<DeskInvite> invites) => Write(_invitesPath, invites, swallowFailure: true);

    public IReadOnlyDictionary<Guid, string> LoadDeviceIds() => Read<Dictionary<Guid, string>>(_devicesPath) ?? [];

    public void SaveDeviceIds(IReadOnlyDictionary<Guid, string> ids) => Write(_devicesPath, ids, swallowFailure: true);

    public DeskSettings LoadSettings() => Read<DeskSettings>(_settingsPath) ?? new DeskSettings();

    public void SaveSettings(DeskSettings settings) => Write(_settingsPath, settings, swallowFailure: true);

    public IReadOnlyList<DeskPcId> LoadPcIds() => Read<List<DeskPcId>>(_pcIdsPath) ?? [];

    public void SavePcIds(IReadOnlyList<DeskPcId> ids) => Write(_pcIdsPath, ids, swallowFailure: true);

    public IReadOnlyList<DeskRetiredId> LoadRetiredIds() => Read<List<DeskRetiredId>>(_retiredPath) ?? [];

    public void SaveRetiredIds(IReadOnlyList<DeskRetiredId> ids) => Write(_retiredPath, ids, swallowFailure: true);

    public IReadOnlyList<AppDevice> LoadAppDevices() =>
        File.Exists(_appDevicesPath)
            ? JsonSerializer.Deserialize<List<AppDevice>>(File.ReadAllText(_appDevicesPath), JsonOptions) ?? []
            : [];

    public void SaveAppDevices(IReadOnlyList<AppDevice> devices) => Write(_appDevicesPath, devices, swallowFailure: false);

    // One session to the journal: when it has ended (or never began, for a refusal).
    public void Record(DeskLogEntry entry)
    {
        lock (_gate)
        {
            var log = Log();
            log.Add(entry);
            if (log.Count > MaxLogEntries)
            {
                log.RemoveRange(0, log.Count - MaxLogEntries);
            }

            Write(_logPath, log, swallowFailure: true);
        }
    }

    // Newest first.
    public IReadOnlyList<DeskLogEntry> Recent(int count)
    {
        lock (_gate)
        {
            return [.. Enumerable.Reverse(Log()).Take(count)];
        }
    }

    // Read when first needed, then kept (called under the lock).
    private List<DeskLogEntry> Log() => _log ??= Read<List<DeskLogEntry>>(_logPath) ?? [];

    private static T? Read<T>(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) : default;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private static void Write<T>(string path, T value, bool swallowFailure)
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
        catch (Exception exception) when (swallowFailure && exception is (IOException or UnauthorizedAccessException))
        {
            // Kept in memory until the next restart.
        }
    }
}
