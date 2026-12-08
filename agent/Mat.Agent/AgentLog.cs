using System.Runtime.InteropServices;

namespace Matgate.Agent;

// Where the agent writes what happens. As a service or a logon task nobody sees a console, so every
// line also goes into agent.log next to the configuration (kept below 1 MB, one previous file).
public static class AgentLog
{
    private static readonly object Gate = new();
    private static string? _file;

    // A helper process (see SessionHost) has no log file of its own: its lines go to the agent through this.
    public static Action<string>? Sink { get; set; }

    public static void UseFile(string directory)
    {
        _file = Path.Combine(directory, "agent.log");
    }

    private static readonly Dictionary<string, DateTime> LastLimited = [];

    // A line that can come as often as a viewer likes to send something wrong (an event that is dropped): written at most once every ten seconds for the same key, so a flood of them
    // neither fills the log nor hides the rest.
    public static void WriteLimited(string key, string line)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            if (LastLimited.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(10))
            {
                return;
            }

            if (LastLimited.Count > 200)
            {
                LastLimited.Clear();
            }

            LastLimited[key] = now;
        }

        Write(line);
    }

    public static void Write(string line)
    {
        var stamped = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}";
        try
        {
            Console.WriteLine(line);
        }
        catch (IOException)
        {
        }

        Sink?.Invoke(line);
        if (_file is null)
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                var info = new FileInfo(_file);
                if (info.Exists && info.Length > 1024 * 1024)
                {
                    File.Move(_file, _file + ".1", overwrite: true);
                }

                File.AppendAllText(_file, stamped + Environment.NewLine);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // A windowed exe has no console. Typed in one, the commands still answer there.
    public static void AttachToParentConsole()
    {
        // Windows only: elsewhere a program started in a terminal simply has it. Output that goes into a pipe or
        // a file already has somewhere to go.
        if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected && AttachConsole(-1))
        {
            var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            Console.SetOut(output);
            Console.SetError(output);
            Console.WriteLine();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
