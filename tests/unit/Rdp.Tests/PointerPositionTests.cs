namespace Matgate.Display.Rdp.Tests;

// The server moving the session's pointer by itself (MS-RDPBCGR 2.2.9.1.2.1.4 fast-path TS_FP_POINTERPOSATTRIBUTE, update code 8; 2.2.9.1.1.4.2 slow-path TS_PTRMSGTYPE_POSITION, 3):
// the client tells whoever shows the session, so the browser can draw the pointer where it really is (a program set it, or somebody steers the session another way).
public sealed class PointerPositionTests
{
    private static RdpClient Client(Handler handler) => new(new RdpOptions { Host = "server", Width = 1280, Height = 800 }, handler);

    [Fact]
    public void A_fast_path_position_update_moves_the_pointer()
    {
        var handler = new Handler();
        // xPos 0x0123 = 291, yPos 0x0456 = 1110, little-endian.
        Client(handler).FastUpdate(8, [0x23, 0x01, 0x56, 0x04]);
        Assert.Equal(new[] { (291, 1110) }, handler.Moves);
    }

    [Fact]
    public void A_slow_path_position_message_moves_the_pointer()
    {
        var handler = new Handler();
        // messageType 3 (TS_PTRMSGTYPE_POSITION), pad2Octets, then xPos 640, yPos 400.
        Client(handler).SlowPointer([0x03, 0x00, 0x00, 0x00, 0x80, 0x02, 0x90, 0x01]);
        Assert.Equal(new[] { (640, 400) }, handler.Moves);
    }

    [Fact]
    public void A_short_position_update_is_dropped_and_the_other_pointer_messages_still_work()
    {
        var handler = new Handler();
        var client = Client(handler);
        client.FastUpdate(8, [0x23, 0x01]);
        client.SlowPointer([0x03, 0x00, 0x00, 0x00, 0x80]);
        Assert.Empty(handler.Moves);

        // System pointer hidden (slow path, type 1, 0) and the default pointer (fast path 6): as before.
        client.SlowPointer([0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        client.FastUpdate(6, []);
        Assert.Equal(new[] { "hidden", "default" }, handler.Calls);
    }

    private sealed class Handler : IRdpHandler
    {
        public List<(int X, int Y)> Moves { get; } = [];

        public List<string> Calls { get; } = [];

        public void Updated(int x, int y, int width, int height)
        {
        }

        public void Resized(int width, int height)
        {
        }

        public void Cursor(int hotX, int hotY, int width, int height, ReadOnlySpan<byte> rgba)
        {
        }

        public void CursorHidden() => Calls.Add("hidden");

        public void CursorDefault() => Calls.Add("default");

        public void PointerMoved(int x, int y) => Moves.Add((x, y));
    }
}
