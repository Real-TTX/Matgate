using System.Text.Json.Nodes;

namespace Matgate.Agent.Desk;

// The screen of a desk host, behind the handshake: what the screen plugin offers, but nothing of it reaches a viewer whom the person at the machine
// has not let in. `screen.open` is refused without a yes, and the viewer's mouse, keyboard and clipboard events are dropped unless they are those
// of the session that was accepted - the server keeps to this as well (DeskRelay), the host does not rely on it. The desk.* events are the
// handshake itself (DeskHandshake).
public sealed class DeskGate : IAgentPlugin
{
    private readonly IAgentPlugin _screen;
    private readonly DeskHandshake _handshake;
    private Func<AgentFrame, Task>? _send;

    public DeskGate(IAgentPlugin screen, DeskHandshake handshake)
    {
        _screen = screen;
        _handshake = handshake;
        // A session that was accepted has ended (bye, lost connection): the screen of that viewer stops.
        _handshake.AcceptedEnded = async session =>
        {
            if (_send is { } send)
            {
                await _screen.EventAsync(new AgentFrame { Kind = "evt", Op = "screen.close", Data = new JsonObject { ["session"] = session } }, send);
            }
        };
    }

    public void Describe(JsonArray plugins, JsonObject hello) => _screen.Describe(plugins, hello);

    public bool Answers(string op) => _screen.Answers(op);

    public Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken)
    {
        if (!_handshake.IsAccepted(request.Text("session")))
        {
            throw new InvalidOperationException("The person at this machine has not allowed it.");
        }

        _send = send;
        return _screen.AnswerAsync(request, send, cancellationToken);
    }

    public bool TakesEvent(string op) => DeskHandshake.TakesEvent(op) || _screen.TakesEvent(op);

    public async Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        _send = send;
        if (DeskHandshake.TakesEvent(frame.Op))
        {
            await _handshake.EventAsync(frame, send);
            return;
        }

        if (_handshake.IsAccepted(frame.Text("session")))
        {
            await _screen.EventAsync(frame, send);
        }
    }

    public void Detached(Func<AgentFrame, Task> send)
    {
        _handshake.AbortAsync().GetAwaiter().GetResult();
        _screen.Detached(send);
    }
}
