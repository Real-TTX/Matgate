using Xunit;

namespace Matgate.Display.Video.Tests;

// The picture of a remote desktop that keeps its own size, made smaller before it is encoded (a Mac with 3440 x 1440
// in a window of 1400 x 900): against the plainest way to say what it should be - every pixel the rounded average of
// its block - for the whole picture and for the part a change touched.
public sealed class DownscalerTests
{
    public static TheoryData<int, int, int, int> Sizes() => new()
    {
        { 4, 4, 2, 2 },
        { 3440, 1440, 1720, 720 },
        { 3440, 1440, 1400, 586 },
        { 1920, 1080, 1366, 768 },
        { 101, 37, 100, 36 },
        { 640, 480, 320, 200 },
        { 5120, 2880, 4096, 2304 },
        { 16384, 2000, 320, 200 },
        { 17, 9, 1, 1 },
    };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void TheWholePictureIsTheAverageOfItsBlocks(int sourceWidth, int sourceHeight, int width, int height)
    {
        var random = new Random(sourceWidth * 7 + width);
        var stride = sourceWidth * 4 + random.Next(3) * 4;
        var source = new byte[stride * sourceHeight];
        random.NextBytes(source);
        var scaler = new Downscaler(sourceWidth, sourceHeight, width, height);

        var area = scaler.Render(source, stride, 0, 0, sourceWidth, sourceHeight);

        Assert.Equal((0, 0, width, height), area);
        Assert.Equal(Reference(source, stride, sourceWidth, sourceHeight, width, height), scaler.Pixels);
    }

    [Fact]
    public void HalfTheSizeIsTheAverageOfTwoByTwo()
    {
        // Blue 0, 10, 20, 31 in the four pixels of the block: 15.25 rounds to 15; green and red the same, plus one.
        byte[] source =
        [
            0, 1, 2, 9, 10, 11, 12, 9,
            20, 21, 22, 9, 31, 32, 33, 9,
        ];
        var scaler = new Downscaler(2, 2, 1, 1);

        scaler.Render(source, 8, 0, 0, 2, 2);

        Assert.Equal(new byte[] { 15, 16, 17, 255 }, scaler.Pixels);
    }

    // The same sizes but the largest, which takes long against the plain reference six times over.
    public static TheoryData<int, int, int, int> PartSizes() => new()
    {
        { 4, 4, 2, 2 },
        { 3440, 1440, 1400, 586 },
        { 1920, 1080, 1366, 768 },
        { 101, 37, 100, 36 },
        { 640, 480, 320, 200 },
        { 17, 9, 1, 1 },
    };

    [Theory]
    [MemberData(nameof(PartSizes))]
    public void APartThatChangedIsMadeAnewAndComesOutAsTheWholeWould(int sourceWidth, int sourceHeight, int width, int height)
    {
        var random = new Random(sourceHeight * 13 + height);
        var stride = sourceWidth * 4;
        var source = new byte[stride * sourceHeight];
        random.NextBytes(source);
        var scaler = new Downscaler(sourceWidth, sourceHeight, width, height);
        scaler.Render(source, stride, 0, 0, sourceWidth, sourceHeight);

        for (var round = 0; round < 6; round++)
        {
            // A rectangle somewhere - a letter typed, a window moved - gets new pixels.
            var x = random.Next(sourceWidth);
            var y = random.Next(sourceHeight);
            var w = 1 + random.Next(Math.Min(sourceWidth - x, 300));
            var h = 1 + random.Next(Math.Min(sourceHeight - y, 200));
            for (var row = y; row < y + h; row++)
            {
                random.NextBytes(source.AsSpan(row * stride + x * 4, w * 4));
            }

            var before = (byte[])scaler.Pixels.Clone();
            var (ax, ay, aw, ah) = scaler.Render(source, stride, x, y, w, h);
            var expected = Reference(source, stride, sourceWidth, sourceHeight, width, height);

            Assert.Equal(expected, scaler.Pixels);
            Assert.True(aw > 0 && ah > 0);

            // Outside the part it names, nothing was touched - the converter takes only that part afterwards.
            for (var row = 0; row < height; row++)
            {
                for (var column = 0; column < width; column++)
                {
                    if (column >= ax && column < ax + aw && row >= ay && row < ay + ah)
                    {
                        continue;
                    }

                    var at = (row * width + column) * 4;
                    Assert.True(before.AsSpan(at, 4).SequenceEqual(expected.AsSpan(at, 4)), $"pixel {column}, {row} changed outside the part that was named");
                }
            }
        }
    }

    [Fact]
    public void ARectangleOutsideThePictureChangesNothing()
    {
        var scaler = new Downscaler(100, 100, 50, 50);
        var source = new byte[100 * 100 * 4];

        Assert.Equal(default, scaler.Render(source, 400, 100, 0, 10, 10));
        Assert.Equal(default, scaler.Render(source, 400, -20, -20, 10, 10));
        Assert.Equal(default, scaler.Render(source, 400, 10, 10, 0, 5));
    }

    [Fact]
    public void ALargerPictureThanTheSourceIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new Downscaler(100, 100, 101, 50));
        Assert.Throws<ArgumentException>(() => new Downscaler(100, 100, 0, 50));
    }

    [Fact]
    public void RowsAreAddedTheSameWithAndWithoutVectors()
    {
        var random = new Random(5);
        foreach (var length in new[] { 0, 4, 15, 16, 17, 64, 100, 13760 })
        {
            var row = new byte[length];
            random.NextBytes(row);
            var sums = new ushort[length];
            var expected = new ushort[length];
            for (var index = 0; index < length; index++)
            {
                // As much as the rows before can have added up: at most 255 short of the top.
                sums[index] = expected[index] = (ushort)random.Next(65536 - 255);
                expected[index] += row[index];
            }

            Downscaler.Add(row, sums);

            Assert.Equal(expected, sums);
        }
    }

    // Every pixel of the smaller picture: the block of the larger one between the same bounds, averaged and rounded.
    private static byte[] Reference(byte[] source, int stride, int sourceWidth, int sourceHeight, int width, int height)
    {
        var result = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            var top = (int)((long)row * sourceHeight / height);
            var bottom = (int)((long)(row + 1) * sourceHeight / height);
            for (var column = 0; column < width; column++)
            {
                var left = (int)((long)column * sourceWidth / width);
                var right = (int)((long)(column + 1) * sourceWidth / width);
                long blue = 0, green = 0, red = 0;
                for (var y = top; y < bottom; y++)
                {
                    for (var x = left; x < right; x++)
                    {
                        var at = y * stride + x * 4;
                        blue += source[at];
                        green += source[at + 1];
                        red += source[at + 2];
                    }
                }

                var count = (long)(bottom - top) * (right - left);
                var target = (row * width + column) * 4;
                result[target] = (byte)((blue + count / 2) / count);
                result[target + 1] = (byte)((green + count / 2) / count);
                result[target + 2] = (byte)((red + count / 2) / count);
                result[target + 3] = 255;
            }
        }

        return result;
    }
}
