using System.Text.Json.Nodes;

namespace Matgate.Agent;

// What the Matgate agent offers on a connection (see IAgentPlugin in Mat.Agent): files, the screen, a tunnel, terminals, updates and
// the machine's own information. Program.cs gives the connection all of them; the screen is Mat.Agent's own ScreenAgentPlugin.
// Each class here only puts the plugin it names behind the interface - what a plugin does is in its own file.

public sealed class FilesAgentPlugin(FilesPlugin files) : IAgentPlugin
{
    public void Describe(JsonArray plugins, JsonObject hello)
    {
        if (files.IsAvailable)
        {
            plugins.Add(new JsonObject { ["id"] = "files", ["kind"] = "files", ["title"] = "Dateien" });
        }
    }

    public bool Answers(string op) => op.StartsWith("files.", StringComparison.Ordinal) && files.IsAvailable;

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        files.HandleAsync(request, cancellationToken);

    public bool TakesEvent(string op) => false;

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send) => Task.CompletedTask;

    public void Detached(Func<AgentFrame, Task> send) => files.DropAllUploads();
}

// The tunnel's streams belong to one connection: this plugin is made for every connection anew.
public sealed class TunnelAgentPlugin(AgentConfig config) : IAgentPlugin
{
    private readonly TunnelPlugin _tunnel = new(config);

    public void Describe(JsonArray plugins, JsonObject hello)
    {
        if (_tunnel.IsAvailable)
        {
            plugins.Add(new JsonObject { ["id"] = "tunnel", ["kind"] = "tunnel", ["title"] = "Tunnel" });
        }
    }

    public bool Answers(string op) => op == "tcp.open";

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        _tunnel.OpenAsync(request, send);

    public bool TakesEvent(string op) => op is "tcp.data" or "tcp.close";

    public async Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        if (frame.Op == "tcp.data")
        {
            await _tunnel.DataAsync(frame);
        }
        else
        {
            _tunnel.Close(frame.Text("id") ?? "");
        }
    }

    public void Detached(Func<AgentFrame, Task> send) => _tunnel.CloseAll();
}

public sealed class TerminalsAgentPlugin(TerminalPlugin terminals) : IAgentPlugin
{
    public void Describe(JsonArray plugins, JsonObject hello)
    {
        foreach (var terminal in terminals.Available)
        {
            var variants = new JsonArray();
            foreach (var variant in terminal.EffectiveVariants)
            {
                variants.Add(new JsonObject { ["id"] = variant.Id, ["title"] = variant.Title });
            }

            plugins.Add(new JsonObject
            {
                ["id"] = terminal.Id,
                ["kind"] = "terminal",
                ["title"] = string.IsNullOrWhiteSpace(terminal.Title) ? terminal.Id : terminal.Title,
                ["variants"] = variants,
            });
        }
    }

    public bool Answers(string op) => op is "pty.open" or "pty.kill" or "pty.list";

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        Task.FromResult(request.Op switch
        {
            "pty.open" => terminals.Open(request, send),
            "pty.kill" => terminals.Kill(request),
            _ => terminals.List(request),
        });

    public bool TakesEvent(string op) => op is "pty.input" or "pty.resize" or "pty.detach";

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        switch (frame.Op)
        {
            case "pty.input":
                terminals.Input(frame);
                break;
            case "pty.resize":
                terminals.Resize(frame);
                break;
            default:
                terminals.Detach(frame);
                break;
        }

        return Task.CompletedTask;
    }

    public void Detached(Func<AgentFrame, Task> send) => terminals.DetachAll(send);
}

// A new version, brought over the connection; and whether Matgate may push one on its own.
public sealed class UpdatesAgentPlugin(AgentConfig config, IAgentUpdates updates, Action shutdown) : IAgentPlugin
{
    public void Describe(JsonArray plugins, JsonObject hello)
    {
        hello["autoUpdate"] = config.AutoUpdate;
        hello["canUpdate"] = updates.CanUpdate;
    }

    public bool Answers(string op) => op is "update.begin" or "update.write" or "update.apply";

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        Task.FromResult(request.Op switch
        {
            "update.begin" => updates.Begin(request),
            "update.write" => updates.Write(request),
            _ => updates.Apply(request, shutdown),
        });

    public bool TakesEvent(string op) => false;

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send) => Task.CompletedTask;

    public void Detached(Func<AgentFrame, Task> send)
    {
    }
}

// What Matgate asks of the machine itself: its picture for the start page, and its load.
public sealed class MachineAgentPlugin(AgentConfig config, string folder) : IAgentPlugin
{
    public void Describe(JsonArray plugins, JsonObject hello)
    {
    }

    public bool Answers(string op) => op is "logo.stat" or "logo.read" or "sys.stats";

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        Task.FromResult(request.Op switch
        {
            "logo.stat" => LogoStat(request),
            "logo.read" => LogoRead(request),
            _ => new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = SystemStats.Read() },
        });

    public bool TakesEvent(string op) => false;

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send) => Task.CompletedTask;

    public void Detached(Func<AgentFrame, Task> send)
    {
    }

    // The machine's picture for its start page in Matgate: whether there is one (and which - the stamp
    // changes with the file), and the file itself.
    private AgentFrame LogoStat(AgentFrame request)
    {
        var logo = AgentLogo.Find(config, folder);
        return new AgentFrame
        {
            Id = request.Id,
            Kind = "res",
            Op = request.Op,
            Data = logo is null
                ? new JsonObject { ["exists"] = false }
                : new JsonObject { ["exists"] = true, ["type"] = logo.Type, ["stamp"] = logo.Stamp.ToString("x"), ["size"] = logo.Size },
        };
    }

    private AgentFrame LogoRead(AgentFrame request)
    {
        var logo = AgentLogo.Find(config, folder) ?? throw new InvalidOperationException("This machine has no logo.");
        return new AgentFrame
        {
            Id = request.Id,
            Kind = "res",
            Op = request.Op,
            Data = new JsonObject { ["type"] = logo.Type, ["stamp"] = logo.Stamp.ToString("x") },
            Payload = File.ReadAllBytes(logo.Path),
        };
    }
}
