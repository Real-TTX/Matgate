using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Matgate.Agent;
using Matgate.Agent.Setup;
using Matgate.Agent.Ui;

// The Matgate agent: a small server on the machine that Matgate connects to - like an RDP server, with
// host, port and a password (the token). What it offers is up to the agent: Matgate asks after
// connecting and shows exactly that. One program on Windows, Linux and macOS: the agent itself, its setup
// and its icon in the notification area.
//
//   matgate-agent                      the setup window (asks for administrator rights); on a machine without
//                                      a desktop: this list
//   matgate-agent run [--config path]  the agent itself (what the service or the logon task starts)
//   matgate-agent setup [--port 7488] [--root Name=Path ...] [--no-claude] [--no-auto-update] [--no-screen]
//                       [--no-tray] [--logo picture|--no-logo] [--tunnel|--no-tunnel] [--dry-run]
//                       [--matgate-url address] [--name text] [--listen address] [--token-file file]
//                       [--desk]   a device an app sets up for a desk server: the screen only, as a service, connected to --matgate-url with the token in --token-file
//                       [--permit-file file --supporter name --server-name name --origin quickdesk]   step 11: instead of --token-file, the one-time permit of a QuickDesk session; it is
//                                  traded for the device in this elevated process; the Programs list then says "Fernwartung durch <supporter> (<server-name>)"
//                       [--replace]   with --desk: the person knows that a device of somebody else that is set up here is replaced; without it that is refused (exit code 9)
//                Windows:      [--firewall|--no-firewall] [--mode user|system|service] [--account .\name|LocalSystem]
//                              [--password pw] [--powershell]
//                Linux, macOS: [--user name] [--shell]
//   matgate-agent uninstall [--keep-config] [--gui] [--desk]
//   matgate-agent tray                 the icon in the notification area (started at sign-in)
//   matgate-agent start|stop|restart   the service or the logon task (administrator rights; what the tray asks for)
//   matgate-agent status [--port n]    what the tray sees
//   matgate-agent snapshot <dir>       every window as a picture, from sample data
//   matgate-agent desk --server <url> [--invite code] [--name PC]
//                                      share this screen through a desk server (ThixDesk, QuickDesk), ID and password on the console
//   matgate-agent icon <file> [size] [--mac]  the agent's mark as a PNG (--mac: the icon of the Mac's app)
//   matgate-agent --version
// A Mac started from Finder may add a "-psn_..." of its own: that is no command.
args = args.Where(argument => !argument.StartsWith("-psn_", StringComparison.Ordinal)).ToArray();
var command = args.FirstOrDefault() ?? "";
if (args.Length > 0)
{
    AgentLog.AttachToParentConsole();
}

