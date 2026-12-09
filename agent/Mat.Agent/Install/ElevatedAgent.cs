using System.ComponentModel;
using System.Diagnostics;

namespace Matgate.Agent.Install;

// Runs the Matgate agent's setup with the rights of an administrator - what installing and removing a service takes. Windows asks through the user account control (the shield: "Möchten Sie
// zulassen, dass diese App Änderungen vornimmt?"), macOS through its own password dialog; nobody who cannot answer it gets anything installed. The same way for ThixDesk's "Unbeaufsichtigter
// Zugriff" and QuickDesk's "Dauerhafter Zugriff" (step 11).
// A secret (the token of the device, the one-time permit) never goes on a command line (every process of the computer can read those): it is in a file that only this user can read, which the
// agent deletes as soon as it has read it (and the caller deletes too).
public static class ElevatedAgent
{
    // Tests play the elevated process: they get the program and the arguments, and answer with its exit code.
    public static Func<string, IReadOnlyList<string>, CancellationToken, Task<int>>? RunnerForTests { get; set; }

    // Where the installed agent is - what "uninstall --desk" is run from: the program in the program folder that only administrators may write, never a copy a user could swap.
    public static string InstalledProgram => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Matgate Agent", "matgate-agent.exe")
        : "/usr/local/lib/matgate-agent/matgate-agent";

    public static Func<string>? InstalledProgramForTests { get; set; }

    public static string InstalledProgramPath => InstalledProgramForTests?.Invoke() ?? InstalledProgram;

    public static bool IsInstalled => File.Exists(InstalledProgramPath);

    // The exit code the macOS shell command reports when the copy of the program is not the checked one (nothing was run).
    public const int PackageCheckFailed = 97;

    // The exit codes of "matgate-agent setup --desk": 0 installed, 3 installed but it does not answer yet (it stays), 4 an agent somebody set up by hand is there, 5 the server refused the permit
    // (unknown, used, run out, another PC), 6 the server could not be reached, 7 the session of the permit had ended, 8 the server's rules said no (switched off, limit, rights). 9 another device is set up here and --replace was not given.
    public const int SetupOk = 0;
    public const int SetupNotAnswering = 3;
    public const int SetupForeignAgent = 4;
    public const int SetupPermitRefused = 5;
    public const int SetupServerUnreachable = 6;
    public const int SetupSessionEnded = 7;
    public const int SetupRulesRefused = 8;

    // 9: a device of somebody else (another supporter, another server, ThixDesk's own) is set up on this PC and the setup was not told with --replace that the person knew: nothing was changed.
    public const int SetupWouldReplace = 9;

    public const string DeclinedText = "Die Rückfrage nach Administratorrechten wurde abgelehnt – ohne sie lässt sich der Agent nicht als Dienst einrichten oder entfernen.";

    public const string TimeoutText = "Das Einrichten hat nicht in fünf Minuten geantwortet (wurde die Rückfrage nach Administratorrechten übersehen?).";

    private const string ExitMarker = "__exit=";

