using System.Diagnostics;
using Xunit;

namespace Matgate.Display.Video.Tests;

// A remote desktop that keeps its own size - the user's Mac mini with 3440 x 1440 - shown in a window of 1400 x 900:
// what a picture costs when it is encoded as it is, and when it is made as small as the window shows it first (what
// ScreenSession does since 0.59.0). Scrolling text, the most common thing that moves on a desktop. The time on this
// machine says little about a small server without AVX2; the bytes are what every connection has to carry.
[Collection("Speed")]
public sealed class KeptSizeSpeedTests
{
    private const int Pictures = 60;

    [Fact]
    public void A_picture_made_as_small_as_the_window_costs_a_fraction()
    {
        Assert.SkipUnless(H264Encoder.IsAvailable, "libopenh264 is not available: " + H264Encoder.UnavailableReason);
        const int width = 3440;
        const int height = 1440;
        var page = Video.Tests.Pictures.TextPage(width, height * 2);
        var source = new byte[width * height * 4];

        // As ScreenSession sets the encoder up: four threads for a picture larger than 1920 x 1080, one below.
        var whole = Measure(width, height, threads: 4, page, source, scaler: null);
        var small = Measure(1400, 586, threads: 1, page, source, new Downscaler(width, height, 1400, 586));

        Report.Line($"kept size 3440x1440 scrolling, as it is:       scale 0.00 ms, convert {whole.Convert:F2} ms, encode {whole.Encode:F2} ms, {whole.Bytes / 1024.0:F1} KB a picture");
        Report.Line($"kept size 3440x1440 scrolling, made 1400x586: scale {small.Scale:F2} ms, convert {small.Convert:F2} ms, encode {small.Encode:F2} ms, {small.Bytes / 1024.0:F1} KB a picture");
        Assert.True(small.Bytes * 2 < whole.Bytes, $"made smaller {small.Bytes} bytes a picture, as it is {whole.Bytes}");
        Assert.True(small.Encode < whole.Encode * 4, $"made smaller {small.Encode:F1} ms to encode, as it is {whole.Encode:F1} ms");
    }

    private sealed record Cost(double Scale, double Convert, double Encode, double Bytes);

    // What a picture takes from the remote desktop's pixels to H.264 (made smaller where there is a scaler): the
    // median of each step's milliseconds, and the average bytes of a picture after the first.
    private static Cost Measure(int width, int height, int threads, byte[] page, byte[] source, Downscaler? scaler)
    {
        var sourceWidth = scaler?.SourceWidth ?? width;
        var sourceHeight = scaler?.SourceHeight ?? height;
        using var frame = new I420Frame(width, height);
        using var encoder = new H264Encoder(width, height, 60, EncoderTests.Ceiling(width, height), new H264EncoderOptions { Threads = threads });
        var scale = new List<double>();
        var convert = new List<double>();
        var encode = new List<double>();
        long bytes = 0;
        for (var i = 0; i < Pictures; i++)
        {
            Video.Tests.Pictures.Scroll(page, source, sourceWidth, sourceHeight, i * 6);
            var started = Stopwatch.GetTimestamp();
            var pixels = source;
            if (scaler is not null)
            {
                scaler.Render(source, sourceWidth * 4, 0, 0, sourceWidth, sourceHeight);
                pixels = scaler.Pixels;
            }

            var scaled = Stopwatch.GetTimestamp();
            ColorConverter.BgrxToI420(pixels, width * 4, frame, 0, 0, width, height);
            var converted = Stopwatch.GetTimestamp();
            var unit = encoder.Encode(frame, i == 0, out _);
            var encoded = Stopwatch.GetTimestamp();
            scale.Add(Stopwatch.GetElapsedTime(started, scaled).TotalMilliseconds);
            convert.Add(Stopwatch.GetElapsedTime(scaled, converted).TotalMilliseconds);
            encode.Add(Stopwatch.GetElapsedTime(converted, encoded).TotalMilliseconds);
            if (i > 0)
            {
                bytes += unit.Length;
            }
        }

        // The first pictures pay for the runtime warming up.
        static double Median(List<double> values) => values.Skip(5).Order().ElementAt((values.Count - 5) / 2);
        return new Cost(Median(scale), Median(convert), Median(encode), bytes / (double)(Pictures - 1));
    }
}