// All four parts: a CI build is 0.3.2.57, and Matgate compares against exactly that.
var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0";
try
{
    switch (command)
    {
        case "":
            if (!AgentApp.HasDisplay)
            {
                PrintHelp(version);
                return 2;
            }

            return OnWindowThread(() => RunSetupWindow(uninstall: false));
        case "setup-window":
            return OnWindowThread(() => RunSetupWindow(uninstall: false));
        case "run":
        case "--config":
            await RunAgentAsync(args, version);
            return 0;
        case "setup":
        case "install":
            return RunSetup(args);
        case "uninstall":
            return OnWindowThread(() => RunUninstall(args));
        case "tray":
            return OnWindowThread(() => AgentTray.Run(args));
        case "connection-info":
            // The values for Matgate in a window of their own - what the tray opens with administrator rights where
            // the settings are not the signed-in user's to read.
            return OnWindowThread(() => AgentApp.Run((_, lifetime) =>
            {
                if (ConnectionWindow.TryCreate(out var notReadable) is not { } window)
                {
                    lifetime.Shutdown();
                    return;
                }

                window.Closed += (_, _) => lifetime.Shutdown();
                window.Show();
            }));
        case "connection-json":
            // The same values for a program to read (the tray on Linux and macOS, which asks with an administrator's rights).
            return PrintConnection();
        case "start":
            // The tray's "Dienst starten ..." (elevated): the service, or the logon task.
            return AgentInstall.Start(Console.WriteLine) ? 0 : 1;
        case "stop":
            // The tray's "Dienst beenden ..." (elevated). The tray itself keeps running and shows the agent stopped.
            return AgentInstall.Stop(Console.WriteLine) ? 0 : 1;
        case "restart":
            return AgentInstall.Restart(Console.WriteLine) ? 0 : 1;
        case "snapshot":
        case "setup-preview":
            // Draws every window into image files without showing them, from sample data (ANNA-PC) - for checking the
            // layout and for pictures that may be published.
            return OnWindowThread(() => Snapshot.Run(args.Length > 1 ? args[1] : "."));
        case "icon":
            return OnWindowThread(() => Snapshot.Icon(args.Length > 1 ? args[1] : "matgate-agent.png", args.Length > 2 && int.TryParse(args[2], out var iconSize) ? iconSize : 1024, args.Contains("--mac")));
        case "status":
            // What the tray icon sees, for a console.
            var portIndex = Array.IndexOf(args, "--port");
            var status = portIndex > 0 && portIndex + 1 < args.Length ? AgentStatus.Query(int.Parse(args[portIndex + 1])) : AgentStatus.QueryInstalled();
            Console.WriteLine(status is null ? "The agent is not running." : System.Text.Json.JsonSerializer.Serialize(status));
            return status is null ? 1 : 0;
        case "session-host":
            // A helper the agent starts where the monitor is (another Windows session, the X display, the
            // Mac's window server) - never by hand.
            return await SessionHost.RunAsync(args);
#if AGENT_WINDOWS
        case "apply-update":
            return UpdatePlugin.Run(args);
        case "screen-probe":
            // Captures and encodes for a few seconds and prints what came out - for checking a machine.
            return Matgate.Agent.Screen.ScreenProbe.Run(args);
#else
        case "as-user":
            // What the agent starts for a program in a terminal that runs as another user - never by hand.
            return UnixUser.Become(args);
        case "screen-probe":
            // Says which screen the agent would show, and captures and encodes a little of it.
            return Matgate.Agent.Unix.Screen.UnixScreenProbe.Run(args);
        case "mac-permissions":
            // What the service starts in the session of whoever is signed in at a Mac: asks for the permissions
            // the screen needs - never by hand.
            return OperatingSystem.IsMacOS() ? Matgate.Agent.Unix.Screen.MacPermissions.Run() : 2;
        case "login-window":
            // What macOS starts at a Mac's sign-in window (a LaunchAgent of that window's session): starts the
            // screen's helper there when the service asks - never by hand.
            return OperatingSystem.IsMacOS() ? Matgate.Agent.Unix.Screen.MacLoginWindow.Run() : 2;
#endif
        case "desk":
            return await RunDeskAsync(args, version);
        case "--version":
            Console.WriteLine(version);
            return 0;
        case "--help":
        case "help":
            PrintHelp(version);
            return 0;
        default:
            Console.WriteLine($"Unknown command \"{command}\". Commands: run, setup, uninstall, tray, status, desk, --version.");
            return 2;
    }
}
catch (Exception exception) when (command is "setup" or "install" or "uninstall")
{
    Console.WriteLine("Failed: " + exception.Message);
    return 1;
}

static void PrintHelp(string version)
{
    Console.WriteLine($"Matgate agent {version} ({AgentPlatform.Id})");
    Console.WriteLine(OperatingSystem.IsWindows()
        ? "  matgate-agent setup [--port 7488] [--mode user|system|service] [--root Name=C:\\Path ...]"
        : "  sudo matgate-agent setup [--port 7488] [--root Name=/path ...] [--user name] [--no-claude] [--shell]");
    Console.WriteLine("  matgate-agent uninstall [--keep-config]");
    Console.WriteLine("  matgate-agent start|stop|restart");
    Console.WriteLine("  matgate-agent run [--config path]");
    Console.WriteLine("  matgate-agent status");
    Console.WriteLine("  matgate-agent desk --server https://desk.example.com [--invite K7Q2] [--name PC]");
}

// The desk mode to try out (docs/thixdesk-plan.md, step 4): this machine's screen for a supporter through a desk server. Shows an ID and a
// password, and asks on the console before anybody sees anything. ThixDesk and QuickDesk do the same with a window (Mat.Agent's DeskHost).
static async Task<int> RunDeskAsync(string[] args, string version)
{
    string? Option(string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    if (!Uri.TryCreate(Option("--server"), UriKind.Absolute, out var server))
    {
        Console.WriteLine("Usage: matgate-agent desk --server https://desk.example.com [--invite K7Q2] [--name PC]");
        return 2;
    }

    try
    {
        Matgate.Agent.Desk.DeskHost.CheckServer(server);
    }
    catch (ArgumentException exception)
    {
        Console.WriteLine(exception.Message);
        return 2;
    }

    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Cancel();
    };
    return await new Matgate.Agent.Desk.DeskConsole(Console.In, Console.Out).RunAsync(server, Option("--invite"), Option("--name") ?? Environment.MachineName, version, stop.Token);
}

