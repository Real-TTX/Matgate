using System.Text.Json.Nodes;
using Matgate.Agent;
using Matgate.Agent.Screen;
using Xunit;

namespace Matgate.DeskHost.Tests;

// The agent's own screen (an installed device) when the server takes control back (screen.mode viewOnly:true): the session is held to watching, and what the viewer held down is let go.
public sealed class ScreenModeTests
{
    private const string Session = "mode-session-1";

    private static AgentFrame Evt(string op, JsonObject data)
    {
        data["session"] = Session;
        return new AgentFrame { Kind = "evt", Op = op, Data = data };
    }

    // What the screen in test mode reported as input, in order (it says "key 1e down" and the like in screen.debug).
    private static async Task WaitForAsync(FrameLog log, string text)
    {
        var deadline = DateTime.UtcNow + FrameLog.Wait;
        while (DateTime.UtcNow < deadline)
        {
            var frame = await log.NextAsync("screen.debug");
            if (frame.Text("text") == text)
            {
                return;
            }
        }

        throw new TimeoutException($"No '{text}' reported.");
    }

    [Fact]
    public async Task Taking_control_back_lets_go_of_the_keys_the_viewer_holds_and_later_input_is_dropped()
    {
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        try
        {
            await screen.OpenAsync(new AgentFrame { Id = 1, Kind = "req", Op = "screen.open", Data = new JsonObject { ["session"] = Session, ["picture"] = "tiles", ["quality"] = "auto" } }, log.SendAsync);

            screen.Event(Evt("screen.input", new JsonObject { ["t"] = "k", ["s"] = 0x1e, ["e"] = false, ["d"] = true }));
            await WaitForAsync(log, "key 1e down");

            screen.Event(Evt("screen.mode", new JsonObject { ["viewOnly"] = true }));
            await WaitForAsync(log, "key 1e up");

            // Watching now: a further key never reaches the machine.
            screen.Event(Evt("screen.input", new JsonObject { ["t"] = "k", ["s"] = 0x30, ["e"] = false, ["d"] = true }));
            await Task.Delay(300);
            var reported = new List<string>();
            while (log.Count("screen.debug") > 0)
            {
                reported.Add((await log.NextAsync("screen.debug")).Text("text") ?? "");
            }

            Assert.DoesNotContain("key 30 down", reported);
        }
        finally
        {
            screen.Event(Evt("screen.close", new JsonObject()));
        }
    }
}
