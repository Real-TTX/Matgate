using Matgate.Agent.Desk;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Install;

// "Dauerhafter Zugriff aus QuickDesk" (docs/thixdesk-plan.md, step 11 B), the PC's side: after the person said yes and the server gave the one-time permit, this loads the agent (checked against
// the manifest of its release), starts its setup with the administrator's rights - the question of Windows (UAC) or macOS (password window) is the person's second yes - and says how it ended.
// The setup (matgate-agent setup --desk --permit-file ...) trades the permit for the device itself, in the elevated process: when the question for rights is declined, nothing is traded, installed
// or left behind. The same loading and elevation as ThixDesk's "Unbeaufsichtigter Zugriff" uses (AgentPackage, ElevatedAgent), so both apps do it one way.
public static class PermanentInstaller
{
    // The arguments of the elevated setup. Neither the permit nor any token is among them (a command line can be read by every process): the permit is in permitFile, which only this user can read.
    // supporter and serverName are what the Programs list will say: "Matgate Agent – Fernwartung durch <supporter> (<serverName>)".
    // replace: the person was told that a device that is on this PC already is replaced (DeskPermanentRequest.Replaces) - without it the setup refuses to replace a device of somebody else (exit 9).
    public static IReadOnlyList<string> SetupArguments(Uri server, string machineName, string permitFile, string supporter, string serverName, bool replace = false) =>
    [
        "setup",
        "--desk",
        "--matgate-url", server.GetLeftPart(UriPartial.Path).TrimEnd('/'),
        "--name", machineName,
        "--permit-file", permitFile,
        "--supporter", supporter,
        "--server-name", serverName,
        "--origin", DeviceOrigins.QuickDesk,
        .. replace ? new[] { "--replace" } : [],
    ];

    // Installs. folder: where the app keeps the loaded agent and the short-lived permit file; userAgent: what the app calls itself towards the release. Never throws for what the person or the
    // system did: the result says (Reason "cancelled" when the question for administrator rights was declined). Cancelled by the token: OperationCanceledException.
    public static async Task<DeskPermanentResult> InstallAsync(Uri server, DeskPermanentGrant grant, string folder, string userAgent, Action<string>? log, CancellationToken cancellationToken, string? machineName = null)
    {
        AgentProgram? program = null;
        string? permitFile = null;
        try
        {
            program = await AgentPackage.EnsureAsync(folder, AgentPackage.PermitMinimumVersion, userAgent, log, cancellationToken);
            permitFile = ElevatedAgent.WriteSecretFile(Path.Combine(folder, "tmp"), grant.Permit, ".permit");
            var name = string.IsNullOrWhiteSpace(machineName) ? Environment.MachineName : machineName;
            var exit = await ElevatedAgent.RunAsync(
                program.Path,
                SetupArguments(server, name, permitFile, DeskPermanentHost.Clean(grant.Supporter, "?"), DeskPermanentHost.Clean(grant.Server, "?"), grant.Replaces is not null),
                cancellationToken,
                program.Sha256,
                log);
            return ResultOf(exit);
        }
        catch (AgentElevationDeclinedException exception)
        {
            return new DeskPermanentResult(false, DeskPermanentResult.Cancelled, exception.Message);
        }
        catch (AgentSetupException exception)
        {
            return new DeskPermanentResult(false, DeskPermanentResult.InstallFailed, exception.Message);
        }
        finally
        {
            if (permitFile is not null)
            {
                ElevatedAgent.DeleteSecretFile(permitFile, log);
            }

            program?.Dispose();
        }
    }

    // What the exit code of the setup means in words. 0 and 3 (installed, the agent does not answer yet) are both an installation.
    public static DeskPermanentResult ResultOf(int exit) => exit switch
    {
        ElevatedAgent.SetupOk or ElevatedAgent.SetupNotAnswering => new DeskPermanentResult(true),
        ElevatedAgent.SetupWouldReplace => Failed("Auf diesem PC ist schon eine andere Fernwartung eingerichtet. Sie wird nicht ersetzt, ohne dass Sie es wissen – bitte erst deren Einrichtung entfernen oder es noch einmal anbieten lassen."),
        ElevatedAgent.SetupForeignAgent => Failed("Auf diesem PC ist schon ein Matgate-Agent eingerichtet, den jemand von Hand installiert hat. Er wird nicht überschrieben – bitte erst dessen Einrichtung entfernen."),
        ElevatedAgent.SetupPermitRefused => Failed("Der Server hat die Freigabe nicht angenommen (sie ist abgelaufen oder schon benutzt). Es wurde nichts eingerichtet."),
        ElevatedAgent.SetupServerUnreachable => Failed("Der Server war nicht erreichbar. Es wurde nichts eingerichtet."),
        ElevatedAgent.SetupSessionEnded => Failed("Die Sitzung war schon zu Ende – ohne sie gilt die Freigabe nicht. Es wurde nichts eingerichtet."),
        ElevatedAgent.SetupRulesRefused => Failed("Der Server erlaubt das gerade nicht (ausgeschaltet, Grenze des Kontos erreicht oder fehlende Rechte). Es wurde nichts eingerichtet."),
        ElevatedAgent.PackageCheckFailed => Failed("Der Matgate-Agent wurde nach der Prüfung verändert – es wurde nichts eingerichtet."),
        _ => Failed($"Das Einrichten des Agents ist fehlgeschlagen (Code {exit}). Es wurde nichts eingerichtet."),
    };

    private static DeskPermanentResult Failed(string message) => new(false, DeskPermanentResult.InstallFailed, message);
}
