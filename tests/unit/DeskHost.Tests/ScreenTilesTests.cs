using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Agent.Screen;
using Xunit;

namespace Matgate.DeskHost.Tests;

// The agent's screen (in test mode: a generated picture with a bar that moves) as tiles, paced by the viewer's acknowledgements.
public sealed class ScreenTilesTests
{
    private static AgentFrame Open(string session, string? picture) => new()
    {
        Id = 1,
        Kind = "req",
        Op = "screen.open",
        Data = new JsonObject { ["session"] = session, ["picture"] = picture, ["quality"] = "auto" },
    };

    private static AgentFrame Ack(string session, long seq) => new()
    {
        Kind = "evt",
        Op = "screen.ack",
        Data = new JsonObject { ["session"] = session, ["seq"] = seq },
    };

    [Fact]
    public async Task The_screen_as_tiles_starts_with_the_whole_picture_and_goes_on_with_what_changed()
    {
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        const string session = "tiles-session-1";
        try
        {
            var opened = await screen.OpenAsync(Open(session, DeskApi.PictureTiles), log.SendAsync);
            var (width, height) = (opened.Int("width"), opened.Int("height"));
            Assert.True(width > 0 && height > 0);

            var first = await log.NextAsync(ScreenTiles.Op);
            Assert.Equal(session, first.Text("session"));
            Assert.True(first.Bool("key"));
            Assert.Equal(ScreenTiles.Format, first.Text("format"));
            Assert.Equal((0, 0, width, height, width, height), (first.Int("x"), first.Int("y"), first.Int("width"), first.Int("height"), first.Int("screenWidth"), first.Int("screenHeight")));
            var pixels = ScreenTiles.Unpack(first.Payload.Span, width, height);
            Assert.Equal(width * height * 4, pixels.Length);
            // The generated picture is a gradient: not one colour.
            Assert.True(pixels.Distinct().Count() > 10);

            screen.Event(Ack(session, first.Long("seq")));
            var second = await log.NextAsync(ScreenTiles.Op);
            Assert.Equal(first.Long("seq") + 1, second.Long("seq"));
            Assert.False(second.Bool("key"));
            // Only the bar moved: a narrow strip, not the screen.
            Assert.True(second.Int("width") < width / 2, $"the tile is {second.Int("width")} wide");
            Assert.Equal(height, second.Int("height"));
            Assert.Equal(second.Int("width") * second.Int("height") * 4, ScreenTiles.Unpack(second.Payload.Span, second.Int("width"), second.Int("height")).Length);

            // The viewer asks for a fresh picture (screen.config with key): the whole screen again.
            screen.Event(Ack(session, second.Long("seq")));
            screen.Event(new AgentFrame { Kind = "evt", Op = "screen.config", Data = new JsonObject { ["session"] = session, ["key"] = true } });
            AgentFrame again;
            do
            {
                again = await log.NextAsync(ScreenTiles.Op);
                screen.Event(Ack(session, again.Long("seq")));
            }
            while (!again.Bool("key"));
            Assert.Equal((width, height), (again.Int("width"), again.Int("height")));
        }
        finally
        {
            screen.Event(new AgentFrame { Kind = "evt", Op = "screen.close", Data = new JsonObject { ["session"] = session } });
        }
    }

    [Fact]
    public async Task Tiles_are_not_sent_faster_than_the_viewer_acknowledges_them()
    {
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        const string session = "tiles-session-2";
        try
        {
            await screen.OpenAsync(Open(session, DeskApi.PictureTiles), log.SendAsync);
            await log.WaitFor(() => log.Count(ScreenTiles.Op) >= 3, "three tiles");

            // Nothing acknowledged: it waits instead of piling pictures up.
            await Task.Delay(700);
            Assert.Equal(3, log.Count(ScreenTiles.Op));
            Assert.Equal(0, log.Count("screen.video"));
        }
        finally
        {
            screen.Event(new AgentFrame { Kind = "evt", Op = "screen.close", Data = new JsonObject { ["session"] = session } });
        }
    }

    [Fact]
    public async Task Without_a_picture_asked_for_the_screen_is_video_as_before()
    {
        var screen = new ScreenPlugin(new AgentCoreConfig());
        var log = new FrameLog();
        const string session = "video-session-1";
        try
        {
            await screen.OpenAsync(Open(session, null), log.SendAsync);
            await log.WaitFor(() => log.Count("screen.video") >= 1 || log.Count(ScreenTiles.Op) >= 1, "a picture");

            Assert.Equal(0, log.Count(ScreenTiles.Op));
        }
        finally
        {
            screen.Event(new AgentFrame { Kind = "evt", Op = "screen.close", Data = new JsonObject { ["session"] = session } });
        }
    }
}
