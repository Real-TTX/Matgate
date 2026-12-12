using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// What a relay leg (step 13: the socket a desk host opens at a relay node for ONE session, DeskHost) lets through to the host's gate: that session's frames and nothing else. A node runs
// many sessions; whatever it sent for another session (a hello, a password, input) is not taken from this socket, and it cannot order further relay legs. Everything the session sends
// back goes out on this socket - the gate pins a session to the connection its hello came on (DeskHandshake.SenderOf).
internal sealed class DeskRelayLegPlugin(IAgentPlugin gate, string session, Action helloSeen) : IAgentPlugin
{
    public void Describe(JsonArray plugins, JsonObject hello) => gate.Describe(plugins, hello);

    public bool Answers(string op) => gate.Answers(op);

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
    {
        if (request.Text("session") != session)
        {
            throw new InvalidOperationException("This connection serves another session.");
        }

        return gate.AnswerAsync(request, send, cancellationToken);
    }

    public bool TakesEvent(string op) => op != DeskOps.Relay && gate.TakesEvent(op);

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        if (frame.Text("session") != session)
        {
            return Task.CompletedTask;
        }

        if (frame.Op == DeskOps.Hello)
        {
            helloSeen();
        }

        return gate.EventAsync(frame, send);
    }

    public void Detached(Func<AgentFrame, Task> send) => gate.Detached(send);
}
