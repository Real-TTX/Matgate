using System.Runtime.CompilerServices;

namespace Matgate.Display.Video;

// From the picture of a decoder (I420: a plane of luma, a plane each of blue and red chroma at half the size both ways, limited range) to the
// frame buffer of a screen: BGRX, four bytes a pixel, the fourth one 255. The other way round is ColorConverter.
internal static unsafe class I420Convert
{
    // Pictures this large are converted on several threads; a smaller one is quicker on one.
    private const int ParallelPixels = 640 * 360;

    // Sixteen-bit fractions of the factors the matrices give (16.16 fixed point), rounded.
    private readonly record struct Factors(int Luma, int RedFromV, int GreenFromU, int GreenFromV, int BlueFromU);

    private static readonly Factors Bt709 = new(76309, 117489, 13975, 34925, 138438);
    private static readonly Factors Bt601 = new(76309, 104597, 25675, 53279, 132201);

    public static void ToBgrx(
        byte* y,
        int strideY,
        byte* u,
        byte* v,
        int strideChroma,
        int width,
        int height,
        byte[] target,
        YuvMatrix matrix)
    {
        var factors = matrix == YuvMatrix.Bt601 ? Bt601 : Bt709;
        var pairs = (height + 1) / 2;
        if (target.Length < width * height * 4)
        {
            throw new ArgumentException("The target is too small for the picture.", nameof(target));
        }

        fixed (byte* output = target)
        {
            var (planeY, planeU, planeV, destination) = ((nint)y, (nint)u, (nint)v, (nint)output);
            if (width * height < ParallelPixels)
            {
                Rows(0, pairs, planeY, strideY, planeU, planeV, strideChroma, width, height, destination, factors);
                return;
            }

            // In bands of a few row pairs each: the rows are independent of each other.
            const int band = 8;
            Parallel.For(0, (pairs + band - 1) / band, index =>
                Rows(index * band, Math.Min(pairs, (index + 1) * band), planeY, strideY, planeU, planeV, strideChroma, width, height, destination, factors));
        }
    }

    // The row pairs `first` up to (not including) `end`; an odd last row has no partner and is converted alone.
    private static void Rows(
        int first,
        int end,
        nint planeY,
        int strideY,
        nint planeU,
        nint planeV,
        int strideChroma,
        int width,
        int height,
        nint destination,
        Factors factors)
    {
        for (var pair = first; pair < end; pair++)
        {
            var chromaRow = pair * strideChroma;
            for (var line = pair * 2; line < Math.Min(height, pair * 2 + 2); line++)
            {
                var luma = (byte*)planeY + (long)line * strideY;
                var blueChroma = (byte*)planeU + chromaRow;
                var redChroma = (byte*)planeV + chromaRow;
                var pixel = (byte*)destination + (long)line * width * 4;
                for (var x = 0; x < width; x++)
                {
                    var chroma = x >> 1;
                    var blue = blueChroma[chroma] - 128;
                    var red = redChroma[chroma] - 128;
                    var scaled = (luma[x] - 16) * factors.Luma + 32768;
                    pixel[0] = Clamp((scaled + factors.BlueFromU * blue) >> 16);
                    pixel[1] = Clamp((scaled - factors.GreenFromU * blue - factors.GreenFromV * red) >> 16);
                    pixel[2] = Clamp((scaled + factors.RedFromV * red) >> 16);
                    pixel[3] = 255;
                    pixel += 4;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
}
