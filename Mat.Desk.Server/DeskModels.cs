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
// Written as JSON by a host program that keeps files: the two newer settings (step 11) are written only when they are not the default, so that a file that never had them is written back
// exactly as it was read (and an older Matgate that reads a newer file simply does not know them).
[System.Text.Json.Serialization.JsonConverter(typeof(DeskSettingsJson))]
public sealed class DeskSettings
{
    // DeskApi.QuickOn | QuickInvite | QuickOff. A server that never set it: on.
    public string QuickDesk { get; set; } = DeskApi.QuickOn;

    // The name an app shows for this server ("Support Schmoldt IT"). Empty: "Matgate".
    public string DisplayName { get; set; } = "";

    // Step 11 A: how many installed devices one account may have (devices an app or QuickDesk set up for it): 1 to DeskApi.MaxDevicesPerAccountLimit; a file from before says nothing: 25.
    public int MaxDevicesPerAccount { get; set; } = DeskApi.DefaultMaxDevicesPerAccount;

    // Step 11 B: "Dauerhafter Zugriff aus QuickDesk" - a supporter may offer it in a running QuickDesk session (feature "quickdesk-unattended"). A file from before says nothing: on.
    public bool QuickDeskUnattended { get; set; } = true;

    // Step 13: "Anonyme Verbindungen" - a viewer without an account may connect to a QuickDesk host with its id and password (feature "anonymous", at most DeskApi.AnonymousLimit a connection).
    // Off unless the administrator switches it on; a file from before says nothing: off.
    public bool AnonymousConnections { get; set; }

    public static int NormalizeMaxDevices(int value) => value < 1 ? DeskApi.DefaultMaxDevicesPerAccount : Math.Min(value, DeskApi.MaxDevicesPerAccountLimit);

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

    // Step 11: the address the person (or, for a permit, the installer) came from - written for device and permanent-access lines; not written when empty, so an older line looks as it did.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Address { get; set; }

    // Step 11: more about a line of a device or of permanent access - the device's origin ("thixdesk", "quickdesk") for "Desk device ..." lines. Not written when empty.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; set; }

    // Step 13: the viewer had no account (UserName is then DeskApi.AnonymousViewer and Address is set). Not written when false.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Anonymous { get; set; }

    // Step 13: how the session ended ("closed", "time_limit", "admin", "gone", ...) - written for anonymous sessions and those of a relay node, else not at all.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EndReason { get; set; }

    // Step 13: the relay node the session ran on (its name); null for a session on this server.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Node { get; set; }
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

    // The account of the viewer (step 11: a permit is bound to the supporter who offered it).
    public Guid ViewerId { get; internal set; }

    public DateTimeOffset Started { get; internal set; }

    public string? Mode { get; internal set; }

    // The mode the session was let in with (the first one set).
    public string? StartMode { get; internal set; }

    // Control was granted during a session that began in "view".
    public bool ControlGranted { get; internal set; }

    // Step 13: the session's id (an administrator ends a session by it: DeskNodes.Close); null for one begun without it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Session { get; internal set; }

    // Step 13: the viewer has no account; the session ends at Until (null: no limit, or not accepted yet); Node: the relay node it runs on (null: this server).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Anonymous { get; internal set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Until { get; internal set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Node { get; internal set; }
}

// The JSON form of DeskSettings (see there): quickDesk and displayName always, maxDevicesPerAccount, quickDeskUnattended and anonymousConnections (step 13) when they differ from the defaults. Unknown names are skipped.
internal sealed class DeskSettingsJson : System.Text.Json.Serialization.JsonConverter<DeskSettings>
{
    public override DeskSettings Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        var settings = new DeskSettings();
        if (reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
        {
            throw new System.Text.Json.JsonException("The desk settings are an object.");
        }

        while (reader.Read() && reader.TokenType != System.Text.Json.JsonTokenType.EndObject)
        {
            var name = reader.GetString() ?? "";
            reader.Read();
            switch (name.ToLowerInvariant())
            {
                case "quickdesk" when reader.TokenType == System.Text.Json.JsonTokenType.String:
                    settings.QuickDesk = reader.GetString() ?? "";
                    break;
                case "displayname" when reader.TokenType == System.Text.Json.JsonTokenType.String:
                    settings.DisplayName = reader.GetString() ?? "";
                    break;
                case "maxdevicesperaccount" when reader.TokenType == System.Text.Json.JsonTokenType.Number:
                    settings.MaxDevicesPerAccount = reader.TryGetInt32(out var max) ? max : DeskApi.DefaultMaxDevicesPerAccount;
                    break;
                case "quickdeskunattended" when reader.TokenType is System.Text.Json.JsonTokenType.True or System.Text.Json.JsonTokenType.False:
                    settings.QuickDeskUnattended = reader.GetBoolean();
                    break;
                case "anonymousconnections" when reader.TokenType is System.Text.Json.JsonTokenType.True or System.Text.Json.JsonTokenType.False:
                    settings.AnonymousConnections = reader.GetBoolean();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        return settings;
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, DeskSettings value, System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("quickDesk", value.QuickDesk);
        writer.WriteString("displayName", value.DisplayName);
        if (value.MaxDevicesPerAccount != DeskApi.DefaultMaxDevicesPerAccount)
        {
            writer.WriteNumber("maxDevicesPerAccount", value.MaxDevicesPerAccount);
        }

        if (!value.QuickDeskUnattended)
        {
            writer.WriteBoolean("quickDeskUnattended", false);
        }

        if (value.AnonymousConnections)
        {
            writer.WriteBoolean("anonymousConnections", true);
        }

        writer.WriteEndObject();
    }
}
