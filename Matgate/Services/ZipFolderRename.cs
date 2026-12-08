using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Matgate.Services;

// The Mac zip of QuickDesk with its app folder under another name (docs/thixdesk-plan.md, step 6: QuickDesk.app -> QuickDesk_<code>.app).
//
// Done on the bytes of the zip: every entry of QuickDesk.app/ (and of the AppleDouble copy under __MACOSX/) gets another name in its local header and in the central
// directory, and the offsets move with it - nothing else is touched. The compressed data is copied as it is (no unpacking, no packing: a 40 MB zip costs a copy and no
// CPU), and so are the unix permissions (the program must stay executable), the dates, the links and the "made by" byte of every entry (a zip written on Windows says
// MS-DOS there, and unzip then ignores the unix permissions - this way what ditto wrote stays what it wrote). The signature of the app does not depend on the folder's name.
//
// Only the plain zip that ditto and zip write is understood (no zip64, one disk); anything else is refused when the zip is read, before the first byte is sent.
public sealed class ZipFolderRename
{
    // The folder name inside the Mac zip as ThixDesk's CI makes it.
    public const string AppName = "QuickDesk.app";

    private const uint LocalSignature = 0x04034b50;
    private const uint CentralSignature = 0x02014b50;
    private const uint EndSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint DescriptorSignature = 0x08074b50;
    private const int LocalFixed = 30;
    private const int CentralFixed = 46;
    private const int EndFixed = 22;

    private sealed record Entry(byte[] Header, byte[] Name, byte[] Extra, byte[] Comment, long LocalOffset, long CompressedSize, uint Crc);

    private readonly List<Entry> _entries;
    private readonly byte[] _end;
    private readonly string _appName;

    private ZipFolderRename(List<Entry> entries, byte[] end, string appName)
    {
        _entries = entries;
        _end = end;
        _appName = appName;
    }

