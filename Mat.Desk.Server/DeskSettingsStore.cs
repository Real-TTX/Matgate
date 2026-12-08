namespace Mat.Desk.Server;

// The server's desk settings (QuickDesk on/off/only with an invitation, the name an app shows): read once from the IDeskStore, written whole when saved.
// The journal of desk sessions is the IDeskAudit's.
public sealed class DeskSettingsStore
{
    private readonly object _gate = new();
    private readonly IDeskStore _store;
    private DeskSettings _settings;

    public DeskSettingsStore(IDeskStore store)
    {
        _store = store;
        _settings = store.LoadSettings();
        _settings.QuickDesk = DeskSettings.NormalizeMode(_settings.QuickDesk);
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
            _store.SaveSettings(_settings);
        }
    }
}
