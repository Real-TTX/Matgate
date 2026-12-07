using System.Text.Json;
using Mat.Remote.Contracts.Desk;
using Matgate.Models;

namespace Matgate.Services;

// The server's desk settings (desk-settings.json: QuickDesk on/off/only with an invitation, the name an app shows) and its journal of
// desk sessions (desk-log.json). Small files, read once, written whole.
public sealed class DeskSettingsStore
{
    // The journal keeps this many sessions, the newest.
    public const int MaxLogEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _settingsPath;
    private readonly string _logPath;
    private DeskSettings _settings;
    private List<DeskLogEntry> _log;

    public DeskSettingsStore(JsonDataStore store)
        : this(store.DataDirectory)
    {
    }

    public DeskSettingsStore(string dataDirectory)
    {
        _settingsPath = Path.Combine(dataDirectory, "desk-settings.json");
        _logPath = Path.Combine(dataDirectory, "desk-log.json");
        _settings = Read<DeskSettings>(_settingsPath) ?? new DeskSettings();
        _settings.QuickDesk = DeskSettings.NormalizeMode(_settings.QuickDesk);
        _log = Read<List<DeskLogEntry>>(_logPath) ?? [];
    }

    public DeskSettings Current
    {
        get
        {
            lock (_gate)
            {
                return new DeskSettings { QuickDesk = _settings.QuickDesk, DisplayName = _settings.DisplayName };
            }
        }
    }

    public void Save(string? quickDesk, string? displayName)
    {
        lock (_gate)
        {
            _settings = new DeskSettings { QuickDesk = DeskSettings.NormalizeMode(quickDesk), DisplayName = DeskSettings.CleanName(displayName) };
            Write(_settingsPath, _settings);
        }
    }

    // One session to the journal: when it has ended (or never began, for a refusal).
    public void Record(DeskLogEntry entry)
    {
        lock (_gate)
        {
            _log.Add(entry);
            if (_log.Count > MaxLogEntries)
            {
                _log.RemoveRange(0, _log.Count - MaxLogEntries);
            }

            Write(_logPath, _log);
        }
    }

    // Newest first.
    public IReadOnlyList<DeskLogEntry> Recent(int count)
    {
        lock (_gate)
        {
            return [.. Enumerable.Reverse(_log).Take(count)];
        }
    }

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
        }
    }
}
