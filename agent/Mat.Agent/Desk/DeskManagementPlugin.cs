using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// The one event an agent that an app or a QuickDesk session set up (DeskManaged) takes from the server besides the screen: desk.uninstall - the device was taken away on the server (the
// supporter removed it in the list), so the agent removes itself (docs/thixdesk-plan.md, step 11 B). Nothing else of an agent's plugins is offered on a device like this. The plugin does
// nothing for an agent that is not such a device (an agent somebody installed by hand does not listen to this), and only once. How the removal is done is the program's (isManaged and
// removeSelf are what Matgate.Agent gives: its configuration and its setup).
public sealed class DeskManagementPlugin(Func<bool> isManaged, Func<bool> removeSelf) : IAgentPlugin
{
    private int _started;

    public void Describe(JsonArray plugins, JsonObject hello)
    {
        // Nothing to say: the server knows what a device like this takes.
    }

    public bool Answers(string op) => false;

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The agent does not offer this.");

    public bool TakesEvent(string op) => op == DeskOps.Uninstall;

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        if (isManaged() && Interlocked.Exchange(ref _started, 1) == 0)
        {
            AgentLog.Write("The server took this device away (desk.uninstall): the agent removes itself.");
            if (!removeSelf())
            {
                // It could not start its own removal: the next instruction may try again (the agent stays, dead - the person can remove it in the list of programs).
                Interlocked.Exchange(ref _started, 0);
            }
        }

        return Task.CompletedTask;
    }

    public void Detached(Func<AgentFrame, Task> send)
    {
    }
}
