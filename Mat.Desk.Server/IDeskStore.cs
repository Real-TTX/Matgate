namespace Mat.Desk.Server;

// Where the desk side keeps what has to outlive a restart. The host program (Matgate: JSON files in its data folder) implements it; the library
// reads everything once when it starts and writes the whole of a part when it changed, so an implementation can be as plain as a file. Most parts are written synchronously under the library's lock;
// the two big ones (the PCs' ids and the barred ids) are written outside it, one call at a time per list but possibly at the same moment as a call for another part.
// A write that fails is the implementation's to survive: Matgate keeps what it could not write in memory until the next restart, as it always did (only the tokens of apps raise the error).
//
// What a Save call gets is for the call only: a snapshot of the collection (the library goes on changing its own), and the entries in it can be the library's objects, which
// it changes later too (a device's last use, an invitation's expiry; the lists of PCs and barred ids are copies). An implementation that writes straight away (a file, a database call) needs nothing more; one that keeps
// or hands on what it got (a queue, a background write) copies it first.
//
// What the library keeps in memory only is not here: the hosts that registered (QuickDesk comes and goes; a restart loses the ids, the hosts ask for new ones).
public interface IDeskStore
{
    // The invitations (seven days each).
    IReadOnlyList<DeskInvite> LoadInvites();

    void SaveInvites(IReadOnlyList<DeskInvite> invites);

    // The fixed id of every installed device, by the key the host program knows the device under (Matgate: the id of the agent connection).
    IReadOnlyDictionary<Guid, string> LoadDeviceIds();

    void SaveDeviceIds(IReadOnlyDictionary<Guid, string> ids);

    // QuickDesk on/off/only with an invitation, and the name the apps show; a server that never set it: the defaults of DeskSettings.
    DeskSettings LoadSettings();

    void SaveSettings(DeskSettings settings);

    // The devices apps were allowed on (only the hash of the token is kept).
    IReadOnlyList<AppDevice> LoadAppDevices();

    void SaveAppDevices(IReadOnlyList<AppDevice> devices);

    // ---- The fixed Desk-ID of a PC (step 10, feature "pcid") ----
    // A host that sends its PcKey gets the same id every time, as long as the PC is used at least every 90 days. The library keeps, per PC, the hash of its key (never the key), the id
    // and the last use; and the hashes of the ids that expired, which are not given again for a year. Both are read once at the start and written as a whole when they change (the same
    // rules as the rest; the entries are the library's objects, copy them if you keep them). The defaults are for a host program that has not (yet) implemented them: the ids then live
    // in memory only and are new after a restart - a host program that wants the fixed ids stores both lists.

    IReadOnlyList<DeskPcId> LoadPcIds() => [];

    void SavePcIds(IReadOnlyList<DeskPcId> ids)
    {
    }

    IReadOnlyList<DeskRetiredId> LoadRetiredIds() => [];

    void SaveRetiredIds(IReadOnlyList<DeskRetiredId> ids)
    {
    }
}