// A window needs a thread of its own kind: on Windows a single-threaded apartment (the folder picker, the
// clipboard), everywhere not the thread pool the async entry point runs on.
static int OnWindowThread(Func<int> body)
{
    var result = 0;
    Exception? failure = null;
    var thread = new Thread(() =>
    {
        try
        {
            result = body();
        }
        catch (Exception exception)
        {
            failure = exception;
        }
    });
    if (OperatingSystem.IsWindows())
    {
        thread.SetApartmentState(ApartmentState.STA);
    }

    thread.Start();
    thread.Join();
    if (failure is not null)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    return result;
}

// The setup in its window. On Windows the window itself has administrator rights (asked for when it starts)
// and does the work; on Linux and macOS it runs as the signed-in person and hands the work to a second run
// of this program with an administrator's rights - a window of root's is nothing a desktop there shows.
static int RunSetupWindow(bool uninstall)
{
    if (OperatingSystem.IsWindows() && !AgentInstall.IsElevated)
    {
        return AgentInstall.RunElevated(uninstall ? ["uninstall", "--gui"] : [], wait: false) ? 0 : 1;
    }

    // A window of its own in the Dock - the setup is what the Mac's app opens.
    return AgentApp.Run(dock: true, start: (_, lifetime) =>
    {
        var setup = AgentSetup.Create(uninstall, AgentInstall.FindExisting(), InstallFromWindow, UninstallFromWindow);
        setup.Window.Finished += (_, _) => lifetime.Shutdown();
        setup.Window.Show();
        setup.Window.Activate();
    });
}

static SetupResult InstallFromWindow(SetupOptions options, Action<string> log)
{
    if (AgentInstall.IsElevated)
    {
        return AgentInstall.Install(options, log);
    }

    // Linux and macOS, as the signed-in person: the same setup as a command, with an administrator's rights.
    // It says what it does line by line and ends with the values Matgate needs.
    SetupResult? result = null;
    var lines = new List<string>();
    var arguments = AgentInstall.SetupArguments(options);
    arguments.Add("--result-json");
    // This very program does the setup - an older one that is installed would install itself again.
    var ok = AgentInstall.RunElevated(arguments, wait: true, self: true, output: line =>
    {
        if (line.StartsWith("RESULT ", StringComparison.Ordinal))
        {
            result = System.Text.Json.JsonSerializer.Deserialize<SetupResult>(line[7..]);
        }
        else if (!string.IsNullOrWhiteSpace(line))
        {
            lines.Add(line);
            log(line);
        }
    });
    if (!ok || result is null)
    {
        throw new InvalidOperationException(lines.Count > 0
            ? lines[^1]
            : "Das Setup braucht die Rechte eines Administrators und hat sie nicht bekommen. In einem Terminal geht es so: sudo ./matgate-agent setup");
    }

    return result;
}

static void UninstallFromWindow(bool keepSettings, Action<string> log)
{
    if (AgentInstall.IsElevated)
    {
        AgentInstall.Uninstall(keepSettings, log);
        return;
    }

    var arguments = new List<string> { "uninstall" };
    if (keepSettings)
    {
        arguments.Add("--keep-config");
    }

    if (!AgentInstall.RunElevated(arguments, wait: true, log))
    {
        throw new InvalidOperationException("Das Entfernen braucht die Rechte eines Administrators und hat sie nicht bekommen.");
    }
}

