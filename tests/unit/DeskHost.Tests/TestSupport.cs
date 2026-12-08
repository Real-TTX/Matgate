using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Matgate.Agent;

namespace Matgate.DeskHost.Tests;

internal static class Setup
{
    // The agent's screen in test mode: a generated picture, and input reported instead of done - no test moves anyone's mouse.
    [ModuleInitializer]
    public static void ScreenInTestMode() => Environment.SetEnvironmentVariable("MATGATE_AGENT_SCREEN_TEST", "1");

    // Hosts of the tests ask for random ids: this computer's own key (the real machine id) would be the same for all of them, and a second host of a test would be turned away. The tests of the
    // fixed id give their hosts a key of their own (DeskHostOptions.PcKeyProvider).
    [ModuleInitializer]
    public static void NoPcKey() => Environment.SetEnvironmentVariable(Mat.Remote.Contracts.Desk.PcKey.NoKeyVariable, "1");
}

// What a host sent, in order, for a test to wait for.
internal sealed class FrameLog
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);

    private readonly object _gate = new();
    private readonly List<AgentFrame> _frames = [];

    public Task SendAsync(AgentFrame frame)
    {
        lock (_gate)
        {
            _frames.Add(frame);
        }

        return Task.CompletedTask;
    }

    // The oldest frame with this op that has not been taken yet; fails the test when none comes in time.
    public async Task<AgentFrame> NextAsync(string op)
    {
        AgentFrame? found = null;
        await WaitFor(() =>
        {
            lock (_gate)
            {
                found = _frames.FirstOrDefault(frame => frame.Op == op);
                if (found is not null)
                {
                    _frames.Remove(found);
                }
            }

            return found is not null;
        }, $"a frame {op}");
        return found!;
    }

    public int Count(string op)
    {
        lock (_gate)
        {
            return _frames.Count(frame => frame.Op == op);
        }
    }

    public async Task WaitFor(Func<bool> condition, string what = "the condition")
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Waited for {what}, and it did not come.");
            }

            await Task.Delay(10);
        }
    }
}

// A screen plugin that only records what reaches it.
internal sealed class FakeScreenPlugin : IAgentPlugin
{
    public List<string> Events { get; } = [];

    public List<string> Opened { get; } = [];

    public void Describe(JsonArray plugins, JsonObject hello) =>
        plugins.Add(new JsonObject { ["id"] = "screen", ["kind"] = "screen", ["title"] = "Screen" });

    public bool Answers(string op) => op is "screen.open" or "screen.clip.read";

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
    {
        Opened.Add(request.Text("session") ?? "");
        return Task.FromResult(new AgentFrame { Id = request.Id, Kind = "res", Op = request.Op, Data = new JsonObject() });
    }

    public bool TakesEvent(string op) => op.StartsWith("screen.", StringComparison.Ordinal);

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        Events.Add(frame.Op == "screen.close" ? $"screen.close:{frame.Text("session")}" : $"{frame.Op}:{frame.Data?["x"]}");
        return Task.CompletedTask;
    }

    public void Detached(Func<AgentFrame, Task> send)
    {
    }
}
