using System.Diagnostics;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace Matgate.Agent.Setup;

// Installs the agent the way MatMon installs its agent: the exe copies itself to Program Files, the
// configuration lives in ProgramData behind an ACL, one named firewall rule, an entry in "Apps &
// Features" - and uninstall takes every one of them away again.
public static class Installer
{
    // The names of an agent of the Mat family (AGENT-01): service and display name "Matgate Agent", the program matgate-agent.exe, the
    // tray's autostart value "Matgate Agent Tray", the data in %ProgramData%\Matgate Agent, the status pipe matgate-agent-status
    // (AgentStatus), the Start menu and Installed apps "Matgate Agent".
    public const string ProductName = "Matgate Agent";
    private const string TaskName = "Matgate Agent";
    public const string ServiceName = "Matgate Agent";
    // The name of the service up to version 0.7. An installation from then keeps it until the setup runs again, which replaces it;
    // until then start, stop and restart find it under this name.
    private const string LegacyServiceName = "MatgateAgent";
    private const string FirewallRule = "Matgate Agent";
    private const string TrayRunValue = "Matgate Agent Tray";
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MatgateAgent";
    private const string SystemPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string SasPolicy = "SoftwareSASGeneration";
    private const string SasBefore = "MatgateAgentSasBefore";

    public static string ProgramFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ProductName);

    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ProductName);

    public static string InstalledExe => Path.Combine(ProgramFolder, "matgate-agent.exe");

    public static string ConfigPath => Path.Combine(DataFolder, "matgate-agent.json");

    // The installed settings, to start the dialog from - a second setup is an update.
    public static SetupOptions? FindExisting()
    {
        using var key = Registry.LocalMachine.OpenSubKey(UninstallKey);
        if (key is null)
        {
            return null;
        }

        var options = new SetupOptions
        {
            Port = key.GetValue("MatgateAgentPort") is int port ? port : 7488,
            Mode = key.GetValue("MatgateAgentMode") as string ?? "user",
            Account = key.GetValue("MatgateAgentAccount") as string ?? "",
            OpenFirewall = (key.GetValue("MatgateAgentFirewall") as int? ?? 1) == 1,
            Version = key.GetValue("DisplayVersion") as string ?? "",
        };
        using (var run = Registry.LocalMachine.OpenSubKey(RunKey))
        {
            options.Tray = run?.GetValue(TrayRunValue) is not null;
        }
        try
        {
            if (File.Exists(ConfigPath))
            {
                var config = AgentConfig.LoadOrCreate(ConfigPath, out _);
                options.Roots = config.Roots;
                options.Claude = config.Terminals.Any(t => t.Id == "claude" && t.Enabled);
                options.PowerShell = config.Terminals.Any(t => t.Id == "powershell" && t.Enabled);
                options.AutoUpdate = config.AutoUpdate;
                options.Screen = config.Screen;
                options.Tunnel = config.Tunnel;
                options.MatgateUrl = config.MatgateUrl;
                options.Desk = config.DeskManaged;
                options.Origin = config.DeskOrigin;
                options.Supporter = config.DeskSupporter;
                options.ServerName = config.DeskServerName;
                options.CurrentLogo = AgentLogo.Find(config, DataFolder)?.Path ?? "";
            }
        }
        catch (UnauthorizedAccessException)
        {
            // A service's settings are for administrators; the tray of a normal user gets along without them.
        }

        return options;
    }

    public sealed record Result(string Token, string Fingerprint, int Port, bool Listening);

    public static Result Install(SetupOptions options, Action<string> log)
    {
        var service = options.Mode == "service";
        var runAccount = service ? (WindowsNative.IsLocalSystem(options.Account) ? "LocalSystem" : WindowsNative.Qualify(options.Account)) : WindowsNative.InteractiveUser();
        log($"Installing {ProductName} to {ProgramFolder}, settings in {DataFolder}.");
        log(service ? $"Runs as a Windows service under {runAccount}." : $"Starts at logon as {runAccount}.");
        if (options.Port is < 1 or > 65535)
        {
            throw new InvalidOperationException("The port must be between 1 and 65535.");
        }

        if (service && runAccount != "LocalSystem" && !options.DryRun)
        {
            // Before anything is changed: a wrong password must not leave a half-installed agent behind.
            WindowsNative.CheckPassword(runAccount, options.Password);
        }

        if (options.DryRun)
        {
            log("Dry run - nothing changed.");
            return new Result("", "", options.Port, false);
        }

        StopRunning(log);

        // The program. Published, it is this one file - and it may sit in the Downloads folder, whose other
        // files are none of the setup's business. Only a development build brings its folder along.
        Directory.CreateDirectory(ProgramFolder);
        var source = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var singleFile = string.IsNullOrEmpty(typeof(Installer).Assembly.Location);
        if (singleFile)
        {
            if (!string.Equals(Path.GetFullPath(Environment.ProcessPath!), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(Environment.ProcessPath!, InstalledExe, overwrite: true);
            }
        }
        else if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(ProgramFolder), StringComparison.OrdinalIgnoreCase))
        {
            foreach (var file in Directory.GetFiles(source))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("matgate-agent.json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || name.StartsWith("agent.log", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                File.Copy(file, Path.Combine(ProgramFolder, name), overwrite: true);
            }
        }

        // The agent replaces its own program on an update, so its account may write the program folder
        // (in user mode it is the user; LocalSystem may anyway).
        if (runAccount != "LocalSystem")
        {
            var programSecurity = new DirectoryInfo(ProgramFolder).GetAccessControl();
            programSecurity.AddAccessRule(new FileSystemAccessRule(new NTAccount(runAccount), FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(ProgramFolder).SetAccessControl(programSecurity);
        }

        // The settings: token, certificate, folders. Readable only by Windows itself, administrators and
        // the account the agent runs as - the token is the only key to the machine.
        Directory.CreateDirectory(DataFolder);
        SecureFolder(DataFolder, runAccount);
        var config = AgentConfig.LoadOrCreate(ConfigPath, out _);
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

        if (config.DetachedSessionMinutes == 60)
        {
            config.DetachedSessionMinutes = 0;
        }
        if (options.Roots.Count > 0)
        {
            config.Roots = options.Roots;
        }

        if (options.Logo is { Length: > 0 } picture)
        {
            config.Logo = AgentLogo.Store(picture, DataFolder);
            log("Logo for Matgate: " + Path.GetFileName(picture));
        }
        else if (options.Logo is not null)
        {
            AgentLogo.Remove(DataFolder);
            config.Logo = "";
        }

        SetTerminal(config, "claude", "Claude Code", "cmd.exe /c claude", options.Claude);
        SetTerminal(config, "powershell", "PowerShell", "powershell.exe -NoLogo", options.PowerShell);
        config.Save(ConfigPath);
        var certificate = AgentCertificate.LoadOrCreate(config, DataFolder);
        var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);

        // One named rule: a changed port or an unticked box replaces it instead of piling rules up.
        Run("netsh", ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule], log, ignoreFailure: true);
        if (options.OpenFirewall)
        {
            Run("netsh", ["advfirewall", "firewall", "add", "rule", "name=" + FirewallRule, "dir=in", "action=allow", "protocol=TCP",
                "localport=" + options.Port, "program=" + InstalledExe], log);
        }

        var commandLine = $"\"{InstalledExe}\" run";
        if (service)
        {
            RemoveLogonTask(log);
            RemoveLegacyService(log);
            if (runAccount != "LocalSystem")
            {
                WindowsNative.GrantServiceLogonRight(runAccount);
            }

            WindowsNative.CreateOrUpdateService(ServiceName, ProductName, commandLine,
                runAccount == "LocalSystem" ? "LocalSystem" : runAccount,
                runAccount == "LocalSystem" ? "" : options.Password);
            Run("sc.exe", ["description", ServiceName, "Matgate agent - offers files, programs and the screen of this machine to Matgate."], log);
            Run("sc.exe", ["failure", ServiceName, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/60000"], log);
            if (runAccount == "LocalSystem" && options.Screen)
            {
                AllowSecureAttention(log);
            }

            Run("sc.exe", ["start", ServiceName], log);
        }
        else
        {
            RemoveService(log);
            // At logon, as that user, with the user's own rights - Claude Code finds its login there.
            // Defined as XML: the schtasks switches alone would stop the agent on battery power and after
            // three days, and would want the user's password.
            var definition = Path.Combine(Path.GetTempPath(), "matgate-agent-task-" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(definition, LogonTaskXml(runAccount), System.Text.Encoding.Unicode);
            try
            {
                Run("schtasks", ["/Create", "/F", "/TN", TaskName, "/XML", definition], log);
            }
            finally
            {
                File.Delete(definition);
            }
            Run("schtasks", ["/Run", "/TN", TaskName], log);
        }

        WriteUninstallEntry(options, runAccount);
        SetTray(options.Tray, log);
        var listening = WaitForPort(options.Port, TimeSpan.FromSeconds(20));
        log(listening ? $"The agent listens on port {options.Port}." : $"The agent did not answer on port {options.Port} yet - see {Path.Combine(DataFolder, "agent.log")}.");
        return new Result(config.Token, fingerprint, options.Port, listening);
    }

    // The service of this installation: "Matgate Agent", or "MatgateAgent" of an installation of version 0.7 or older; null in user
    // mode or when there is none.
    public static string? InstalledServiceName()
    {
        foreach (var name in new[] { ServiceName, LegacyServiceName })
        {
            try
            {
                using var controller = new System.ServiceProcess.ServiceController(name);
                _ = controller.Status;
                return name;
            }
            catch (InvalidOperationException)
            {
                // No service by that name.
            }
        }

        return null;
    }

    // What the service is doing right now (the tray shows a service that starts or stops as waiting); null without a service.
    public static System.ServiceProcess.ServiceControllerStatus? ServiceStatus()
    {
        if (InstalledServiceName() is not { } name)
        {
            return null;
        }

        try
        {
            using var controller = new System.ServiceProcess.ServiceController(name);
            return controller.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // The tray's "Dienst starten ...": the service, or the logon task.
    public static bool Start(Action<string> log)
    {
        var mode = FindExisting()?.Mode;
        if (mode is null)
        {
            log("The agent is not installed.");
            return false;
        }

        if (mode == "service")
        {
            Run("sc.exe", ["start", InstalledServiceName() ?? ServiceName], log);
        }
        else
        {
            Run("schtasks", ["/Run", "/TN", TaskName], log);
        }

        return true;
    }

    // The tray's "Dienst beenden ...": the agent stops, the icons in the notification area keep running and show it stopped (AGENT-04
    // the other way round: stopping the service never takes the tray with it).
    public static bool Stop(Action<string> log)
    {
        if (FindExisting() is null)
        {
            log("The agent is not installed.");
            return false;
        }

        StopRunning(log, keepTrays: true);
        return true;
    }

    // The tray's "Dienst neu starten ...": stopped and started again.
    public static bool Restart(Action<string> log) => Stop(log) && Start(log);

    public static void Uninstall(bool keepConfig, Action<string> log)
    {
        log($"Removing {ProductName}.");
        StopRunning(log);
        RemoveService(log);
        RemoveLogonTask(log);
        Run("netsh", ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule], log, ignoreFailure: true);
        SetTray(false, log);
        RestoreSecureAttention(log);
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);

        if (!keepConfig && Directory.Exists(DataFolder))
        {
            Directory.Delete(DataFolder, recursive: true);
            log("Settings, token and certificate deleted.");
        }

        // The program folder last. When this very exe runs from it, a short-lived cmd removes it after
        // this process has ended.
        if (Directory.Exists(ProgramFolder))
        {
            if (AppContext.BaseDirectory.StartsWith(ProgramFolder, StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{ProgramFolder}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
            }
            else
            {
                Directory.Delete(ProgramFolder, recursive: true);
            }
        }

        log($"{ProductName} removed.");
    }

    // Ctrl+Alt+Del from the screen: Windows takes it from a service only where the policy SoftwareSASGeneration
    // allows services (bit 1). What was there before is noted, and uninstall puts it back.
    private static void AllowSecureAttention(Action<string> log)
    {
        using var policy = Registry.LocalMachine.CreateSubKey(SystemPolicyKey);
        var before = policy.GetValue(SasPolicy) as int?;
        if (((before ?? 0) & 1) != 0)
        {
            return;
        }

        using (var uninstall = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            if (uninstall.GetValue(SasBefore) is null)
            {
                uninstall.SetValue(SasBefore, before ?? -1, RegistryValueKind.DWord);
            }
        }

        policy.SetValue(SasPolicy, (before ?? 0) | 1, RegistryValueKind.DWord);
        log("  Strg+Alt+Entf aus dem Dienst: erlaubt");
    }

    private static void RestoreSecureAttention(Action<string> log)
    {
        using var uninstall = Registry.LocalMachine.OpenSubKey(UninstallKey);
        if (uninstall?.GetValue(SasBefore) is not int before)
        {
            return;
        }

        using var policy = Registry.LocalMachine.CreateSubKey(SystemPolicyKey);
        if (before < 0)
        {
            policy.DeleteValue(SasPolicy, throwOnMissingValue: false);
        }
        else
        {
            policy.SetValue(SasPolicy, before, RegistryValueKind.DWord);
        }

        log("  Strg+Alt+Entf-Richtlinie: wie vorher");
    }

    // Stops the service (and waits for it: "sc stop" only asks), the logon task and whatever else runs from the program folder - the
    // icons in the notification area too, unless keepTrays (they run from the same file, and a setup has to replace it).
    private static void StopRunning(Action<string> log, bool keepTrays = false)
    {
        foreach (var name in new[] { ServiceName, LegacyServiceName })
        {
            try
            {
                using var controller = new System.ServiceProcess.ServiceController(name);
                if (controller.Status != System.ServiceProcess.ServiceControllerStatus.Stopped)
                {
                    if (controller.CanStop)
                    {
                        controller.Stop();
                    }

                    controller.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
            {
                // No such service, or it did not stop in time: what still runs is ended below.
            }
        }

        Run("schtasks", ["/End", "/TN", TaskName], log, ignoreFailure: true, quiet: true);
        foreach (var process in Process.GetProcessesByName("matgate-agent"))
        {
            try
            {
                if (keepTrays && WindowsNative.CommandLine(process.Id) is { } commandLine && commandLine.TrimEnd().EndsWith(" tray", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (process.Id != Environment.ProcessId && (process.MainModule?.FileName ?? "").StartsWith(ProgramFolder, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(10000);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    // The service of version 0.7 and older goes before the new one is made: both have the display name "Matgate Agent", which Windows
    // takes only once - and a service that is deleted stays until nobody holds it open any more.
    private static void RemoveLegacyService(Action<string> log)
    {
        Run("sc.exe", ["delete", LegacyServiceName], log, ignoreFailure: true, quiet: true);
        for (var i = 0; i < 40 && System.ServiceProcess.ServiceController.GetServices().Any(s => s.ServiceName.Equals(LegacyServiceName, StringComparison.OrdinalIgnoreCase)); i++)
        {
            Thread.Sleep(250);
        }
    }

    private static void RemoveService(Action<string> log)
    {
        foreach (var name in new[] { ServiceName, LegacyServiceName })
        {
            Run("sc.exe", ["stop", name], log, ignoreFailure: true, quiet: true);
            Run("sc.exe", ["delete", name], log, ignoreFailure: true, quiet: true);
        }
    }

    private static void RemoveLogonTask(Action<string> log)
    {
        Run("schtasks", ["/Delete", "/F", "/TN", TaskName], log, ignoreFailure: true, quiet: true);
    }

    private static string LogonTaskXml(string account)
    {
        var user = System.Security.SecurityElement.Escape(account);
        var exe = System.Security.SecurityElement.Escape(InstalledExe);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Matgate agent - offers files and programs of this machine to Matgate.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>
                <Hidden>false</Hidden>
              </Settings>
              <Actions Context="Author"><Exec><Command>{exe}</Command><Arguments>run</Arguments></Exec></Actions>
            </Task>
            """;
    }

    public static string StartMenuShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), ProductName + ".lnk");

    // The icon in the notification area: started at every logon (all users, like MatMon's tray) and
    // from a Start menu entry; started right away for whoever is signed in.
    private static void SetTray(bool enabled, Action<string> log)
    {
        using (var run = Registry.LocalMachine.CreateSubKey(RunKey))
        {
            if (enabled)
            {
                run.SetValue(TrayRunValue, $"\"{InstalledExe}\" tray");
            }
            else
            {
                run.DeleteValue(TrayRunValue, throwOnMissingValue: false);
            }
        }

        if (!enabled)
        {
            File.Delete(StartMenuShortcut);
            return;
        }

        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(StartMenuShortcut);
            shortcut.TargetPath = InstalledExe;
            shortcut.Arguments = "tray";
            shortcut.Description = "Matgate Agent - Status und Verbindungsdaten";
            shortcut.IconLocation = InstalledExe + ",0";
            shortcut.Save();
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            log("  Start menu entry: " + exception.Message);
        }

        // Explorer opens the shortcut as the signed-in user - this process runs elevated, and the icon
        // must not.
        if (File.Exists(StartMenuShortcut))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{StartMenuShortcut}\"") { UseShellExecute = false });
        }

        log("  Symbol im Infobereich: eingerichtet");
    }

    private static void SetTerminal(AgentConfig config, string id, string title, string command, bool enabled)
    {
        var terminal = config.Terminals.FirstOrDefault(t => t.Id == id);
        if (terminal is null)
        {
            config.Terminals.Add(new AgentTerminal { Id = id, Title = title, Command = command, Enabled = enabled });
        }
        else
        {
            terminal.Enabled = enabled;
        }
    }

    private static void SecureFolder(string folder, string runAccount)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        if (runAccount != "LocalSystem")
        {
            security.AddAccessRule(new FileSystemAccessRule(new NTAccount(runAccount), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        new DirectoryInfo(folder).SetAccessControl(security);
    }

    // "Matgate Agent – Fernwartung durch Anna Support (Support Schmoldt IT)". The names are cleaned by the caller (no control characters, 60 at most).
    public static string DeskProgramName(string supporter, string? serverName) =>
        $"{ProductName} – Fernwartung durch {supporter}" + (string.IsNullOrWhiteSpace(serverName) ? "" : $" ({serverName})");

    private static void WriteUninstallEntry(SetupOptions options, string runAccount)
    {
        using var key = Registry.LocalMachine.CreateSubKey(UninstallKey);
        // A device that somebody else set up for a supporter says so in the list of programs, where the person at the PC finds it to remove: "Matgate Agent – Fernwartung durch <Supporter> (<Server>)".
        key.SetValue("DisplayName", options.Desk && options.Supporter is { Length: > 0 } supporter ? DeskProgramName(supporter, options.ServerName) : ProductName);
        // The four parts, as everywhere else (SETUP-07).
        key.SetValue("DisplayVersion", AgentVersion.Number);
        key.SetValue("Publisher", "Matgate");
        key.SetValue("DisplayIcon", InstalledExe + ",0");
        key.SetValue("InstallLocation", ProgramFolder);
        key.SetValue("UninstallString", $"\"{InstalledExe}\" uninstall --gui");
        key.SetValue("QuietUninstallString", $"\"{InstalledExe}\" uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(Directory.GetFiles(ProgramFolder).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        // Read back by the next setup to start from what is installed.
        key.SetValue("MatgateAgentPort", options.Port, RegistryValueKind.DWord);
        key.SetValue("MatgateAgentMode", options.Mode);
        key.SetValue("MatgateAgentAccount", options.Mode == "service" ? runAccount : "");
        key.SetValue("MatgateAgentFirewall", options.OpenFirewall ? 1 : 0, RegistryValueKind.DWord);
    }

    private static bool WaitForPort(int port, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var client = new TcpClient();
                client.Connect("127.0.0.1", port);
                return true;
            }
            catch (SocketException)
            {
                Thread.Sleep(500);
            }
        }

        return false;
    }

    private static void Run(string file, string[] arguments, Action<string> log, bool ignoreFailure = false, bool quiet = false)
    {
        var info = new ProcessStartInfo(file)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !ignoreFailure)
        {
            throw new InvalidOperationException($"{file} {arguments.FirstOrDefault()} failed: {output.Trim()}");
        }

        if (!quiet)
        {
            log($"  {file} {string.Join(' ', arguments.Take(2))}: {(process.ExitCode == 0 ? "ok" : "skipped")}");
        }
    }
}
