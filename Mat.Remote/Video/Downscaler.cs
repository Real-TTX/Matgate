using System.Runtime.Intrinsics;

namespace Matgate.Display.Video;

// A remote desktop made smaller before it is encoded - for one that is larger than what the viewer sees of it and
// cannot change its own size (a Mac, many VNC servers). Every pixel of the smaller picture is the average of the
// block of pixels it stands for, so text stays as readable as it can at that size. Both pictures are BGRX, four
// bytes a pixel, top row first; the smaller one lives here (Pixels) and only the part a change touched is made anew.
//
// Done in two steps for each row of the smaller picture: the rows of its blocks are added up, column by column
// (vectors, the bulk of the work), and then the columns of each block - with a table instead of a division for the
// average. A large part (a whole picture) is split into bands, made side by side.
public sealed unsafe class Downscaler
{
    // Rows of the larger picture a block may have: the sums of a column are 16 bits, which hold 257 of them.
    private const int MaxBlockRows = 256;

    // From this many pixels of the larger picture on, a part is made in bands side by side.
    private const long BandPixels = 300_000;

    // Where the block of each column (row) of the smaller picture begins in the larger one; the last entry is the
    // larger picture's width (height). Every block is at least one pixel.
    private readonly int[] _columns;
    private readonly int[] _rows;

    // For each number of pixels a block can have: the average for every sum, rounded.
    private readonly byte[]?[] _averages;

    // One row of sums for each band: blue, green, red and the unused byte for each pixel of the larger picture.
    private readonly ushort[][] _sums;

    public Downscaler(int sourceWidth, int sourceHeight, int width, int height)
    {
        if (width < 1 || height < 1 || width > sourceWidth || height > sourceHeight)
        {
            throw new ArgumentException("The smaller picture has to fit into the larger one.");
        }

        if ((sourceHeight + height - 1) / height > MaxBlockRows)
        {
            throw new ArgumentException("The smaller picture is too small for the larger one.");
        }

        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
        _columns = Bounds(sourceWidth, width);
        _rows = Bounds(sourceHeight, height);

        // A block is as wide (high) as the larger picture divided by the smaller one, or one more.
        var columns = sourceWidth / width;
        var rows = sourceHeight / height;
        _averages = new byte[]?[(rows + 1) * (columns + 1) + 1];
        foreach (var blockRows in new[] { rows, rows + 1 })
        {
            foreach (var blockColumns in new[] { columns, columns + 1 })
            {
                var count = blockRows * blockColumns;
                if (count > 0 && _averages[count] is null)
                {
                    var table = new byte[count * 255 + 1];
                    for (var sum = 0; sum < table.Length; sum++)
                    {
                        table[sum] = (byte)((sum + count / 2) / count);
                    }

                    _averages[count] = table;
                }
            }
        }

        var bands = Math.Clamp(Environment.ProcessorCount, 1, 4);
        _sums = new ushort[bands][];
        for (var band = 0; band < bands; band++)
        {
            _sums[band] = new ushort[sourceWidth * 4];
        }
    }

    public int SourceWidth { get; }

    public int SourceHeight { get; }

    public int Width { get; }

    public int Height { get; }

    // The smaller picture; its stride is Width * 4.
    public byte[] Pixels { get; }

    // Makes the part of the smaller picture anew that the given rectangle of the larger one falls into, and says
    // which part that is (an empty rectangle when the rectangle is outside the picture).
    public (int X, int Y, int Width, int Height) Render(ReadOnlySpan<byte> source, int stride, int x, int y, int width, int height)
    {
        var left = Math.Clamp(x, 0, SourceWidth);
        var top = Math.Clamp(y, 0, SourceHeight);
        var right = Math.Clamp((long)x + width, left, SourceWidth);
        var bottom = Math.Clamp((long)y + height, top, SourceHeight);
        if (left >= right || top >= bottom)
        {
            return default;
        }

        if (stride < SourceWidth * 4 || source.Length < (long)(SourceHeight - 1) * stride + (long)SourceWidth * 4)
        {
            throw new ArgumentException("The source is smaller than its picture.", nameof(source));
        }

        // The blocks the rectangle touches: a column of the larger picture belongs to the block whose beginning
        // is the last one at or before it.
        var firstColumn = (int)((long)left * Width / SourceWidth);
        var endColumn = (int)Math.Min(Width, ((long)right * Width + SourceWidth - 1) / SourceWidth);
        var firstRow = (int)((long)top * Height / SourceHeight);
        var endRow = (int)Math.Min(Height, ((long)bottom * Height + SourceHeight - 1) / SourceHeight);

        fixed (byte* pixels = source)
        {
            var pixelCount = (long)(_columns[endColumn] - _columns[firstColumn]) * (_rows[endRow] - _rows[firstRow]);
            var bands = (int)Math.Min(Math.Min(_sums.Length, endRow - firstRow), pixelCount / BandPixels + 1);
            if (bands <= 1)
            {
                RenderRows(pixels, stride, firstRow, endRow, firstColumn, endColumn, _sums[0]);
            }
            else
            {
                // A pinned address can go into the bands; the span itself cannot.
                var address = (nint)pixels;
                var rows = endRow - firstRow;
                Parallel.For(0, bands, band => RenderRows(
                    (byte*)address,
                    stride,
                    firstRow + rows * band / bands,
                    firstRow + rows * (band + 1) / bands,
                    firstColumn,
                    endColumn,
                    _sums[band]));
            }
        }

        return (firstColumn, firstRow, endColumn - firstColumn, endRow - firstRow);
    }

