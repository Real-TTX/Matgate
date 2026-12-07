using System.Text.Json.Nodes;

namespace Matgate.Agent;

// One thing an agent offers on its connection: files, the screen, terminals, the tunnel, updates ... The connection (Connection)
// only knows this interface: it asks every plugin it was given for its entry in "hello", hands a request or an event to the plugin
// that takes its op, and tells all of them when the connection is gone. What a program offers is the list it gives the connection -
// the Matgate agent gives all of them, QuickDesk (later) only the screen.
public interface IAgentPlugin
{
    // Adds what this plugin tells Matgate about itself: its entries in "plugins" (none when it is not available on this machine)
    // and, if it has to, further keys of the hello message.
    void Describe(JsonArray plugins, JsonObject hello);

    // Whether this plugin answers a request with this op ("screen.open").
    bool Answers(string op);

    // The answer to a request. An InvalidOperationException's message is shown to the person in Matgate as it is.
    Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken);

    // Whether this plugin takes an event with this op ("pty.input"). Events come in order, and the next one is read once this
    // returns: whatever takes long goes its own way inside.
    bool TakesEvent(string op);

    Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send);

    // The connection is gone: let go of what belongs to it (viewers, streams, uploads); sessions that may be picked up again stay.
    void Detached(Func<AgentFrame, Task> send);
}

// The screen as a plugin: what Matgate sees of an IAgentScreen.
public sealed class ScreenAgentPlugin(IAgentScreen screen) : IAgentPlugin
{
    public void Describe(JsonArray plugins, JsonObject hello)
    {
        if (!screen.IsAvailable)
        {
            return;
        }

        plugins.Add(new JsonObject
        {
            ["id"] = "screen",
            ["kind"] = "screen",
            ["title"] = "Bildschirm",
            // What the screen can take from the browser besides mouse and keyboard.
            ["microphone"] = screen.MicrophoneState == "ok",
            ["gamepad"] = screen.GamepadState == "ok",
        });
    }

    public bool Answers(string op) => op is "screen.open" or "screen.clip.read";

    public async Task<AgentFrame> AnswerAsync(AgentFrame request, Func<AgentFrame, Task> send, CancellationToken cancellationToken) =>
        request.Op == "screen.open" ? await screen.OpenAsync(request, send) : await screen.ReadClipAsync(request);

    public bool TakesEvent(string op) => op.StartsWith("screen.", StringComparison.Ordinal);

    public Task EventAsync(AgentFrame frame, Func<AgentFrame, Task> send)
    {
        // Input and acknowledgements in order; whatever takes long (the clipboard) goes its own way inside.
        screen.Event(frame);
        return Task.CompletedTask;
    }

    public void Detached(Func<AgentFrame, Task> send) => screen.DetachAll(send);
}
