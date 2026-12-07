using Mat.Remote.Contracts.Desk;

namespace Matgate.Models;

// An invitation (desk-invites.json): a supporter makes a short code, and the QuickDesk program that carries it in its name shows up in the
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

// How the server treats QuickDesk and what it calls itself (desk-settings.json): Administration -> Remote maintenance.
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

// One line of the desk journal (desk-log.json): who watched which host, from when to when, and how the person at the machine answered.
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

    // "accepted" | "declined" | "password" | "busy" | "timeout" | "gone" | "none" (no answer: the viewer left first)
    public string Outcome { get; set; } = "none";
}

// What Administration -> Remote maintenance shows: the settings and the last sessions (newest first).
public sealed record DeskAdminData(DeskSettings Settings, IReadOnlyList<DeskLogEntry> Recent);
