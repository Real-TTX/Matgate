using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Matgate.Agent.Setup;

namespace Matgate.Agent;

// Installing the agent on Linux and macOS: as the system's own service, the way it is a LocalSystem
// service on Windows - it starts with the machine, before and without anyone signing in.
//
//   Linux   the program in /opt/matgate-agent, the settings in /etc/matgate-agent (root only), a systemd unit
//           matgate-agent.service
//   macOS   the program in /usr/local/lib/matgate-agent, the settings in
//           /Library/Application Support/Matgate Agent (root only), a LaunchDaemon com.matgate.agent
//
// The service is root. Programs in a terminal run as the user named at setup (RunAs) - by default whoever
// called sudo.
public static class UnixInstaller
{
    public const string ServiceName = "matgate-agent";
    public const string LaunchLabel = "com.matgate.agent";

    public static bool Mac => OperatingSystem.IsMacOS();

    public static string ProgramFolder => Mac ? "/usr/local/lib/matgate-agent" : "/opt/matgate-agent";

    public static string DataFolder => Mac ? "/Library/Application Support/Matgate Agent" : "/etc/matgate-agent";

    public static string InstalledProgram => Path.Combine(ProgramFolder, "matgate-agent");

    public static string ConfigPath => Path.Combine(DataFolder, "matgate-agent.json");

    public static string UnitPath => Mac ? $"/Library/LaunchDaemons/{LaunchLabel}.plist" : $"/etc/systemd/system/{ServiceName}.service";

    public static bool IsRoot => Machine.IsRoot;

    // Step 11 B, macOS: there is no list of programs to remove it from, so a device that a supporter set up leaves a script a person can double-click - in the Applications folder, named for what it
    // is - that removes the agent again (after the password question). "Fernwartung entfernen - durch <Supporter>.command". Not on Linux (a desk device is offered for Windows and macOS).
    public static string RemovalScriptPath => "/Applications/Fernwartung entfernen (Matgate Agent).command";

