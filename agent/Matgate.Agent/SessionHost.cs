using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Matgate.Agent;

// The helper's side: `matgate-agent session-host --role screen|terminals --pipe <name>`, started by the agent
// (never by hand). It connects back, does what it is asked and ends when the agent's end of the pipe closes.
internal static class SessionHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? Option(string name)
        {
            var index = Array.IndexOf(args, name);
            return index > 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        var role = Option("--role");
        var name = Option("--pipe");
        if (name is null || role is not ("screen" or "terminals"))
        {
            return 2;
        }

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, OperatingSystem.IsWindows() ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(10000);
        using var pipe = new FramePipe(client);
        // Nobody reads a helper's console: its log lines go into the agent's log.
        AgentLog.Sink = line => _ = pipe.SendAsync(new AgentFrame { Kind = "evt", Op = "host.log", Data = new JsonObject { ["text"] = line } });

#if AGENT_WINDOWS
        return role == "screen" ? await RunScreenAsync(pipe) : await RunTerminalsAsync(pipe);
#else
        return role == "screen" ? await RunScreenAsync(pipe) : 2;
#endif
    }

    private static async Task<int> RunScreenAsync(FramePipe pipe)
    {
        var plugin = new Screen.ScreenPlugin(new AgentCoreConfig { Screen = true }, inThisProcess: true);
        Task Send(AgentFrame frame) => pipe.SendAsync(frame);

        // A helper belongs to the session it was started in: when the monitor shows another one (somebody
        // signed out, or took the console over remotely), it ends and the agent starts a new one there.
        using var watch = new System.Threading.Timer(_ =>
        {
            if (Screen.ScreenPlatform.Current.HelperMisplaced())
            {
                Environment.Exit(0);
            }
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

        // A device an app set up for a desk server shows who looks (the tray draws it): a tray that was ended is started again while somebody looks (NoticeKeeper).
        using var notice = new System.Threading.Timer(_ => Ui.NoticeKeeper.Tick(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

        try
        {
            while (await pipe.ReceiveAsync(CancellationToken.None) is { } frame)
            {
                if (frame.Kind == "req")
                {
                    _ = Task.Run(async () =>
                    {
                        AgentFrame response;
                        try
                        {
                            response = frame.Op switch
                            {
                                "screen.open" => await plugin.OpenAsync(frame, Send),
                                "screen.clip.read" => await plugin.ReadClipAsync(frame),
                                _ => throw new InvalidOperationException("The screen helper does not know this."),
                            };
                        }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            response = new AgentFrame { Id = frame.Id, Kind = "res", Op = frame.Op, Error = exception is InvalidOperationException ? exception.Message : "The screen could not be shared." };
                        }

                        await pipe.SendAsync(response);
                    });
                }
                else if (frame.Kind == "evt")
                {
                    plugin.Event(frame);
                }
            }
        }
        finally
        {
            plugin.DetachAll(Send);
        }

        return 0;
    }

#if AGENT_WINDOWS
    private static async Task<int> RunTerminalsAsync(FramePipe pipe)
    {
        var programs = new ConcurrentDictionary<string, ConPty>();
        while (await pipe.ReceiveAsync(CancellationToken.None) is { } frame)
        {
            var id = frame.Text("session") ?? "";
            switch (frame.Op)
            {
                case "pty.spawn":
                    AgentFrame response;
                    try
                    {
                        var directory = frame.Text("directory");
                        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                        {
                            directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        }

                        var pty = new ConPty(frame.Text("command") ?? "", directory, frame.Int("cols", 120), frame.Int("rows", 32));
                        programs[id] = pty;
                        pty.Output += (buffer, count) => pipe.Send(new AgentFrame
                        {
                            Kind = "evt",
                            Op = "pty.data",
                            Data = new JsonObject { ["session"] = id },
                            Payload = buffer.AsSpan(0, count).ToArray(),
                        });
                        pty.Exited += code =>
                        {
                            programs.TryRemove(id, out _);
                            pipe.Send(new AgentFrame { Kind = "evt", Op = "pty.exit", Data = new JsonObject { ["session"] = id, ["code"] = code } });
                        };
                        response = new AgentFrame { Id = frame.Id, Kind = "res", Op = frame.Op };
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        response = new AgentFrame { Id = frame.Id, Kind = "res", Op = frame.Op, Error = "The program could not be started: " + exception.Message };
                    }

                    await pipe.SendAsync(response);
                    break;
                case "pty.input" when programs.TryGetValue(id, out var target):
                    target.Write(frame.Payload.Span);
                    break;
                case "pty.resize" when programs.TryGetValue(id, out var target):
                    target.Resize(frame.Int("cols", 120), frame.Int("rows", 32));
                    break;
                case "pty.kill" when programs.TryGetValue(id, out var target):
                    target.Kill();
                    break;
            }
        }

        // The agent is gone (restart, update): the programs end with it, as they would in user mode.
        foreach (var pty in programs.Values)
        {
            pty.Kill();
        }

        return 0;
    }
#endif
}
