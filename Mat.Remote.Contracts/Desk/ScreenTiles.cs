using System.IO.Compression;

namespace Mat.Remote.Contracts.Desk;

// The picture format "tiles" of the Desk-API v1 (DeskApi.PictureTiles): a screen as the rectangles that changed, each as one "screen.tiles" message
// - data: seq, key (the whole screen), format, x, y, width, height, screenWidth, screenHeight - whose payload is the rectangle packed by Pack.
// Matgate's own session for apps (Matgate.Display.ScreenSession) and the agent's desk mode (Mat.Agent) both pack with this class, and
// the viewers (ThixDesk) unpack with it, so the three cannot drift apart.
public static class ScreenTiles
{
    // How a tile is packed: 4 bytes a pixel (blue, green, red, unused), row after row without gaps, zlib (RFC 1950).
    public const string Format = "bgrx-zlib";

    public const string Op = "screen.tiles";

    // The rectangle (x, y, width, height) of a picture whose rows are `stride` bytes apart.
    public static byte[] Pack(ReadOnlySpan<byte> pixels, int stride, int x, int y, int width, int height)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = width * 4;
            for (var line = 0; line < height; line++)
            {
                zlib.Write(pixels.Slice((y + line) * stride + x * 4, row));
            }
        }

        return output.ToArray();
    }

    // The rows of a packed tile, `width * 4` bytes each, without gaps. InvalidDataException when it does not hold exactly that.
    public static byte[] Unpack(ReadOnlySpan<byte> packed, int width, int height)
    {
        var expected = checked((long)width * height * 4);
        if (width < 1 || height < 1 || expected > int.MaxValue)
        {
            throw new InvalidDataException("A tile has no such size.");
        }

        var rows = new byte[expected];
        using var input = new MemoryStream(packed.ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        var read = 0;
        while (read < rows.Length)
        {
            var count = zlib.Read(rows, read, rows.Length - read);
            if (count == 0)
            {
                throw new InvalidDataException("A tile is shorter than its size.");
            }

            read += count;
        }

        if (zlib.ReadByte() >= 0)
        {
            throw new InvalidDataException("A tile is longer than its size.");
        }

        return rows;
    }
}