    // Reads the central directory of a zip; throws InvalidDataException or NotSupportedException when it is not a zip this class can rename in.
    public static ZipFolderRename Read(Stream source, string appName)
    {
        var tailLength = (int)Math.Min(source.Length, EndFixed + ushort.MaxValue);
        var tail = new byte[tailLength];
        source.Seek(source.Length - tailLength, SeekOrigin.Begin);
        source.ReadExactly(tail);

        var endAt = -1;
        for (var at = tailLength - EndFixed; at >= 0; at--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at)) == EndSignature
                && at + EndFixed + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(at + 20)) == tailLength)
            {
                endAt = at;
                break;
            }
        }

        if (endAt < 0)
        {
            throw new InvalidDataException("No end of central directory in the zip.");
        }

        var end = tail.AsSpan(endAt).ToArray();
        if (endAt >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(endAt - 20)) == Zip64LocatorSignature)
        {
            throw new NotSupportedException("zip64 is not supported.");
        }

        var disk = BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(4));
        var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(6));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(10));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(12));
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(16));
        if (disk != 0 || directoryDisk != 0 || BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(8)) != count)
        {
            throw new NotSupportedException("A zip in several parts is not supported.");
        }

        if (count == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue)
        {
            throw new NotSupportedException("zip64 is not supported.");
        }

        if (offset + (long)size > source.Length)
        {
            throw new InvalidDataException("The central directory lies outside the zip.");
        }

        var directory = new byte[size];
        source.Seek(offset, SeekOrigin.Begin);
        source.ReadExactly(directory);

        var entries = new List<Entry>(count);
        var position = 0;
        for (var index = 0; index < count; index++)
        {
            if (position + CentralFixed > directory.Length || BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(position)) != CentralSignature)
            {
                throw new InvalidDataException("The central directory is damaged.");
            }

            var header = directory.AsSpan(position, CentralFixed).ToArray();
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
            var compressed = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
            var local = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(42));
            if (compressed == uint.MaxValue || local == uint.MaxValue || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24)) == uint.MaxValue)
            {
                throw new NotSupportedException("zip64 is not supported.");
            }

            var total = CentralFixed + nameLength + extraLength + commentLength;
            if (position + total > directory.Length || local >= offset)
            {
                throw new InvalidDataException("The central directory is damaged.");
            }

            entries.Add(new Entry(
                header,
                directory.AsSpan(position + CentralFixed, nameLength).ToArray(),
                directory.AsSpan(position + CentralFixed + nameLength, extraLength).ToArray(),
                directory.AsSpan(position + CentralFixed + nameLength + extraLength, commentLength).ToArray(),
                local,
                compressed,
                BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16))));
            position += total;
        }

        return new ZipFolderRename(entries, end, appName);
    }

    // The name of an entry for the new app folder: "QuickDesk.app/..." and the AppleDouble "._QuickDesk.app", also under "__MACOSX/". Names are carried byte for byte.
    public static string Renamed(string entry, string appName)
    {
        var rest = entry;
        var head = "";
        if (rest.StartsWith("__MACOSX/", StringComparison.Ordinal))
        {
            head = "__MACOSX/";
            rest = rest["__MACOSX/".Length..];
        }

        if (rest.StartsWith(AppName, StringComparison.Ordinal) && (rest.Length == AppName.Length || rest[AppName.Length] == '/'))
        {
            return head + appName + rest[AppName.Length..];
        }

        if (rest.StartsWith("._" + AppName, StringComparison.Ordinal) && rest.Length == AppName.Length + 2)
        {
            return head + "._" + appName;
        }

        return entry;
    }

    // Writes the renamed zip to a stream that need not be seekable; the source must be (it is read entry by entry).
    public async Task WriteAsync(Stream source, Stream target, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long position = 0;
            var offsets = new long[_entries.Count];
            var names = new byte[_entries.Count][];
            for (var index = 0; index < _entries.Count; index++)
            {
                var entry = _entries[index];
                names[index] = Encoding.Latin1.GetBytes(Renamed(Encoding.Latin1.GetString(entry.Name), _appName));
                offsets[index] = position;

                source.Seek(entry.LocalOffset, SeekOrigin.Begin);
                var local = new byte[LocalFixed];
                await source.ReadExactlyAsync(local, cancellationToken);
                if (BinaryPrimitives.ReadUInt32LittleEndian(local) != LocalSignature)
                {
                    throw new InvalidDataException("A local header of the zip is damaged.");
                }

                var flags = BinaryPrimitives.ReadUInt16LittleEndian(local.AsSpan(6));
                var oldNameLength = BinaryPrimitives.ReadUInt16LittleEndian(local.AsSpan(26));
                var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(local.AsSpan(28));
                BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(26), (ushort)names[index].Length);
                await target.WriteAsync(local, cancellationToken);
                await target.WriteAsync(names[index], cancellationToken);
                position += LocalFixed + names[index].Length;

                // the extra field and the compressed data stay as they are, and the data descriptor behind them
                var body = entry.CompressedSize + extraLength;
                var dataStart = entry.LocalOffset + LocalFixed + oldNameLength;
                if ((flags & 0x0008) != 0)
                {
                    body += await DescriptorLengthAsync(source, dataStart + body, entry.Crc, cancellationToken);
                }

                source.Seek(dataStart, SeekOrigin.Begin);
                await CopyAsync(source, target, body, buffer, cancellationToken);
                position += body;
            }

            var directoryStart = position;
            for (var index = 0; index < _entries.Count; index++)
            {
                var entry = _entries[index];
                var header = (byte[])entry.Header.Clone();
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)names[index].Length);
                if (offsets[index] >= uint.MaxValue)
                {
                    throw new NotSupportedException("zip64 is not supported.");
                }

                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(42), (uint)offsets[index]);
                await target.WriteAsync(header, cancellationToken);
                await target.WriteAsync(names[index], cancellationToken);
                await target.WriteAsync(entry.Extra, cancellationToken);
                await target.WriteAsync(entry.Comment, cancellationToken);
                position += header.Length + names[index].Length + entry.Extra.Length + entry.Comment.Length;
            }

            var end = (byte[])_end.Clone();
            if (position >= uint.MaxValue)
            {
                throw new NotSupportedException("zip64 is not supported.");
            }

            BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), (uint)(position - directoryStart));
            BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)directoryStart);
            await target.WriteAsync(end, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The data descriptor behind an entry's data: 12 bytes (crc, sizes), or 16 with the signature in front.
    private static async Task<int> DescriptorLengthAsync(Stream source, long at, uint crc, CancellationToken cancellationToken)
    {
        source.Seek(at, SeekOrigin.Begin);
        var peek = new byte[8];
        await source.ReadExactlyAsync(peek, cancellationToken);
        return BinaryPrimitives.ReadUInt32LittleEndian(peek) == DescriptorSignature && BinaryPrimitives.ReadUInt32LittleEndian(peek.AsSpan(4)) == crc ? 16 : 12;
    }

    private static async Task CopyAsync(Stream source, Stream target, long count, byte[] buffer, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken);
            if (read == 0)
            {
                throw new InvalidDataException("The zip ends inside an entry.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            count -= read;
        }
    }
}