static int RunSetup(string[] args)
{
    var options = new SetupOptions();
    var resultAsJson = false;
    for (var i = 1; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new InvalidOperationException($"{args[i]} needs a value.");
        switch (args[i])
        {
            case "--port": options.Port = int.Parse(Next()); break;
            case "--firewall": options.OpenFirewall = true; break;
            case "--no-firewall": options.OpenFirewall = false; break;
            case "--mode":
                // "system": a LocalSystem service - the screen also at the sign-in screen, programs as the signed-in user.
                var mode = Next();
                options.Mode = !OperatingSystem.IsWindows() || mode is "service" or "system" ? "service" : "user";
                if (mode == "system")
                {
                    options.Account = "LocalSystem";
                }

                break;
            case "--account": options.Account = Next(); break;
            case "--password": options.Password = Next(); break;
            case "--user": options.RunAs = Next(); break;
            case "--no-claude": options.Claude = false; break;
            case "--powershell": options.PowerShell = true; break;
            case "--shell": options.Shell = true; break;
            case "--no-auto-update": options.AutoUpdate = false; break;
            case "--no-screen": options.Screen = false; break;
            case "--tunnel": options.Tunnel = true; break;
            case "--no-tunnel": options.Tunnel = false; break;
            case "--logo": options.Logo = Path.GetFullPath(Next()); break;
            case "--no-logo": options.Logo = ""; break;
            case "--no-tray": options.Tray = false; break;
            case "--desk":
                // The device an app (ThixDesk) sets up for a desk server: the screen of this machine and nothing else, as a service of the system, connected to the
                // server (--matgate-url) with the token the server made (--token-file). Nothing listens for anybody but this machine, and no firewall rule is made.
                options.Desk = true;
                options.Claude = false;
                options.PowerShell = false;
                options.Shell = false;
                options.Tunnel = false;
                options.OpenFirewall = false;
                options.Mode = "service";
                options.Account = "LocalSystem";
                options.ListenAddress ??= "127.0.0.1";
                break;
            case "--matgate-url": options.MatgateUrl = Next(); break;
            case "--supporter": options.Supporter = Matgate.Agent.Desk.DeskPermanentHost.Clean(Next(), "?"); break;
            case "--server-name": options.ServerName = Matgate.Agent.Desk.DeskPermanentHost.Clean(Next(), "?"); break;
            case "--origin": options.Origin = Mat.Remote.Contracts.Desk.DeviceOrigins.Normalize(Next()); break;
            case "--replace": options.ReplaceDesk = true; break;
            case "--permit-file":
                // The one-time permit of "Dauerhafter Zugriff aus QuickDesk" (step 11): from a file that is deleted at once, like the token - never from the command line. It is traded for the device
                // below, in this elevated process, after it is certain that the setup can run at all.
                var permitFile = Next();
                options.Permit = File.ReadAllText(permitFile).Trim();
                try
                {
                    File.Delete(permitFile);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"The file with the permit could not be deleted: {exception.Message}");
                }

                break;
            case "--name": options.Name = Next(); break;
            case "--listen": options.ListenAddress = Next(); break;
            case "--token-file":
                // The token is read from a file (and the file is deleted): a command line can be read by every process on the machine.
                var tokenFile = Next();
                options.Token = File.ReadAllText(tokenFile).Trim();
                try
                {
                    File.Delete(tokenFile);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"The file with the token could not be deleted: {exception.Message}");
                }

                break;
            case "--dry-run": options.DryRun = true; break;
            case "--result-json": resultAsJson = true; break;
            case "--root":
                var value = Next();
                var separator = value.IndexOf('=');
                if (separator <= 0)
                {
                    throw new InvalidOperationException("--root expects Name=Path.");
                }

                options.Roots.Add(new AgentRoot { Name = value[..separator], Path = value[(separator + 1)..] });
                break;
            default: throw new InvalidOperationException($"Unknown option {args[i]}.");
        }
    }

    if (options.Desk)
    {
        if (!Uri.TryCreate(options.MatgateUrl?.Trim(), UriKind.Absolute, out var server) || server.Scheme is not ("https" or "http"))
        {
            Console.WriteLine("--desk needs the address of the desk server: --matgate-url https://desk.example.com");
            return 2;
        }

        if (options.Token is not { Length: >= 16 } && options.Permit is not { Length: > 0 })
        {
            Console.WriteLine("--desk needs the token the server made (--token-file <file>, at least 16 characters) or the permit of a QuickDesk session (--permit-file <file>).");
            return 2;
        }

        // An agent somebody set up by hand is not for an app to overwrite: its folders, terminals and token are theirs.
        if (!options.DryRun && AgentInstall.IsElevated && AgentInstall.FindExisting() is { Desk: false })
        {
            Console.WriteLine("A Matgate agent is already installed on this machine (not by an app). Remove it first, or use it: this setup would replace its settings.");
            return 4;
        }

        // A device of somebody else that is set up here (another supporter, another server, ThixDesk's own access): not replaced silently. The person at the PC must have known (QuickDesk's dialog
        // names it, ThixDesk asks) - then --replace is given. The same device set up once more (an update) is no replacement. Nothing is traded or changed before this.
        if (!options.DryRun && AgentInstall.IsElevated && AgentInstall.FindExisting() is { Desk: true } installed)
        {
            var kind = options.Origin ?? (options.Permit is { Length: > 0 } ? Mat.Remote.Contracts.Desk.DeviceOrigins.QuickDesk : Mat.Remote.Contracts.Desk.DeviceOrigins.ThixDesk);
            var old = new Matgate.Agent.Install.InstalledDesk(installed.MatgateUrl, installed.Origin, installed.Supporter, installed.ServerName);
            if (Matgate.Agent.Install.DeskReplacement.Replaces(old, server, kind, options.Supporter))
            {
                var oldName = Matgate.Agent.Install.DeskReplacement.Describe(old.Supporter, old.ServerName);
                if (!options.ReplaceDesk)
                {
                    Console.WriteLine($"This machine is already set up for remote maintenance by {oldName}. Nothing was changed - run the setup with --replace to replace it.");
                    return 9;
                }

                Console.WriteLine($"Replacing the remote maintenance by {oldName} that was set up on this machine.");
                Console.WriteLine($"Its device stays in the list of devices on {(Uri.TryCreate(old.Server, UriKind.Absolute, out var oldServer) ? oldServer.Host : "its server")} (the agent's token cannot remove it): its owner can remove it there.");
            }
        }
    }

    if (!options.DryRun && !AgentInstall.IsElevated)
    {
        Console.WriteLine(OperatingSystem.IsWindows()
            ? "Setup needs administrator rights - run it in an administrator console."
            : "Setup needs root - run it with sudo.");
        return 1;
    }

    if (OperatingSystem.IsWindows() && !options.Desk && options.Roots.Count == 0 && AgentInstall.FindExisting() is null)
    {
        options.Roots.Add(new AgentRoot { Name = "Home", Path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) });
    }

    // "Dauerhafter Zugriff aus QuickDesk" (step 11 B): the permit is traded for the device only now - the setup is allowed to run (administrator rights are there, no agent of somebody's own is in the
    // way), so a declined question for rights, a foreign agent or a wrong argument leave the server as it was.
    var permitUsed = false;
    if (options.Desk && options.Token is null && options.Permit is { Length: > 0 } permit)
    {
        if (options.DryRun)
        {
            Console.WriteLine("Dry run: the permit would be traded for the device now - nothing was changed.");
            return 0;
        }

        var server = new Uri(options.MatgateUrl!.Trim());
        var pcKey = Mat.Remote.Contracts.Desk.PcKey.Compute(server);
        if (pcKey is null)
        {
            Console.WriteLine("This PC gives no machine id, so the permit cannot be tied to it.");
            return 5;
        }

        var traded = Matgate.Agent.Desk.DeskPermitClient.RedeemAsync(
            server,
            new Mat.Remote.Contracts.Desk.PermitRequest(permit, options.Name ?? Environment.MachineName, OperatingSystem.IsWindows() ? "windows" : "macos", AgentVersion.Number, MachineInstallId(), pcKey),
            null,
            CancellationToken.None).GetAwaiter().GetResult();
        if (traded.Response is not { } device)
        {
            Console.WriteLine($"The server did not give the device ({traded.Error ?? traded.Status?.ToString() ?? "no answer"}): nothing was set up.");
            return Matgate.Agent.Desk.DeskPermitClient.ExitCodeOf(traded);
        }

        permitUsed = true;
        options.Token = device.AgentToken;
        // What the server says wins: it knows who the supporter is and what the server is called.
        options.Supporter = Matgate.Agent.Desk.DeskPermanentHost.Clean(device.Supporter, "?");
        options.ServerName = Matgate.Agent.Desk.DeskPermanentHost.Clean(device.Server, "?");
        options.Origin = Mat.Remote.Contracts.Desk.DeviceOrigins.QuickDesk;
        options.Name = device.Name;
    }

    if (options.Desk)
    {
        // A device of an app says who it came from; what a replaced device left in the settings (another supporter, another origin) does not stay.
        options.Origin ??= options.Permit is { Length: > 0 } ? Mat.Remote.Contracts.Desk.DeviceOrigins.QuickDesk : Mat.Remote.Contracts.Desk.DeviceOrigins.ThixDesk;
        options.Supporter ??= "";
        options.ServerName ??= "";
    }

    SetupResult result;
    try
    {
        result = AgentInstall.Install(options, Console.WriteLine);
    }
    catch (Exception exception) when (permitUsed && exception is not OutOfMemoryException)
    {
        // The device exists on the server and the installation failed: it is taken back, so that nothing stays behind there either.
        var undone = Matgate.Agent.Desk.DeskPermitClient.UndoAsync(
            new Uri(options.MatgateUrl!.Trim()),
            new Mat.Remote.Contracts.Desk.PermitUndoRequest(options.Permit, options.Token),
            null,
            CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"The installation failed ({exception.Message}); the device on the server was {(undone ? "taken back" : "NOT taken back - the supporter can remove it in the list of devices")}.");
        return 1;
    }

    if (options.Desk)
    {
        // The token came from the server and is the server's to know: it is not printed (the output of an elevated run may be kept somewhere).
        Console.WriteLine(options.DryRun ? "Dry run: nothing was changed." : result.Listening
            ? $"Installed as a device for the desk server {new Uri(options.MatgateUrl!.Trim()).Host}: the screen of this machine, nothing else."
            : $"Installed, but the agent does not answer yet - see {Path.Combine(AgentInstall.DataFolder, "agent.log")}.");
        return result.Listening || options.DryRun ? 0 : 3;
    }

    if (resultAsJson)
    {
        Console.WriteLine("RESULT " + System.Text.Json.JsonSerializer.Serialize(result));
    }
    else if (!options.DryRun)
    {
        Console.WriteLine();
        Console.WriteLine($"In Matgate: connection type Agent, host {Environment.MachineName}, port {result.Port}, \"ignore certificate\".");
        Console.WriteLine($"  connection password: {result.Token}");
        Console.WriteLine($"  certificate SHA-256: {result.Fingerprint}");
    }

    return result.Listening || options.DryRun ? 0 : 3;
}