    // Runs program with arguments as an administrator and waits for it (at most five minutes: somebody has to answer the question). The exit code.
    // expectedSha256 (setup, from a folder of the user): on macOS the shell command first copies the program to a folder only root can write and checks the checksum THERE, then runs that copy - so
    // a swap in the user's folder cannot reach root. On Windows the caller holds the file (AgentProgram) while this runs. Null for the installed program (only administrators may write there).
    public static async Task<int> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken, string? expectedSha256 = null, Action<string>? log = null)
    {
        if (RunnerForTests is { } runner)
        {
            return await runner(program, arguments, cancellationToken);
        }

        return OperatingSystem.IsWindows()
            ? await RunWindowsAsync(program, arguments, cancellationToken, log)
            : await RunMacAsync(program, arguments, expectedSha256, administrator: true, cancellationToken, log);
    }

    private static async Task<int> RunWindowsAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken, Action<string>? log)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info) ?? throw new AgentSetupException("Das Einrichten konnte nicht gestartet werden.");
            await process.WaitForExitAsync(limit.Token);
            return process.ExitCode;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223 || exception.Message.Contains("canceled", StringComparison.OrdinalIgnoreCase))
        {
            // ERROR_CANCELLED: the question was answered with "Nein".
            throw new AgentElevationDeclinedException(DeclinedText);
        }
        catch (Win32Exception exception)
        {
            log?.Invoke($"Elevated start of the agent failed: {exception.Message}");
            throw new AgentSetupException("Das Einrichten mit Administratorrechten konnte nicht gestartet werden.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentSetupException(TimeoutText);
        }
    }

    // macOS: osascript with "do shell script ... with administrator privileges". AppleScript turns every exit status other than 0 into an error and osascript itself then ends with 1, so the
    // status of the agent is carried in the output (__exit=N) and read from there. The person's "Abbrechen" in the password window is error -128 on stderr. administrator false is for the test
    // on a Mac (no password window).
    public static async Task<int> RunMacAsync(string program, IReadOnlyList<string> arguments, string? expectedSha256, bool administrator, CancellationToken cancellationToken, Action<string>? log = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        Process? process = null;
        try
        {
            process = Process.Start(MacStartInfo(MacShellCommand(program, arguments, expectedSha256), administrator)) ?? throw new AgentSetupException("Das Einrichten konnte nicht gestartet werden.");
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            var parsed = ParseMacResult(await output, await errors, process.ExitCode);
            if (parsed.Declined)
            {
                throw new AgentElevationDeclinedException(DeclinedText);
            }

            return parsed.Exit;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentSetupException(TimeoutText);
        }
        finally
        {
            // A password window nobody answered would install later, with the device already taken away: it goes with its process.
            if (process is { HasExited: false })
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                {
                    log?.Invoke("The password window of the setup could not be closed: " + exception.Message);
                }
            }

            process?.Dispose();
        }
    }

    public static ProcessStartInfo MacStartInfo(string shellCommand, bool administrator)
    {
        var info = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add($"do shell script \"{shellCommand.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"{(administrator ? " with administrator privileges" : "")}");
        return info;
    }

    // The shell command of the elevated run. With a checksum: a folder of root's own (mktemp -d, mode 700), the program copied there, its sha256 checked there and only then run from there
    // (exit PackageCheckFailed when it does not match, nothing is run); the folder is removed afterwards. Whatever happens, the last line says __exit=N.
    public static string MacShellCommand(string program, IReadOnlyList<string> arguments, string? expectedSha256)
    {
        var args = string.Join(' ', arguments.Select(ShellQuote));
        if (expectedSha256 is null)
        {
            return $"{ShellQuote(program)} {args}; rc=$?; echo; echo {ExitMarker}$rc";
        }

        var name = ShellQuote(Path.GetFileName(program));
        return "rc=" + PackageCheckFailed + "; d=$(/usr/bin/mktemp -d -t matgate-agent-setup); "
            + $"if [ -n \"$d\" ] && /bin/cp {ShellQuote(program)} \"$d\"/{name} && /bin/chmod 700 \"$d\"/{name} "
            + $"&& [ \"$(/usr/bin/shasum -a 256 \"$d\"/{name} | /usr/bin/cut -d' ' -f1 | /usr/bin/tr 'A-F' 'a-f')\" = {ShellQuote(expectedSha256.ToLowerInvariant())} ]; then "
            + $"\"$d\"/{name} {args}; rc=$?; fi; "
            + "[ -n \"$d\" ] && /bin/rm -rf \"$d\"; echo; echo " + ExitMarker + "$rc";
    }

    // The agent's exit status out of what osascript printed; "declined" when the person closed the password window (AppleScript error -128, "User canceled").
    public static (int Exit, bool Declined) ParseMacResult(string output, string errors, int osascriptExit)
    {
        var at = output.LastIndexOf(ExitMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            var digits = new string(output[(at + ExitMarker.Length)..].TakeWhile(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, out var exit))
            {
                return (exit, false);
            }
        }

        if (errors.Contains("(-128)", StringComparison.Ordinal) || errors.Contains("User canceled", StringComparison.OrdinalIgnoreCase))
        {
            return (osascriptExit, true);
        }

        return (osascriptExit, false);
    }

    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    // Writes a secret (the token for the agent, the permit) into a file that only this user can read (and the system), in a folder of its own, and gives its path. DeleteSecretFile removes it
    // whatever happened.
    public static string WriteSecretFile(string folder, string secret, string extension = ".token")
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + extension);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(path, options))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(secret));
        }

        return path;
    }

    public static void DeleteSecretFile(string path, Action<string>? log = null)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("A file with a secret for the agent could not be deleted: " + exception.Message);
        }
    }

    // Secret files that a crash left behind (the app ended while the agent was being set up): deleted at the next start.
    public static void DeleteLeftoverSecretFiles(string folder, Action<string>? log = null)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(folder, "*.token").Concat(Directory.GetFiles(folder, "*.permit")))
        {
            DeleteSecretFile(file, log);
        }
    }
}
