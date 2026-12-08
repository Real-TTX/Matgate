using Mat.Remote.Contracts.Desk;
using Matgate.Agent.Screen;
using Xunit;

namespace Matgate.DeskHost.Tests;

// The picture "tiles": the rectangle that changed, packed as the server and the viewers pack it.
public sealed class TileEncoderTests
{
    private const int Width = 64;
    private const int Height = 48;

    // A test picture: a gradient, so that every pixel differs from its neighbours.
    private static byte[] Picture(int seed = 0)
    {
        var picture = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var offset = (y * Width + x) * 4;
                picture[offset] = (byte)(x * 3 + seed);
                picture[offset + 1] = (byte)(y * 5);
                picture[offset + 2] = (byte)(x + y);
                picture[offset + 3] = 255;
            }
        }

        return picture;
    }

    private static void Set(byte[] picture, int x, int y, byte blue)
    {
        picture[(y * Width + x) * 4] = blue;
    }

    [Fact]
    public void The_first_picture_is_the_whole_screen_and_unpacks_to_the_same_pixels()
    {
        var encoder = new TileEncoder(Width, Height);
        var picture = Picture();

        var tile = encoder.Next(picture, key: false)!;

        Assert.Equal((0, 0, Width, Height, true), (tile.X, tile.Y, tile.Width, tile.Height, tile.Whole));
        Assert.Equal(picture, ScreenTiles.Unpack(tile.Packed, Width, Height));
    }

    [Fact]
    public void A_picture_that_did_not_change_is_no_tile()
    {
        var encoder = new TileEncoder(Width, Height);
        var picture = Picture();
        encoder.Next(picture, false);

        Assert.Null(encoder.Next(picture, false));
        Assert.Null(encoder.Next(Picture(), false));
    }

    [Fact]
    public void One_changed_pixel_is_a_tile_of_one_pixel()
    {
        var encoder = new TileEncoder(Width, Height);
        var picture = Picture();
        encoder.Next(picture, false);

        Set(picture, 10, 20, 7);
        var tile = encoder.Next(picture, false)!;

        Assert.Equal((10, 20, 1, 1, false), (tile.X, tile.Y, tile.Width, tile.Height, tile.Whole));
        Assert.Equal(picture.AsSpan((20 * Width + 10) * 4, 4).ToArray(), ScreenTiles.Unpack(tile.Packed, 1, 1));
    }

    [Fact]
    public void Changes_in_two_places_are_one_rectangle_that_holds_both()
    {
        var encoder = new TileEncoder(Width, Height);
        var picture = Picture();
        encoder.Next(picture, false);

        Set(picture, 5, 40, 1);
        Set(picture, 50, 3, 1);
        Set(picture, 20, 20, 1);
        var tile = encoder.Next(picture, false)!;

        Assert.Equal((5, 3, 46, 38), (tile.X, tile.Y, tile.Width, tile.Height));
        // The tile is the rectangle of the new picture.
        var expected = new List<byte>();
        for (var row = 3; row < 3 + 38; row++)
        {
            expected.AddRange(picture.AsSpan((row * Width + 5) * 4, 46 * 4).ToArray());
        }

        Assert.Equal(expected, ScreenTiles.Unpack(tile.Packed, 46, 38));
        // What was sent is what the next comparison starts from.
        Assert.Null(encoder.Next(picture, false));
    }

    [Fact]
    public void A_key_picture_is_the_whole_screen_again_even_when_nothing_changed()
    {
        var encoder = new TileEncoder(Width, Height);
        var picture = Picture();
        encoder.Next(picture, false);

        var tile = encoder.Next(picture, key: true)!;

        Assert.True(tile.Whole);
        Assert.Equal((Width, Height), (tile.Width, tile.Height));
    }

    [Fact]
    public void The_fourth_byte_of_a_pixel_is_not_shown_and_a_change_in_it_alone_is_none()
    {
        var encoder = new TileEncoder(Width, Height);
        var picture = Picture();
        encoder.Next(picture, false);

        picture[(5 * Width + 5) * 4 + 3] = 0;

        Assert.Null(encoder.Next(picture, false));
    }

    [Fact]
    public void Tiles_laid_over_each_other_give_the_picture_the_viewer_must_see()
    {
        var encoder = new TileEncoder(Width, Height);
        var random = new Random(7);
        var picture = Picture();
        var screen = new byte[picture.Length];

        void Apply(TileFrame tile)
        {
            var rows = ScreenTiles.Unpack(tile.Packed, tile.Width, tile.Height);
            for (var row = 0; row < tile.Height; row++)
            {
                Buffer.BlockCopy(rows, row * tile.Width * 4, screen, ((tile.Y + row) * Width + tile.X) * 4, tile.Width * 4);
            }
        }

        Apply(encoder.Next(picture, false)!);
        for (var round = 0; round < 60; round++)
        {
            for (var change = random.Next(0, 6); change > 0; change--)
            {
                var x = random.Next(Width);
                var y = random.Next(Height);
                picture[(y * Width + x) * 4] = (byte)random.Next(256);
                picture[(y * Width + x) * 4 + 1] = (byte)random.Next(256);
            }

            if (encoder.Next(picture, false) is { } tile)
            {
                Assert.False(tile.Whole);
                Apply(tile);
            }

            // Whatever the viewer holds is the picture - up to the unused fourth byte.
            for (var index = 0; index < picture.Length; index++)
            {
                if (index % 4 != 3)
                {
                    Assert.Equal(picture[index], screen[index]);
                }
            }
        }
    }

    [Fact]
    public void A_picture_smaller_than_its_size_is_refused()
    {
        var encoder = new TileEncoder(Width, Height);

        Assert.Throws<ArgumentException>(() => encoder.Next(new byte[10], false));
    }

    [Fact]
    public void A_tile_that_is_not_the_size_it_says_is_not_unpacked()
    {
        var packed = ScreenTiles.Pack(Picture(), Width * 4, 0, 0, 4, 4);

        Assert.Throws<InvalidDataException>(() => ScreenTiles.Unpack(packed, 5, 4));
        Assert.Throws<InvalidDataException>(() => ScreenTiles.Unpack(packed, 3, 4));
        Assert.Throws<InvalidDataException>(() => ScreenTiles.Unpack(packed, 0, 4));
    }
}