// A hash of this PC's machine id that tells it from another one of the same name: the server keeps it with the device, so that a second installation on the same PC renews the device instead of making
// another. The id itself never leaves the PC.
static string? MachineInstallId() =>
    Mat.Remote.Contracts.Desk.PcKey.MachineId is { Length: > 0 } machineId
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("quickdesk-device:" + machineId.Trim().ToLowerInvariant())))[..32].ToLowerInvariant()
        : null;

static int RunUninstall(string[] args)
{
    var gui = args.Contains("--gui");
    if (!gui)
    {
        if (!AgentInstall.IsElevated)
        {
            Console.WriteLine(OperatingSystem.IsWindows()
                ? "Uninstall needs administrator rights - run it in an administrator console."
                : "Uninstalling needs root - run it with sudo.");
            return 1;
        }

        // "--desk": only what an app set up for a desk server (SetupOptions.Desk) - an agent somebody installed by hand stays.
        if (args.Contains("--desk") && AgentInstall.FindExisting() is { Desk: false })
        {
            Console.WriteLine("The Matgate agent on this machine was not set up by an app: it stays. Remove it with its own setup.");
            return 4;
        }

        AgentInstall.Uninstall(args.Contains("--keep-config"), Console.WriteLine);
        return 0;
    }

    if (OperatingSystem.IsWindows() && !AgentInstall.IsElevated)
    {
        return AgentInstall.RunElevated(["uninstall", "--gui"], wait: false) ? 0 : 1;
    }

    // Windows: the program folder cannot go while this exe runs from it - like MatMon's uninstaller, a copy in
    // %TEMP% does the work and removes itself afterwards.
    var singleFile = string.IsNullOrEmpty(typeof(AgentInstall).Assembly.Location);
    if (OperatingSystem.IsWindows() && singleFile && !args.Contains("--relaunched")
        && Environment.ProcessPath!.StartsWith(AgentInstall.ProgramFolder, StringComparison.OrdinalIgnoreCase))
    {
        var copy = Path.Combine(Path.GetTempPath(), $"Matgate Agent deinstallieren {Guid.NewGuid():N}.exe");
        File.Copy(Environment.ProcessPath!, copy);
        Process.Start(new ProcessStartInfo(copy) { UseShellExecute = false, ArgumentList = { "uninstall", "--gui", "--relaunched" } });
        return 0;
    }

    var code = RunSetupWindow(uninstall: true);
    if (OperatingSystem.IsWindows() && args.Contains("--relaunched"))
    {
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & del /f /q \"{Environment.ProcessPath}\"") { CreateNoWindow = true, UseShellExecute = false });
    }

    return code;
}

