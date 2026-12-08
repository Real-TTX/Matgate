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
