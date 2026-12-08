using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// The files a viewer sends to a desk host, during a session the person said yes to: into the Downloads folder of this machine and nowhere else.
// The viewer cannot choose a folder - only names, and a name is cut down to a plain file name (no path, no drive, no "..", no characters a file
// system refuses, no names Windows reserves) and never replaces a file that is there ("Report (2).pdf"). A transfer is all or nothing: the bytes
// go to hidden "*.matgate-part" files and are renamed only when everything is there with the size that was announced; whatever stops (the viewer
// leaves, the person switches files off, a wrong size, a full disk) leaves nothing behind. On Windows a saved file is marked as coming from the
// internet (like a browser's download), so SmartScreen asks before a program among them is started.
//
// Used by DeskGate, which asks the policy and tells the person (DeskNotice) and the viewer (DeskSessionOps.FileDone / FileFailed).
public sealed class DeskFiles
{
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxFiles = 100;
    public const int MaxChunkBytes = AgentWire.MaxMessageBytes - 64 * 1024;

    // Several transfers at once are no use for one viewer; this is what a misbehaving one may hold open.
    private const int MaxTransfers = 4;
    private const int MaxNameLength = 120;
    private const string PartSuffix = ".matgate-part";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, Transfer> _transfers = [];
    private readonly Func<string> _folder;

    // `folder` is asked for every transfer (a person's Downloads folder can move).
    public DeskFiles(Func<string>? folder = null)
    {
        _folder = folder ?? DownloadsFolder;
    }

    // Whether a transfer with this id is running (the gate routes chunks by it).
    public bool Owns(string id)
    {
        lock (_gate)
        {
            return _transfers.ContainsKey(id);
        }
    }

    public sealed record Saved(string Name, string Path, long Size);

