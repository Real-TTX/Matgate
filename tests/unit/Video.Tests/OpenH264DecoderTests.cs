using Xunit;

namespace Matgate.Display.Video.Tests;

// The decoder against a real OpenH264 library, fed with streams made by hand (H264PcmStream: macroblocks of raw samples, so what comes out
// is exactly what went in, up to the colour conversion, which is checked against a float calculation).
public sealed class OpenH264DecoderTests
{
    private const int Width = 64;
    private const int Height = 48;

    private static OpenH264Decoder Open()
    {
        Assert.SkipUnless(DecoderLibrary.Path is not null, DecoderLibrary.Why);
        return OpenH264Decoder.Open(DecoderLibrary.Path!);
    }

    // Planes with a gradient in luma and a different, slowly changing colour in each of the chroma planes.
    private static (byte[] Y, byte[] U, byte[] V) Planes(int width, int height, int seed)
    {
        var y = new byte[width * height];
        var u = new byte[width / 2 * (height / 2)];
        var v = new byte[u.Length];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                y[row * width + column] = (byte)(16 + (column * 3 + row * 2 + seed * 17) % 200);
            }
        }

        for (var row = 0; row < height / 2; row++)
        {
            for (var column = 0; column < width / 2; column++)
            {
                u[row * (width / 2) + column] = (byte)(64 + (column * 5 + seed * 11) % 128);
                v[row * (width / 2) + column] = (byte)(64 + (row * 7 + seed * 5) % 128);
            }
        }

        return (y, u, v);
    }

    // What the picture's colours must be, calculated in floating point; the decoder's integer arithmetic may be off by a little.
    internal static void AssertPicture(BgrxPicture picture, int width, int height, byte[] y, byte[] u, byte[] v, YuvMatrix matrix = YuvMatrix.Bt709)
    {
        Assert.Equal((width, height), (picture.Width, picture.Height));
        Assert.Equal(width * height * 4, picture.Pixels.Length);
        var (kr, kb) = matrix == YuvMatrix.Bt709 ? (0.2126, 0.0722) : (0.299, 0.114);
        var kg = 1 - kr - kb;
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var luma = (y[row * width + column] - 16) * 255.0 / 219;
                var blue = (u[row / 2 * (width / 2) + column / 2] - 128) * 255.0 / 224;
                var red = (v[row / 2 * (width / 2) + column / 2] - 128) * 255.0 / 224;
                var expected = new[]
                {
                    luma + 2 * (1 - kb) * blue,
                    luma - 2 * (1 - kb) * kb / kg * blue - 2 * (1 - kr) * kr / kg * red,
                    luma + 2 * (1 - kr) * red,
                };
                var offset = (row * width + column) * 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    var clamped = Math.Clamp(expected[channel], 0, 255);
                    Assert.True(
                        Math.Abs(picture.Pixels[offset + channel] - clamped) <= 1.5,
                        $"({column},{row}) channel {channel}: {picture.Pixels[offset + channel]} instead of {clamped:0.0}");
                }

                Assert.Equal(255, picture.Pixels[offset + 3]);
            }
        }
    }

    [Fact]
    public void A_library_is_opened_and_names_its_version()
    {
        using var decoder = Open();
        Assert.StartsWith("2.", decoder.Version);
    }

    [Fact]
    public void A_key_picture_comes_out_with_the_samples_that_went_in()
    {
        using var decoder = Open();
        var (y, u, v) = Planes(Width, Height, 1);
        var picture = new BgrxPicture();
        Assert.Equal(H264Result.Picture, decoder.Decode(new H264PcmStream(Width, Height).KeyPicture(y, u, v), picture));
        AssertPicture(picture, Width, Height, y, u, v);
    }

    [Fact]
    public void The_colour_matrix_the_caller_names_is_the_one_used()
    {
        using var decoder = Open();
        var (y, u, v) = Planes(Width, Height, 2);
        var picture = new BgrxPicture();
        Assert.Equal(H264Result.Picture, decoder.Decode(new H264PcmStream(Width, Height).KeyPicture(y, u, v), picture, YuvMatrix.Bt601));
        AssertPicture(picture, Width, Height, y, u, v, YuvMatrix.Bt601);
    }

    [Fact]
    public void Later_pictures_copy_the_last_one_and_replace_single_macroblocks()
    {
        using var decoder = Open();
        var stream = new H264PcmStream(Width, Height);
        var (y, u, v) = Planes(Width, Height, 3);
        var picture = new BgrxPicture();
        Assert.Equal(H264Result.Picture, decoder.Decode(stream.KeyPicture(y, u, v), picture));

        // A copy: nothing changed.
        for (var count = 0; count < 20; count++)
        {
            Assert.Equal(H264Result.Picture, decoder.Decode(stream.SamePicture(), picture));
        }

        AssertPicture(picture, Width, Height, y, u, v);

        // Macroblocks 1 and 6 (of 4 x 3) come from another picture.
        var (y2, u2, v2) = Planes(Width, Height, 9);
        Assert.Equal(H264Result.Picture, decoder.Decode(stream.Changed([1, 6], y2, u2, v2), picture));
        foreach (var macroblock in new[] { 1, 6 })
        {
            var (left, top) = (macroblock % 4 * 16, macroblock / 4 * 16);
            for (var line = 0; line < 16; line++)
            {
                Array.Copy(y2, (top + line) * Width + left, y, (top + line) * Width + left, 16);
            }

            for (var line = 0; line < 8; line++)
            {
                Array.Copy(u2, (top / 2 + line) * (Width / 2) + left / 2, u, (top / 2 + line) * (Width / 2) + left / 2, 8);
                Array.Copy(v2, (top / 2 + line) * (Width / 2) + left / 2, v, (top / 2 + line) * (Width / 2) + left / 2, 8);
            }
        }

        AssertPicture(picture, Width, Height, y, u, v);
    }

    [Fact]
    public void A_picture_of_another_size_follows_when_the_stream_starts_again()
    {
        using var decoder = Open();
        var picture = new BgrxPicture();
        var (y, u, v) = Planes(Width, Height, 4);
        Assert.Equal(H264Result.Picture, decoder.Decode(new H264PcmStream(Width, Height).KeyPicture(y, u, v), picture));
        var (y2, u2, v2) = Planes(96, 32, 5);
        Assert.Equal(H264Result.Picture, decoder.Decode(new H264PcmStream(96, 32).KeyPicture(y2, u2, v2), picture));
        AssertPicture(picture, 96, 32, y2, u2, v2);
    }

    [Fact]
    public void A_stream_that_does_not_start_at_a_key_frame_gives_no_picture()
    {
        using var decoder = Open();
        var stream = new H264PcmStream(Width, Height);
        var (y, u, v) = Planes(Width, Height, 6);
        stream.KeyPicture(y, u, v);
        var picture = new BgrxPicture();
        Assert.NotEqual(H264Result.Picture, decoder.Decode(stream.SamePicture(), picture));

        // And the key frame that follows is decoded as it should be.
        Assert.Equal(H264Result.Picture, decoder.Decode(stream.KeyPicture(y, u, v), picture));
        AssertPicture(picture, Width, Height, y, u, v);
    }

    [Fact]
    public void Garbage_and_nothing_are_no_picture_and_do_no_harm()
    {
        using var decoder = Open();
        var picture = new BgrxPicture();
        Assert.Equal(H264Result.NeedMoreData, decoder.Decode([], picture));
        var noise = new byte[5000];
        new Random(7).NextBytes(noise);
        Assert.NotEqual(H264Result.Picture, decoder.Decode(noise, picture));
        Assert.NotEqual(H264Result.Picture, decoder.Decode([0, 0, 0, 1, 0x65, 1, 2, 3], picture));

        // The decoder still works afterwards.
        var (y, u, v) = Planes(Width, Height, 8);
        Assert.Equal(H264Result.Picture, decoder.Decode(new H264PcmStream(Width, Height).KeyPicture(y, u, v), picture));
        AssertPicture(picture, Width, Height, y, u, v);
    }

    [Fact]
    public void A_large_picture_is_converted_on_several_threads_to_the_same_colours()
    {
        using var decoder = Open();
        var (y, u, v) = Planes(1280, 720, 10);
        var picture = new BgrxPicture();
        Assert.Equal(H264Result.Picture, decoder.Decode(new H264PcmStream(1280, 720).KeyPicture(y, u, v), picture));
        AssertPicture(picture, 1280, 720, y, u, v);
    }

    [Fact]
    public void A_file_that_is_not_the_library_is_refused_with_a_reason()
    {
        var folder = Directory.CreateTempSubdirectory("matgate-decoder-");
        try
        {
            var text = Path.Combine(folder.FullName, "openh264.dll");
            File.WriteAllText(text, "this is not a library");
            Assert.False(OpenH264Decoder.TryOpen(text, out var decoder, out var problem));
            Assert.Null(decoder);
            Assert.False(string.IsNullOrEmpty(problem));
            Assert.False(OpenH264Decoder.TryOpen(Path.Combine(folder.FullName, "missing.dll"), out _, out var missing));
            Assert.False(string.IsNullOrEmpty(missing));
            Assert.Throws<OpenH264Exception>(() => OpenH264Decoder.Open(text));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_converter_gives_the_colours_of_the_matrix_without_a_library()
    {
        // Limited range white, black and mid grey.
        var y = new byte[] { 235, 16, 126, 81 };
        var u = new byte[] { 128 };
        var v = new byte[] { 128 };
        var target = new byte[16];
        unsafe
        {
            fixed (byte* pointerY = y, pointerU = u, pointerV = v)
            {
                I420Convert.ToBgrx(pointerY, 2, pointerU, pointerV, 1, 2, 2, target, YuvMatrix.Bt709);
            }
        }

        Assert.Equal(new byte[] { 255, 255, 255, 255, 0, 0, 0, 255 }, target[..8]);
        Assert.InRange(target[8], 126, 129);
        Assert.Equal(255, target[11]);
    }
}
