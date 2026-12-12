namespace Mat.Desk.Server;

// The server's desk settings (QuickDesk on/off/only with an invitation, the name an app shows, how many devices an account may have, whether permanent access may be offered from
// QuickDesk): read once from the IDeskStore, written whole when saved. The journal of desk sessions is the IDeskAudit's.
public sealed class DeskSettingsStore
{
    private readonly object _gate = new();
    private readonly IDeskStore _store;
    private DeskSettings _settings;

    public DeskSettingsStore(IDeskStore store)
    {
        _store = store;
        _settings = Normalize(store.LoadSettings());
    }

    public DeskSettings Current
    {
        get
        {
            lock (_gate)
            {
                return Copy(_settings);
            }
        }
    }

    // The two settings of before (QuickDesk, display name); what the newer settings are stays as it was.
    public void Save(string? quickDesk, string? displayName)
    {
        lock (_gate)
        {
            _settings = Normalize(new DeskSettings
            {
                QuickDesk = quickDesk ?? "",
                DisplayName = displayName ?? "",
                MaxDevicesPerAccount = _settings.MaxDevicesPerAccount,
                QuickDeskUnattended = _settings.QuickDeskUnattended,
                AnonymousConnections = _settings.AnonymousConnections,
            });
            _store.SaveSettings(Copy(_settings));
        }
    }

    // All of them (step 11): the form of the host program's settings page.
    public void Save(DeskSettings settings)
    {
        lock (_gate)
        {
            _settings = Normalize(settings);
            _store.SaveSettings(Copy(_settings));
        }
    }

    private static DeskSettings Normalize(DeskSettings settings) => new()
    {
        QuickDesk = DeskSettings.NormalizeMode(settings.QuickDesk),
        DisplayName = DeskSettings.CleanName(settings.DisplayName),
        MaxDevicesPerAccount = DeskSettings.NormalizeMaxDevices(settings.MaxDevicesPerAccount),
        QuickDeskUnattended = settings.QuickDeskUnattended,
        AnonymousConnections = settings.AnonymousConnections,
    };

    private static DeskSettings Copy(DeskSettings settings) => new()
    {
        QuickDesk = settings.QuickDesk,
        DisplayName = settings.DisplayName,
        MaxDevicesPerAccount = settings.MaxDevicesPerAccount,
        QuickDeskUnattended = settings.QuickDeskUnattended,
        AnonymousConnections = settings.AnonymousConnections,
    };
}
