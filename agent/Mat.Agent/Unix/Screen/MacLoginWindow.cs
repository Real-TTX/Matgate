using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Matgate.Agent.Unix.Screen;

// The Mac's sign-in window: it belongs to nobody's session, so the service cannot start the screen's helper
// there the way it does for whoever is signed in ("launchctl asuser"). macOS starts programs in that window's
// own session only from a LaunchAgent limited to it (LimitLoadToSessionType LoginWindow) - the way remote
// support programs show the sign-in window. That agent is this program, "matgate-agent login-window": it waits
// on a socket only root may open, and when the service asks, starts the screen's helper as its own child - so
// the helper sits in the sign-in window's session and connects back to the service like any other.
//
// macOS loads the agent whenever it shows the sign-in window (at start, after signing out, switching users) and
// ends it as soon as somebody signs in; the helper notices the console changing hands and ends too. The LaunchAgent
// itself is written by the Matgate agent's setup (UnixInstaller.LoginWindowAgent): a program built on this library
// without it (QuickDesk) has no screen at the sign-in window.
internal static partial class MacLoginWindow
{
    private const string Folder = "/var/run/matgate-agent";

    private static string SocketPath => Path.Combine(Folder, "loginwindow.sock");

    // What the service may ask for: the screen's helper with a pipe of its own, nothing else.
    [GeneratedRegex("^session-host --role screen --pipe (matgate-agent-screen-[0-9a-f]{32})$")]
    private static partial Regex Request();

    // matgate-agent login-window: what launchd starts in the sign-in window's session - never by hand.
    public static int Run()
    {
        if (!OperatingSystem.IsMacOS() || !Machine.IsRoot)
        {
            Console.Error.WriteLine("login-window is started by macOS at the sign-in window, as root.");
            return 2;
        }

        Directory.CreateDirectory(Folder);
        File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Delete(SocketPath);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(4);
        Say("waiting at the sign-in window");
        while (true)
        {
            using var client = listener.Accept();
            try
            {
                Serve(client);
            }
            catch (Exception exception) when (exception is SocketException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Say("could not start the screen's helper: " + exception.Message);
            }
        }
    }

    private static void Serve(Socket client)
    {
        // Root only: the folder already is, and the other end must be too.
        if (getpeereid((int)client.Handle, out var user, out _) != 0 || user != 0)
        {
            return;
        }

        client.ReceiveTimeout = 5000;
        var match = Request().Match(ReadLine(client));
        var temporary = ReadLine(client);
        if (!match.Success)
        {
            client.Send("error unknown request\n"u8);
            return;
        }

        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var argument in new[] { "session-host", "--role", "screen", "--pipe", match.Groups[1].Value })
        {
            start.ArgumentList.Add(argument);
        }

        // The pipe is a socket in the service's folder for temporary files, which need not be the one launchd
        // gives this session: the helper looks where the service made it.
        if (temporary.StartsWith("tmp /", StringComparison.Ordinal) && Directory.Exists(temporary[4..]))
        {
            start.Environment["TMPDIR"] = temporary[4..];
        }

        var helper = Process.Start(start) ?? throw new InvalidOperationException("the helper did not start");
        // Kept until it ends, so that it is reaped.
        helper.EnableRaisingEvents = true;
        helper.Exited += (_, _) => helper.Dispose();
        client.Send(Encoding.ASCII.GetBytes($"pid {helper.Id}\n"));
        Say($"screen helper {helper.Id} started");
    }

    // The service's side: the screen's helper at the sign-in window, started by the agent waiting there. macOS
    // starts that agent a moment after the window appears - asked right after somebody signed out, it waits a little.
    public static Process StartHelper(string arguments)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
                socket.ReceiveTimeout = 10000;
                socket.Send(Encoding.UTF8.GetBytes(arguments.Trim() + "\ntmp " + Path.GetTempPath() + "\n"));
                var answer = ReadLine(socket);
                if (answer.StartsWith("pid ", StringComparison.Ordinal) && int.TryParse(answer.AsSpan(4), out var pid))
                {
                    return Process.GetProcessById(pid);
                }

                throw new InvalidOperationException("Nobody is signed in at this Mac, and its sign-in window did not start the screen (" + answer + ").");
            }
            catch (SocketException) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(500);
            }
            catch (SocketException)
            {
                throw new InvalidOperationException("Nobody is signed in at this Mac, and its sign-in window cannot be shown yet - it can after the Mac's next restart or sign-out.");
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException("Nobody is signed in at this Mac, and the screen at its sign-in window ended right away.");
            }
        }
    }

    private static string ReadLine(Socket socket)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (line.Count < 1024 && socket.Receive(one) == 1 && one[0] != (byte)'\n')
        {
            line.Add(one[0]);
        }

        return Encoding.UTF8.GetString(line.ToArray());
    }

    private static void Say(string text) => Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}");

    [DllImport("libc", SetLastError = true)]
    private static extern int getpeereid(int socket, out uint user, out uint group);
}