    // Starts a transfer from the begin event. Throws DeskFileException with one of DeskFileRefusals when it cannot.
    public void Begin(string id, string session, JsonArray? files)
    {
        if (id.Length is 0 or > 64 || files is null || files.Count == 0)
        {
            throw new DeskFileException(DeskFileRefusals.Invalid, "Nothing to receive.");
        }

        if (files.Count > MaxFiles)
        {
            throw new DeskFileException(DeskFileRefusals.TooMany, $"More than {MaxFiles} files at once.");
        }

        var items = new List<Item>();
        foreach (var node in files)
        {
            var name = node is JsonObject entry && entry["name"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            var size = node is JsonObject sized ? WholeNumber(sized["size"]) : -1;
            if (name is null || size < 0)
            {
                throw new DeskFileException(DeskFileRefusals.Invalid, "A file without a name or a size.");
            }

            if (size > MaxFileBytes)
            {
                throw new DeskFileException(DeskFileRefusals.TooLarge, $"“{SafeName(name)}” is larger than {MaxFileBytes / (1024 * 1024 * 1024)} GB.");
            }

            items.Add(new Item(SafeName(name), size));
        }

        var folder = _folder();
        Directory.CreateDirectory(folder);
        lock (_gate)
        {
            if (_transfers.ContainsKey(id) || _transfers.Count >= MaxTransfers)
            {
                throw new DeskFileException(DeskFileRefusals.Invalid, "Too many transfers at once.");
            }

            _transfers[id] = new Transfer(id, session, folder, items);
        }

        TidyOldParts(folder);
    }

    public (string Name, long Size, int Count) Describe(string id)
    {
        lock (_gate)
        {
            if (!_transfers.TryGetValue(id, out var transfer))
            {
                return ("", 0, 0);
            }

            return (transfer.Items[0].Name, transfer.Items.Sum(item => item.Size), transfer.Items.Count);
        }
    }

    // One piece of one file. Out of order, too much or an unknown file ends the transfer (throws DeskFileException; the transfer is gone then).
    public void Chunk(string id, int index, long offset, ReadOnlySpan<byte> bytes)
    {
        Transfer transfer;
        lock (_gate)
        {
            transfer = _transfers.GetValueOrDefault(id) ?? throw new DeskFileException(DeskFileRefusals.Invalid, "This transfer is not open.");
        }

        try
        {
            // Cleanup (the session ends, files are switched off) runs on another thread: a part is never created after it.
            lock (transfer)
            {
                if (transfer.Discarded)
                {
                    throw new DeskFileException(DeskFileRefusals.Invalid, "This transfer is not open.");
                }

                if (index < 0 || index >= transfer.Items.Count || bytes.Length > MaxChunkBytes)
                {
                    throw new DeskFileException(DeskFileRefusals.Invalid, "A piece of no file.");
                }

                var item = transfer.Items[index];
                if (offset != item.Written || item.Written + bytes.Length > item.Size)
                {
                    throw new DeskFileException(DeskFileRefusals.Invalid, $"“{item.Name}” does not arrive as announced.");
                }

                item.Stream ??= Create(transfer, item);
                item.Stream.Write(bytes);
                item.Written += bytes.Length;
            }
        }
        catch (Exception exception) when (exception is DeskFileException or IOException or UnauthorizedAccessException)
        {
            Discard(id);
            throw exception as DeskFileException ?? new DeskFileException(DeskFileRefusals.Failed, exception.Message);
        }
    }

    // All pieces are in: the files get their names. Returns what was saved.
    public IReadOnlyList<Saved> End(string id)
    {
        Transfer transfer;
        lock (_gate)
        {
            transfer = _transfers.GetValueOrDefault(id) ?? throw new DeskFileException(DeskFileRefusals.Invalid, "This transfer is not open.");
            _transfers.Remove(id);
        }

        var saved = new List<Saved>();
        try
        {
            lock (transfer)
            {
                if (transfer.Discarded)
                {
                    throw new DeskFileException(DeskFileRefusals.Invalid, "This transfer is not open.");
                }

                foreach (var item in transfer.Items)
                {
                    if (item.Written != item.Size)
                    {
                        throw new DeskFileException(DeskFileRefusals.Invalid, $"“{item.Name}” is not complete.");
                    }

                    // A file of no bytes never got a chunk.
                    item.Stream ??= Create(transfer, item);
                    item.Stream.Dispose();
                    item.Stream = null;
                }

                foreach (var item in transfer.Items)
                {
                    var path = Place(item.PartPath!, transfer.Folder, item.Name);
                    item.PartPath = null;
                    MarkFromInternet(path);
                    saved.Add(new Saved(Path.GetFileName(path), path, item.Size));
                }
            }
        }
        catch (Exception exception) when (exception is DeskFileException or IOException or UnauthorizedAccessException)
        {
            foreach (var item in saved)
            {
                TryDelete(item.Path);
            }

            Cleanup(transfer);
            throw exception as DeskFileException ?? new DeskFileException(DeskFileRefusals.Failed, exception.Message);
        }

        return saved;
    }

    // Ends one transfer without a trace.
    public void Discard(string id)
    {
        Transfer? transfer;
        lock (_gate)
        {
            _transfers.Remove(id, out transfer);
        }

        if (transfer is not null)
        {
            Cleanup(transfer);
        }
    }

    // The session is over, or files were switched off: nothing is kept.
    public IReadOnlyList<string> DiscardAll()
    {
        List<Transfer> all;
        lock (_gate)
        {
            all = [.. _transfers.Values];
            _transfers.Clear();
        }

        foreach (var transfer in all)
        {
            Cleanup(transfer);
        }

        return [.. all.Select(transfer => transfer.Id)];
    }

    // A JSON number as a whole number (a viewer's JavaScript may send 5 or 5.0), or -1.
    internal static long WholeNumber(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return -1;
        }

        if (value.TryGetValue<long>(out var whole))
        {
            return whole;
        }

        if (value.TryGetValue<int>(out var small))
        {
            return small;
        }

        return value.TryGetValue<double>(out var number) && double.IsFinite(number) && number >= 0 && number < long.MaxValue ? (long)number : -1;
    }

