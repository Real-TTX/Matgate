using Matgate.Agent;

namespace Mat.Desk.Server;

// The people who sign in with an app, and the installed devices (agents that connected themselves) they may see and use. Only the host program knows
// these - Matgate has users, rights per connection and its own pool of agent connections; MatDesk will have supporters and admins - so the library asks.
// QuickDesk hosts (the ones that registered with POST /api/desk/quick) are the library's own and not asked about here.
public interface IDeskDirectory
{
    // The person behind a user id (the owner of an app's token), whether they may sign in or not; null when there is no such person (any more).
    Task<DeskPerson?> FindPersonAsync(Guid userId, CancellationToken cancellationToken);

    // The installed devices this person may connect to that are online right now (connected themselves), for their list.
    Task<IReadOnlyList<DeskDeviceOffer>> OnlineDevicesAsync(DeskPerson person, CancellationToken cancellationToken);

    // The device behind a key (see DeskDeviceOffer.Key), opened for this person: its connection, and whether they may only watch.
    Task<DeskDeviceAccess> OpenDeviceAsync(DeskPerson person, Guid deviceKey, CancellationToken cancellationToken);

    // ---- Installed devices an app sets up (step 9.3): "Unbeaufsichtigter Zugriff" ----
    // A host program that can make a device on request (Matgate: a connection of type agent with a token of its own, owned by the person or shared with a group)
    // says so with SupportsDevices and answers the four calls; the defaults are for one that cannot (the Desk-API then does not list "unattended" among its features
    // and answers 501 to the ways below).

    bool SupportsDevices => false;

    // Whether the agent of this installed device (its key, see DeskDeviceOffer.Key) is connected right now. The library asks when a QuickDesk host registers with the fixed id of a
    // PC (step 10): while the PC's installed agent is connected, a second host with the same id is refused (409 id_in_use).
    bool IsDeviceOnline(Guid deviceKey) => false;

    // The groups this person belongs to.
    Task<IReadOnlyList<DeskGroup>> GroupsOfAsync(DeskPerson person, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DeskGroup>>([]);

    // Makes the device (or, with ReplaceKey, gives the person's own device a new token) and assigns it: to the person alone - nobody else may connect to it - or to the group.
    Task<DeskDeviceRegistration> RegisterDeviceAsync(DeskPerson person, DeskDeviceRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This host program cannot register devices.");

    // The devices this person registered.
    Task<IReadOnlyList<DeskOwnDevice>> OwnDevicesAsync(DeskPerson person, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DeskOwnDevice>>([]);

    // Takes one of the person's own devices away (its token stops working, its assignment goes); false when it is not theirs or not there.
    Task<bool> RemoveDeviceAsync(DeskPerson person, Guid deviceKey, CancellationToken cancellationToken) => Task.FromResult(false);
}

// Who signs in with an app. SeesAllSessions: may see every QuickDesk host, not only those of their own invitations (administrators, and who has the right).
public sealed record DeskPerson(Guid Id, string UserName, string DisplayName, bool IsEnabled, bool SeesAllSessions)
{
    // What the host shows the person at the machine ("Max Mustermann wants to access"): the display name, else the user name.
    public string ShownName => string.IsNullOrWhiteSpace(DisplayName) ? UserName : DisplayName;
}

// An installed device that is online: the key the host program knows it by, the name to show, and its connection.
public sealed record DeskDeviceOffer(Guid Key, string Name, AgentLink Link);

public enum DeskDeviceProblem
{
    None,

    // No such device - or not for this person: the same answer, so nobody learns which devices there are.
    NotFound,

    // The person may see the device but not control it.
    Forbidden,

    // The device cannot be reached right now (Message says why).
    Unreachable,
}

// The result of opening a device. Link, Name and WatchOnly are set when Problem is None.
public sealed record DeskDeviceAccess(DeskDeviceProblem Problem, string Name = "", AgentLink? Link = null, bool WatchOnly = false, string? Message = null);

// ---- Installed devices an app sets up ("Unbeaufsichtigter Zugriff", docs/thixdesk-plan.md step 9.3) ----

// A group the person belongs to: a device may be assigned to it instead of to the person alone.
public sealed record DeskGroup(Guid Id, string Name);

// What the person asked to register. Name and Os are cleaned by the library. GroupId: for this group (the person must be a member); ReplaceKey: the key of the person's own
// device that gets a new token (DeskDeviceRegistration.Key of the first time).
public sealed record DeskDeviceRequest(string Name, string Os, Guid? GroupId, Guid? ReplaceKey, string InstallId = "");

public enum DeskDeviceRegistrationOutcome
{
    Registered,

    // The person has as many devices as one person may (see DeskDeviceLimits.PerPerson).
    TooMany,

    // No such group - or the person is not in it: the same answer.
    UnknownGroup,

    // No such device among the person's own.
    UnknownDevice,

    // The person may not make a device of this kind (the host program's rights: a device of one's own, one for a group).
    NotAllowed,
}

// The device the host program made: the key it knows it by, the token the agent attaches with, the name, and the group it was given to (null: to the person).
public sealed record DeskDeviceRegistration(DeskDeviceRegistrationOutcome Outcome, Guid Key = default, string Token = "", string Name = "", string? GroupName = null);

// A device the person registered, for their list. Online: its agent is connected right now.
public sealed record DeskOwnDevice(Guid Key, string Name, string Os, bool Online, string? GroupName, string InstallId = "");

public static class DeskDeviceLimits
{
    // The devices one person may have registered through an app.
    public const int PerPerson = 10;
}