    private static void WriteRemovalScript(SetupOptions options, Action<string> log)
    {
        if (!Mac || !options.Desk || options.Supporter is not { Length: > 0 } supporter)
        {
            return;
        }

        try
        {
            var who = supporter.Replace("'", "") + (string.IsNullOrWhiteSpace(options.ServerName) ? "" : " (" + options.ServerName.Replace("'", "") + ")");
            var script = $$"""
                #!/bin/bash
                # Matgate Agent - Fernwartung durch {{who}}
                # Dieses Programm entfernt die Fernwartung wieder: der Rechner ist danach nicht mehr ohne Nachfrage erreichbar.
                /usr/bin/osascript -e 'do shell script "\"{{InstalledProgram}}\" uninstall --desk" with administrator privileges' && echo "Die Fernwartung wurde entfernt."

                """;
            File.WriteAllText(RemovalScriptPath, script);
            File.SetUnixFileMode(RemovalScriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            log($"  Zum Entfernen: \"{RemovalScriptPath}\" (Doppelklick im Ordner Programme).");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log("  Skript zum Entfernen konnte nicht angelegt werden: " + exception.Message);
        }
    }

    // macOS: the agent at the sign-in window (see Mat.Agent's MacLoginWindow) - a LaunchAgent only for that window's session.
    public const string LoginWindowLabel = LaunchLabel + ".loginwindow";

    public static string LoginWindowAgentPath => $"/Library/LaunchAgents/{LoginWindowLabel}.plist";

    public static string LoginWindowAgent() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key><string>{LoginWindowLabel}</string>
            <key>ProgramArguments</key>
            <array>
                <string>{InstalledProgram}</string>
                <string>login-window</string>
            </array>
            <key>LimitLoadToSessionType</key><string>LoginWindow</string>
            <key>RunAtLoad</key><true/>
            <key>KeepAlive</key><true/>
            <key>ProcessType</key><string>Interactive</string>
            <key>StandardOutPath</key><string>{System.Security.SecurityElement.Escape(Path.Combine(DataFolder, "loginwindow.log"))}</string>
            <key>StandardErrorPath</key><string>{System.Security.SecurityElement.Escape(Path.Combine(DataFolder, "loginwindow.log"))}</string>
        </dict>
        </plist>

        """;

    // The icon in the notification area starts with whoever signs in: Linux through the desktop's autostart
    // folder, macOS as a LaunchAgent of the signed-in session.
    public static string TrayAutostartPath => Mac ? $"/Library/LaunchAgents/{LaunchLabel}.tray.plist" : "/etc/xdg/autostart/matgate-agent-tray.desktop";

    // What is installed, as far as whoever asks may see it: the settings are root's, so the icon of a signed-in
    // user knows that the agent is installed and little more (the rest comes from the agent's status).
    public static SetupOptions? FindExisting()
    {
        if (!File.Exists(UnitPath) && !File.Exists(InstalledProgram))
        {
            return null;
        }

        var options = new SetupOptions { Mode = "service", Tray = File.Exists(TrayAutostartPath), Version = InstalledVersion() };
        try
        {
            if (File.Exists(ConfigPath))
            {
                var config = AgentConfig.LoadOrCreate(ConfigPath, out _);
                options.Port = config.Port;
                options.Roots = config.Roots;
                options.Claude = config.Terminals.Any(t => t.Id == "claude" && t.Enabled);
                options.Shell = config.Terminals.Any(t => t.Id == "shell" && t.Enabled);
                options.AutoUpdate = config.AutoUpdate;
                options.Screen = config.Screen;
                options.Tunnel = config.Tunnel;
                options.MatgateUrl = config.MatgateUrl;
                options.RunAs = config.RunAs;
                options.MatgateUrl = config.MatgateUrl;
                options.Desk = config.DeskManaged;
                options.Origin = config.DeskOrigin;
                options.Supporter = config.DeskSupporter;
                options.ServerName = config.DeskServerName;
                options.CurrentLogo = AgentLogo.Find(config, DataFolder)?.Path ?? "";
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            // Not root: the settings stay closed.
        }

        return options;
    }

    public static SetupResult Install(SetupOptions options, Action<string> log)
    {
        var runAs = options.RunAs ?? Environment.GetEnvironmentVariable("SUDO_USER") ?? "";
        log($"Installing Matgate Agent to {ProgramFolder}, settings in {DataFolder}.");
        log(Mac ? $"Runs as a LaunchDaemon ({LaunchLabel}), started with the machine." : $"Runs as a systemd service ({ServiceName}), started with the machine.");
        log(runAs.Length > 0 && runAs != "root" ? $"Programs in a terminal run as {runAs}." : "Programs in a terminal run as root.");
        if (options.DryRun)
        {
            log("Dry run: nothing was changed.");
            return new SetupResult("", "", options.Port, false);
        }

        var source = Environment.ProcessPath ?? throw new InvalidOperationException("The program does not know where it is.");
        Stop(log);
        Directory.CreateDirectory(ProgramFolder);
        // On a Mac also the installed program itself, run again: an older version left it without the Mac's own signature.
        if (Mac || !string.Equals(Path.GetFullPath(source), InstalledProgram, StringComparison.Ordinal))
        {
            // Written beside and moved over: a program that still runs keeps its old file.
            var incoming = InstalledProgram + ".new";
            File.Copy(source, incoming, overwrite: true);
            File.SetUnixFileMode(incoming, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            if (Mac)
            {
                // Downloaded with a browser, the program carries the mark of the download, and a mark like that keeps
                // launchd from starting it. The person who ran the setup has decided already.
                RemoveQuarantine(incoming);
                // Signed with this Mac's own certificate: what macOS allows the agent stays allowed for its updates.
                MacSigning.Sign(incoming, log);
            }

            File.Move(incoming, InstalledProgram, overwrite: true);
        }

        // The settings: token, certificate, folders. For root only - the token is the only key to the machine.
        Directory.CreateDirectory(DataFolder);
        File.SetUnixFileMode(DataFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var config = AgentConfig.LoadOrCreate(ConfigPath, out var created);
        config.Port = options.Port;
        config.ListenAddress = options.ListenAddress ?? "0.0.0.0";
        config.AutoUpdate = options.AutoUpdate;
        config.Screen = options.Screen;
        config.Tunnel = options.Tunnel;
        if (options.MatgateUrl is not null)
        {
            config.MatgateUrl = options.MatgateUrl.Trim();
        }

        if (options.Token is { Length: > 0 } token)
        {
            config.Token = token;
        }

        if (options.Name is not null)
        {
            config.Name = options.Name.Trim();
        }

        if (options.RunAs is not null || created || string.IsNullOrEmpty(config.RunAs))
        {
            config.RunAs = runAs == "root" ? "" : runAs;
        }

        if (options.Roots.Count > 0)
        {
            config.Roots = options.Roots;
        }
        else if (created)
        {
            config.Roots = [new AgentRoot { Name = "Home", Path = HomeOf(config.RunAs) }];
        }

        SetTerminal(config, "claude", "Claude Code", "claude", options.Claude);
        SetTerminal(config, "shell", "Shell", "$SHELL -l", options.Shell);

        // A device an app made for a desk server: the screen and nothing else (no folders, no terminals, no tunnel). Without the flag a setup by hand makes it an ordinary agent.
        config.DeskManaged = options.Desk;
        if (options.Desk)
        {
            config.Roots = [];
            config.Tunnel = false;
            config.TunnelAllow = [];
            if (options.Origin is not null)
            {
                config.DeskOrigin = options.Origin;
            }

            if (options.Supporter is not null)
            {
                config.DeskSupporter = options.Supporter;
            }

            if (options.ServerName is not null)
            {
                config.DeskServerName = options.ServerName;
            }
        }
        else
        {
            config.DeskOrigin = "";
            config.DeskSupporter = "";
            config.DeskServerName = "";
        }

        if (options.Logo is { Length: > 0 } picture)
        {
            config.Logo = AgentLogo.Store(picture, DataFolder);
        }
        else if (options.Logo is not null)
        {
            AgentLogo.Remove(DataFolder);
            config.Logo = "";
        }

        config.Save(ConfigPath);
        File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var certificate = AgentCertificate.LoadOrCreate(config, DataFolder);
        var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);

        File.WriteAllText(UnitPath, Mac ? LaunchDaemon() : SystemdUnit());
        try
        {
            if (options.Tray)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TrayAutostartPath)!);
                File.WriteAllText(TrayAutostartPath, Mac ? TrayLaunchAgent() : TrayDesktopEntry());
            }
            else
            {
                Remove(TrayAutostartPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A machine without a desktop has no place for it, and no use.
        }

        if (Mac)
        {
            // The screen at the sign-in window too: macOS starts this agent there from the next time it shows the window.
            if (options.Screen)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LoginWindowAgentPath)!);
                File.WriteAllText(LoginWindowAgentPath, LoginWindowAgent());
            }
            else
            {
                Remove(LoginWindowAgentPath);
            }

            Run(log, "launchctl", "bootstrap", "system", UnitPath);
            Run(log, "launchctl", "kickstart", "-k", "system/" + LaunchLabel);
        }
        else
        {
            Run(log, "systemctl", "daemon-reload");
            Run(log, "systemctl", "enable", "--now", ServiceName);
        }

        WriteRemovalScript(options, log);
        var listening = WaitForAgent(config.Port);
        log(listening ? $"The agent runs and waits for Matgate on port {config.Port}." : $"Installed, but the agent does not answer on port {config.Port} yet - see {Path.Combine(DataFolder, "agent.log")}.");
        return new SetupResult(config.Token, fingerprint, config.Port, listening);
    }

    public static void Uninstall(bool keepSettings, Action<string> log)
    {
        Stop(log);
        if (!Mac)
        {
            Run(log, "systemctl", "disable", ServiceName);
        }

        Remove(UnitPath);
        Remove(TrayAutostartPath);
        Remove(RemovalScriptPath);
        if (Mac)
        {
            Remove(LoginWindowAgentPath);
        }
        if (!Mac)
        {
            Run(log, "systemctl", "daemon-reload");
        }

        // The program may be this very file: on these systems a running program's file can be removed.
        try
        {
            Directory.Delete(ProgramFolder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
        }

        if (!keepSettings)
        {
            try
            {
                MacSigning.Forget();
                Directory.Delete(DataFolder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
            }
        }

        log(keepSettings ? $"Removed. The settings stay in {DataFolder}: a later installation takes the same token." : "Removed, with its settings.");
    }

    public static bool Start(Action<string> log) => Mac
        ? Run(log, "launchctl", "kickstart", "system/" + LaunchLabel)
        : Run(log, "systemctl", "start", ServiceName);

    public static bool Stop(Action<string> log)
    {
        if (!File.Exists(UnitPath))
        {
            return true;
        }

        return Mac ? Run(log, "launchctl", "bootout", "system/" + LaunchLabel) : Run(log, "systemctl", "stop", ServiceName);
    }

    public static bool Restart(Action<string> log) => Mac
        ? Run(log, "launchctl", "kickstart", "-k", "system/" + LaunchLabel)
        : Run(log, "systemctl", "restart", ServiceName);

    private static string SystemdUnit() => $"""
        [Unit]
        Description=Matgate Agent - this machine in Matgate (files, terminals)
        After=network-online.target
        Wants=network-online.target

        [Service]
        ExecStart={InstalledProgram} run --config {ConfigPath}
        Restart=always
        RestartSec=2
        User=root
        # A new version replaces the program and ends it; the service comes up again with the new one.
        # Programs in terminals are the service's own and end with it.
        KillMode=control-group

        [Install]
        WantedBy=multi-user.target

        """;

    private static string LaunchDaemon() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key><string>{LaunchLabel}</string>
            <key>ProgramArguments</key>
            <array>
                <string>{InstalledProgram}</string>
                <string>run</string>
                <string>--config</string>
                <string>{System.Security.SecurityElement.Escape(ConfigPath)}</string>
            </array>
            <key>RunAtLoad</key><true/>
            <key>KeepAlive</key><true/>
            <key>ProcessType</key><string>Interactive</string>
        </dict>
        </plist>

        """;

    private static string TrayDesktopEntry() => $"""
        [Desktop Entry]
        Type=Application
        Name=Matgate Agent
        Comment=The Matgate agent's icon in the notification area
        Exec={InstalledProgram} tray
        Terminal=false
        NoDisplay=true
        X-GNOME-Autostart-enabled=true

        """;

    private static string TrayLaunchAgent() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key><string>{LaunchLabel}.tray</string>
            <key>ProgramArguments</key>
            <array>
                <string>{InstalledProgram}</string>
                <string>tray</string>
            </array>
            <key>RunAtLoad</key><true/>
            <key>LimitLoadToSessionType</key><string>Aqua</string>
        </dict>
        </plist>

        """;

    private static void SetTerminal(AgentConfig config, string id, string title, string command, bool enabled)
    {
        var terminal = config.Terminals.FirstOrDefault(candidate => candidate.Id == id);
        if (terminal is null)
        {
            config.Terminals.Add(new AgentTerminal { Id = id, Title = title, Command = command, Enabled = enabled });
        }
        else
        {
            terminal.Enabled = enabled;
        }
    }

    private static string HomeOf(string user)
    {
        if (user.Length > 0)
        {
            foreach (var candidate in new[] { "/home/" + user, "/Users/" + user })
            {
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    // What the installed program says it is (four parts): an older one makes the setup window an update.
    private static string InstalledVersion()
    {
        if (!File.Exists(InstalledProgram))
        {
            return "";
        }

        try
        {
            var info = new ProcessStartInfo(InstalledProgram, "--version") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(info);
            if (process is null)
            {
                return "";
            }

            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                process.Kill();
                return "";
            }

            var text = output.Result.Trim();
            return Version.TryParse(text, out _) ? text : "";
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "";
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "removexattr", SetLastError = true)]
    private static extern int RemoveAttribute(string path, string name, int options);

    private static void RemoveQuarantine(string path)
    {
        try
        {
            RemoveAttribute(path, "com.apple.quarantine", 0);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    private static bool WaitForAgent(int port)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (AgentStatus.Query(port) is not null)
            {
                return true;
            }

            Thread.Sleep(500);
        }

        return false;
    }

    private static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool Run(Action<string> log, string program, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info)!;
            var output = new StringBuilder();
            process.OutputDataReceived += (_, line) => output.AppendLine(line.Data);
            process.ErrorDataReceived += (_, line) => output.AppendLine(line.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(30000))
            {
                process.Kill();
                log($"{program} {string.Join(' ', arguments)}: no answer.");
                return false;
            }

            if (process.ExitCode != 0)
            {
                var said = output.ToString().Trim();
                log($"{program} {string.Join(' ', arguments)}: exit {process.ExitCode}{(said.Length > 0 ? " - " + said.Split('\n')[0].Trim() : "")}");
            }

            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log($"{program}: {exception.Message}");
            return false;
        }
    }
}