static int PrintConnection()
{
    try
    {
        var path = File.Exists(AgentInstall.ConfigPath) ? AgentInstall.ConfigPath : Path.Combine(AppContext.BaseDirectory, "matgate-agent.json");
        if (!File.Exists(path))
        {
            Console.WriteLine("The agent is not set up.");
            return 1;
        }

        var config = AgentConfig.LoadOrCreate(path, out _);
        var certificate = AgentCertificate.LoadOrCreate(config, Path.GetDirectoryName(path)!);
        Console.WriteLine("RESULT " + System.Text.Json.JsonSerializer.Serialize(new SetupResult(config.Token, certificate.GetCertHashString(HashAlgorithmName.SHA256), config.Port, true)));
        return 0;
    }
    catch (UnauthorizedAccessException)
    {
        Console.WriteLine("The settings are for administrators.");
        return 1;
    }
}

static async Task RunAgentAsync(string[] args, string version)
{
    var configPath = Environment.GetEnvironmentVariable("MATGATE_AGENT_CONFIG");
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i] == "--config")
        {
            configPath = Path.GetFullPath(args[i + 1]);
        }
    }

    // Installed: the system's settings folder. Started by hand from a folder: next to the program.
    configPath ??= File.Exists(AgentInstall.ConfigPath)
        ? AgentInstall.ConfigPath
        : Path.Combine(AppContext.BaseDirectory, "matgate-agent.json");
    var directory = Path.GetDirectoryName(configPath)!;
    Directory.CreateDirectory(directory);
    AgentLog.UseFile(directory);

    var config = AgentConfig.LoadOrCreate(configPath, out var created);
    var certificate = AgentCertificate.LoadOrCreate(config, directory);
    // 60 minutes was the old default for terminals nobody looks at; sessions now stay until they are ended.
    if (config.DetachedSessionMinutes == 60)
    {
        config.DetachedSessionMinutes = 0;
        try
        {
            config.Save(configPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    AgentLog.Write($"Matgate agent {version} ({AgentPlatform.Id})");
    AgentLog.Write($"  configuration: {configPath}{(created ? " (created)" : "")}");
    AgentLog.Write($"  listening on:  {config.ListenAddress}:{config.Port}");
    AgentLog.Write($"  certificate:   SHA-256 {certificate.GetCertHashString(HashAlgorithmName.SHA256)}");
    if (created)
    {
        // Only when it was just made - after that it stays in the configuration, not in every log.
        AgentLog.Write($"  token:         {config.Token}");
    }

    var files = new FilesPlugin(config.Roots);
    AgentStatus.Port = config.Port;
    AgentStatus.Installed = string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(AgentInstall.ConfigPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
#if AGENT_WINDOWS
    UpdatePlugin.TidyUp();
    var terminals = new TerminalPlugin(config, files, new PtyLauncher());
    IAgentUpdates updates = new UpdatePlugin(config, configPath);
    AgentStatus.Mode = Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService() ? "service" : "user";
#else
    var terminals = new TerminalPlugin(config, files, new UnixPtyStarter(config));
    IAgentUpdates updates = new UnixUpdates(configPath);
    AgentStatus.Mode = AgentStatus.Installed ? "service" : "user";
#endif
    IAgentScreen screen = new Matgate.Agent.Screen.ScreenPlugin(config);
    if (config.Screen && !screen.IsAvailable && Matgate.Agent.Screen.ScreenPlatform.Current.UnsupportedReason is { } noScreen)
    {
        // Wanted, but something is missing on this machine: said once, with what to install.
        AgentLog.Write("Screen: " + noScreen);
    }
    else if (config.Screen && screen.IsAvailable && !Matgate.Agent.Screen.ScreenPlugin.TestMode)
    {
        // A Mac asks the person at it for what the screen needs, now rather than when somebody first looks.
        Matgate.Agent.Screen.ScreenPlatform.Current.Prepare();
    }

    AgentStatus.OpenTerminals = () => terminals.Count;
    AgentStatus.Viewed = () => screen.IsViewed;
    // Step 11 B: a device that an app or a QuickDesk session set up shows the person at the PC who looks (the tray draws the red frame and the bar from this).
    AgentStatus.Desk = () => config.DeskManaged;
    AgentStatus.Viewer = () => screen.ViewerName;
    AgentStatus.Controls = () => screen.ViewerControls;
    AgentStatus.Supporter = () => config.DeskSupporter is { Length: > 0 } supporter ? supporter : null;
    AgentStatus.ServerName = () => config.DeskServerName is { Length: > 0 } serverName ? serverName : null;
    AgentStatus.ViewedMonitor = () => screen.ViewedMonitor;

    // What this agent offers on a connection: everything it has. The tunnel's streams belong to one connection, so the list
    // (and the tunnel in it) is made anew for each.
    // A device an app set up for a desk server (DeskManaged) offers the screen and nothing else: no files (there are no roots anyway), no tunnel, no terminals, and no
    // update plugin either - the server (its operator, or somebody who took it over) must not be able to bring code that then runs as LocalSystem or root; what the agent
    // has been checked against is the package the app installed. A newer agent is the app's to install (it checks the package against the manifest of its release).
    // Step 11: the one thing besides the screen is the instruction to remove itself when the server took the device away (DeskManagementPlugin).
    IReadOnlyList<IAgentPlugin> Offer() => config.DeskManaged ? [new ScreenAgentPlugin(screen), new Matgate.Agent.Desk.DeskManagementPlugin(() => config.DeskManaged, () => SelfUninstall.Start(AgentLog.Write))] : OfferAll();

    IReadOnlyList<IAgentPlugin> OfferAll() =>
    [
        new FilesAgentPlugin(files),
        new ScreenAgentPlugin(screen),
        new TunnelAgentPlugin(config),
        new TerminalsAgentPlugin(terminals),
        new UpdatesAgentPlugin(config, updates, () =>
        {
            // A new version: as a service a non-zero exit makes the system start the agent again (Windows' failure
            // actions with its updater, systemd, launchd). The screen ends first and puts back a resolution it changed (a helper does that when its pipe closes).
            (screen as Matgate.Agent.Screen.ScreenPlugin)?.StopAll("update");
            Environment.Exit(AgentStatus.Mode == "service" ? 1 : 0);
        }),
        new MachineAgentPlugin(config, directory),
    ];

    var tokenBytes = Encoding.UTF8.GetBytes(config.Token.Trim());

    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
#if AGENT_WINDOWS
    builder.Host.UseWindowsService(options => options.ServiceName = Installer.ServiceName);
#endif
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.WebHost.ConfigureKestrel(options =>
    {
        var address = IPAddress.TryParse(config.ListenAddress, out var parsed) ? parsed : IPAddress.Any;
        options.Listen(address, config.Port, listen => listen.UseHttps(certificate));
    });
    var app = builder.Build();
    app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

    app.Map("/matgate", async context =>
    {
        // The token is compared in constant time, and a wrong one gets nothing back but the status.
        var header = context.Request.Headers.Authorization.ToString();
        // Trimmed: a token pasted with a space or a line break at its end is still the token.
        var offered = header.StartsWith("Bearer ", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(header[7..].Trim()) : [];
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!CryptographicOperations.FixedTimeEquals(offered, tokenBytes))
        {
            AgentLog.Write($"Refused a connection with a wrong token from {context.Connection.RemoteIpAddress}");
            await Task.Delay(500);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        AgentLog.Write($"Matgate connected from {context.Connection.RemoteIpAddress}");
        await new Connection(socket, config, version, Offer()).RunAsync(context.RequestAborted);

        AgentLog.Write("Matgate disconnected");
    });

    // With Matgate's address set, the agent connects to Matgate itself - for a machine Matgate cannot reach - and
    // keeps that connection, again and again when it breaks. It is the same connection as one Matgate opens.
    if (Uri.TryCreate(config.MatgateUrl.Trim(), UriKind.Absolute, out var matgateUri) && matgateUri.Scheme is "https" or "http")
    {
        var attach = new UriBuilder(matgateUri) { Scheme = matgateUri.Scheme == "https" ? "wss" : "ws", Path = matgateUri.AbsolutePath.TrimEnd('/') + "/api/agent/attach" }.Uri;
        var stopping = app.Lifetime.ApplicationStopping;
        _ = Task.Run(async () =>
        {
            var wait = TimeSpan.FromSeconds(5);
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using var outgoing = new System.Net.WebSockets.ClientWebSocket();
                    outgoing.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                    outgoing.Options.SetRequestHeader("Authorization", "Bearer " + config.Token.Trim());
                    await outgoing.ConnectAsync(attach, stopping);
                    AgentLog.Write($"Connected to Matgate at {matgateUri.Host}");
                    wait = TimeSpan.FromSeconds(5);
                    await new Connection(outgoing, config, version, Offer()).RunAsync(stopping);
                    AgentLog.Write("The connection to Matgate ended");
                }
                catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or HttpRequestException or IOException or InvalidOperationException)
                {
                    // A device that was taken away on the server answers 401 for good: asking every minute for ever helps nobody, so it asks every quarter of an hour (the setup of a new token restarts it).
                    var refused = config.DeskManaged && exception.Message.Contains("401", StringComparison.Ordinal);
                    if (refused)
                    {
                        wait = TimeSpan.FromMinutes(15);
                    }

                    AgentLog.Write($"Matgate at {matgateUri.Host} not reached ({exception.Message.Split('\n')[0]}) - trying again in {wait.TotalSeconds:0} s");
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    await Task.Delay(wait, stopping);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                wait = wait >= TimeSpan.FromMinutes(15) ? wait : TimeSpan.FromSeconds(Math.Min(60, wait.TotalSeconds * 2));
            }
        });
    }

    AgentStatus.StartServer(app.Lifetime.ApplicationStopping);
    await app.RunAsync();
}