    private void RenderRows(byte* source, int stride, int firstRow, int endRow, int firstColumn, int endColumn, ushort[] buffer)
    {
        var sourceLeft = _columns[firstColumn];
        var length = (_columns[endColumn] - sourceLeft) * 4;
        fixed (ushort* sums = buffer)
        fixed (byte* pixels = Pixels)
        {
            for (var row = firstRow; row < endRow; row++)
            {
                var rowTop = _rows[row];
                var rowBottom = _rows[row + 1];
                var line = source + (long)rowTop * stride + sourceLeft * 4;
                Widen(line, sums, length);
                for (var next = rowTop + 1; next < rowBottom; next++)
                {
                    line += stride;
                    Add(line, sums, length);
                }

                var lines = rowBottom - rowTop;
                var sum = sums;
                var target = pixels + ((long)row * Width + firstColumn) * 4;
                for (var column = firstColumn; column < endColumn; column++)
                {
                    var columns = _columns[column + 1] - _columns[column];
                    uint blue = 0, green = 0, red = 0;
                    for (var pixel = 0; pixel < columns; pixel++, sum += 4)
                    {
                        blue += sum[0];
                        green += sum[1];
                        red += sum[2];
                    }

                    var average = _averages[lines * columns]!;
                    target[0] = average[blue];
                    target[1] = average[green];
                    target[2] = average[red];
                    target[3] = 255;
                    target += 4;
                }
            }
        }
    }

    private static int[] Bounds(int source, int target)
    {
        var bounds = new int[target + 1];
        for (var index = 0; index <= target; index++)
        {
            bounds[index] = (int)((long)index * source / target);
        }

        return bounds;
    }

    // The first row of a block: its bytes become the sums.
    private static void Widen(byte* row, ushort* sums, int length)
    {
        var index = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; index + 32 <= length; index += 32)
            {
                var (low, high) = Vector256.Widen(Vector256.Load(row + index));
                low.Store(sums + index);
                high.Store(sums + index + 16);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; index + 16 <= length; index += 16)
            {
                var (low, high) = Vector128.Widen(Vector128.Load(row + index));
                low.Store(sums + index);
                high.Store(sums + index + 8);
            }
        }

        for (; index < length; index++)
        {
            sums[index] = row[index];
        }
    }

    // Every further row: added to the sums.
    private static void Add(byte* row, ushort* sums, int length)
    {
        var index = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; index + 32 <= length; index += 32)
            {
                var (low, high) = Vector256.Widen(Vector256.Load(row + index));
                (Vector256.Load(sums + index) + low).Store(sums + index);
                (Vector256.Load(sums + index + 16) + high).Store(sums + index + 16);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; index + 16 <= length; index += 16)
            {
                var (low, high) = Vector128.Widen(Vector128.Load(row + index));
                (Vector128.Load(sums + index) + low).Store(sums + index);
                (Vector128.Load(sums + index + 8) + high).Store(sums + index + 8);
            }
        }

        for (; index < length; index++)
        {
            sums[index] += row[index];
        }
    }

    // For the tests: one row added to the sums, the way Render does it.
    internal static void Add(ReadOnlySpan<byte> row, Span<ushort> sums)
    {
        if (sums.Length < row.Length)
        {
            throw new ArgumentException("There are fewer sums than bytes.", nameof(sums));
        }

        fixed (byte* bytes = row)
        fixed (ushort* target = sums)
        {
            Add(bytes, target, row.Length);
        }
    }
}