    // What a viewer calls a file, as a plain name for this machine.
    public static string SafeName(string name)
    {
        // Everything up to the last separator is a path the viewer made up. Characters no file system takes are replaced, and the ones that turn a
        // name around on the screen (U+202E) or are not to be seen are dropped.
        name = name.Replace('/', '\\');
        name = name[(name.LastIndexOf('\\') + 1)..];
        name = new string([.. name.Select(character => "<>:\"|?*".Contains(character) || Path.GetInvalidFileNameChars().Contains(character) ? '_' : character).Where(character => !char.IsControl(character) && character is not ('‮' or '‭' or '‪' or '‫' or '‬' or '⁦' or '⁧' or '⁨' or '⁩'))])
            .Trim().TrimEnd('.', ' ');
        if (name.Length > MaxNameLength)
        {
            var extension = Path.GetExtension(name);
            name = extension.Length is > 0 and < 20 ? name[..(MaxNameLength - extension.Length)] + extension : name[..MaxNameLength];
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        if (name.Length == 0 || ReservedNames.Contains(stem) || name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase))
        {
            name = "_" + name;
        }

        return name == "_" ? "Datei" : name;
    }

    // The Downloads folder of the person using this machine.
    public static string DownloadsFolder()
    {
        // MATGATE_AGENT_SCREEN_TEST=1 (the tests): nobody's real Downloads folder gets files from a test.
        if (Screen.ScreenPlugin.TestMode)
        {
            return Path.Combine(Path.GetTempPath(), "Matgate Agent", "Downloads (Test)");
        }

        if (OperatingSystem.IsWindows())
        {
            // FOLDERID_Downloads - the folder can be moved by the person, so not "%USERPROFILE%\Downloads".
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var path) == 0 && path != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStringUni(path) ?? Fallback();
                }
                finally
                {
                    Marshal.FreeCoTaskMem(path);
                }
            }
        }

        return Fallback();

        static string Fallback() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    private sealed class Item(string name, long size)
    {
        public string Name { get; } = name;

        public long Size { get; } = size;

        public long Written { get; set; }

        public FileStream? Stream { get; set; }

        public string? PartPath { get; set; }
    }

    private sealed class Transfer(string id, string session, string folder, List<Item> items)
    {
        public string Id { get; } = id;

        public string Session { get; } = session;

        public string Folder { get; } = folder;

        public List<Item> Items { get; } = items;

        // Set under the transfer's lock by Cleanup: nothing is created for a transfer that was thrown away.
        public bool Discarded { get; set; }
    }

    private static FileStream Create(Transfer transfer, Item item)
    {
        item.PartPath = Path.Combine(transfer.Folder, "." + Guid.NewGuid().ToString("N") + PartSuffix);
        var stream = new FileStream(item.PartPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.SetAttributes(item.PartPath, FileAttributes.Hidden);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return stream;
    }

    // The finished part gets its name; one that is already there is never replaced.
    private static string Place(string part, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var number = 1; number < 10_000; number++)
        {
            var path = Path.Combine(folder, number == 1 ? name : $"{stem} ({number}){extension}");
            try
            {
                File.Move(part, path, overwrite: false);
                if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Hidden);
                }

                return path;
            }
            catch (IOException) when (File.Exists(path))
            {
            }
        }

        throw new DeskFileException(DeskFileRefusals.Failed, $"No free name for “{name}”.");
    }

    // The mark a browser leaves on a download (zone 3: the internet).
    private static void MarkFromInternet(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A file system without streams (FAT, a network share): no mark, the file is still saved.
        }
    }

    private static void Cleanup(Transfer transfer)
    {
        lock (transfer)
        {
            transfer.Discarded = true;
            foreach (var item in transfer.Items)
            {
                try
                {
                    item.Stream?.Dispose();
                }
                catch (IOException)
                {
                }

                item.Stream = null;
                if (item.PartPath is not null)
                {
                    TryDelete(item.PartPath);
                    item.PartPath = null;
                }
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // A part that a crash left behind is not kept for ever.
    private static void TidyOldParts(string folder)
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(folder, "*" + PartSuffix).Where(file => File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1)))
            {
                TryDelete(old);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}

// A transfer that cannot go on; Reason is one of DeskFileRefusals, the message is for the log and the viewer.
public sealed class DeskFileException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}
