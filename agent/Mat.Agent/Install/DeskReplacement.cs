using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Install;

// An agent that is already set up on this PC as a device for a desk server (AgentConfig.DeskManaged): where it connects, where it came from (DeviceOrigins), who set it up and for which server.
public sealed record InstalledDesk(string? Server, string? Origin, string? Supporter, string? ServerName);

// Step 11 B, "Dauerhafter Zugriff aus QuickDesk" and ThixDesk's "Unbeaufsichtigter Zugriff" share one agent per PC: setting up a device replaces the one that is there. A device of somebody else
// (another supporter, another server, the customer's own access from ThixDesk) is not replaced silently: the setup says no (exit code 9) unless it is told with --replace that the person at
// the PC knew (QuickDesk's dialog names what is replaced; ThixDesk asks its user). The old device stays in the list of its server - an agent's token cannot remove it - and its supporter can.
public static class DeskReplacement
{
    // The same device set up once more (same server, same kind, same supporter) is not a replacement: the setup may run again (an update, a repair).
    public static bool Replaces(InstalledDesk existing, Uri server, string? origin, string? supporter)
    {
        var sameServer = Uri.TryCreate(existing.Server?.Trim(), UriKind.Absolute, out var old)
            && string.Equals(old.Host, server.Host, StringComparison.OrdinalIgnoreCase) && old.Port == server.Port;
        return !(sameServer && KindOf(existing.Origin) == KindOf(origin) && string.Equals(Clean(existing.Supporter), Clean(supporter), StringComparison.OrdinalIgnoreCase));
    }

    // A setup before step 11 left no origin: that was ThixDesk's.
    private static string KindOf(string? origin) => origin == DeviceOrigins.QuickDesk ? DeviceOrigins.QuickDesk : DeviceOrigins.ThixDesk;

    private static string Clean(string? text) => (text ?? "").Trim();

    // What the person is told: "Anna Meier (Matgate)", or - for a device that ThixDesk set up for the person themselves - the server it belongs to.
    public static string Describe(string? supporter, string? serverName)
    {
        var who = Clean(supporter);
        var where = Clean(serverName);
        return who.Length > 0 && where.Length > 0 ? $"{who} ({where})" : who.Length > 0 ? who : where.Length > 0 ? where : "eine bestehende Fernwartung";
    }

    // The status pipe of the installed agent (every signed-in user may read it, no secret in it): its name as AgentStatus names it.
    private static string PipeName => OperatingSystem.IsWindows() ? "matgate-agent-status" : "/tmp/matgate-agent-status";

    // What an agent on this PC means for a new device: null when nothing is installed or the agent is an ordinary one (the setup itself refuses to overwrite that); otherwise the words for the dialog -
    // "Anna Meier (Matgate)" when the installed agent says it is a device for a desk server, and a general sentence when it is installed but does not answer (it may be stopped).
    public static string? ExistingDescription()
    {
        if (!ElevatedAgent.IsInstalled)
        {
            return null;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.In);
            client.Connect(500);
            using var reader = new StreamReader(client, Encoding.UTF8);
            using var status = JsonDocument.Parse(reader.ReadToEnd());
            var root = status.RootElement;
            if (!(root.TryGetProperty("Desk", out var desk) && desk.ValueKind == JsonValueKind.True))
            {
                return null;
            }

            return Describe(Text(root, "Supporter"), Text(root, "ServerName"));
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or JsonException or UnauthorizedAccessException)
        {
            return "die bestehende Einrichtung des Matgate-Agents auf diesem PC";
        }

        static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
