using Mat.Remote.Contracts.Desk;

namespace Mat.Desk.Server;

// An invitation (Matgate: desk-invites.json): a supporter makes a short code, and the QuickDesk program that carries it in its name shows up in the
// supporter's list at once. It counts seven days.
public sealed class DeskInvite
{
    public string Code { get; set; } = "";

    public Guid UserId { get; set; }

    // Whom it is for ("Frau Müller"), for the supporter's list.
    public string Note { get; set; } = "";

    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset Expires { get; set; }
}

// How the server treats QuickDesk and what it calls itself (Matgate: desk-settings.json): Administration -> Remote maintenance.
public sealed class DeskSettings
{
    // DeskApi.QuickOn | QuickInvite | QuickOff. A server that never set it: on.
    public string QuickDesk { get; set; } = DeskApi.QuickOn;

    // The name an app shows for this server ("Support Schmoldt IT"). Empty: "Matgate".
    public string DisplayName { get; set; } = "";

    public static string NormalizeMode(string? mode) =>
        mode is DeskApi.QuickOn or DeskApi.QuickInvite or DeskApi.QuickOff ? mode : DeskApi.QuickOn;

    public static string CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        return clean.Length > 60 ? clean[..60].Trim() : clean;
    }
}

// One line of the desk journal (Matgate: desk-log.json): who watched which host, from when to when, and how the person at the machine answered.
public sealed class DeskLogEntry
{
    public string Kind { get; set; } = "Desk session";

    public DateTimeOffset Started { get; set; }

    public DateTimeOffset? Ended { get; set; }

    public Guid UserId { get; set; }

    public string UserName { get; set; } = "";

    public string DeskId { get; set; } = "";

    public string HostName { get; set; } = "";

    // "quick" | "device"
    public string HostKind { get; set; } = "quick";

    // "accepted" | "declined" | "password" | "busy" | "timeout" | "gone" | "view_unsupported" | "none" (no answer: the viewer left first)
    public string Outcome { get; set; } = "none";

    // The mode the session started in (DeskModes.View / DeskModes.Control); null in a line from before the modes existed. Neither this nor ControlGranted is written when it is the default,
    // so that a line written before and a line written now look the same unless a mode was involved.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; set; }

    // The viewer got control during a session that started in "view" (and may have lost it again).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ControlGranted { get; set; }
}

// The fixed Desk-ID of a PC (step 10), as the server keeps it: only the hash of the PC's key (PcKey.Hash), never the key. "LastUsed": the last time a host of this PC registered or
// connected or a viewer connected to it - 90 days after that without any, the id expires (DeskRegistry.Cleanup).
public sealed class DeskPcId
{
    public string KeyHash { get; set; } = "";

    public string DeskId { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset LastUsed { get; set; }

    // A person looked at this PC and its host said yes (an accepted viewer session): something only a signed-in person can bring about, unlike a registration or a connection,
    // which anybody can make. A full table drops only entries that are not proven (DeskRegistry.MaxPcIds). A store that does not keep the field loses nothing but that protection.
    public bool Proven { get; set; }

    // The last use that was written to the store (writing at most once an hour for a use that only repeats).
    [System.Text.Json.Serialization.JsonIgnore]
    internal DateTimeOffset Saved { get; set; }
}

// An id that expired (step 10): the hash of it (PcKey.HashId) and when - it is not given to another PC for a year (DeskApi.IdBarTime).
public sealed class DeskRetiredId
{
    public string IdHash { get; set; } = "";

    public DateTimeOffset Retired { get; set; }
}

// A session that is running (or waiting for the answer of the host) right now, for the pages of the host program. Mode is null until the host said yes.
public sealed class DeskActiveSession
{
    public string DeskId { get; internal set; } = "";

    public string HostName { get; internal set; } = "";

    public string Viewer { get; internal set; } = "";

    public DateTimeOffset Started { get; internal set; }

    public string? Mode { get; internal set; }

    // The mode the session was let in with (the first one set).
    public string? StartMode { get; internal set; }

    // Control was granted during a session that began in "view".
    public bool ControlGranted { get; internal set; }
}
