using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Mat.Desk.Server;

// The QuickDesk program and the way it gets to the person who is to be supported (docs/thixdesk-plan.md, step 6).
//
// There is ONE signed QuickDesk per system; the server does not build or sign anything. It hands the file out renamed - the address of this server and the code of the
// invitation are in the file's name (QuickDesk_<code>.exe; for the Mac a zip with QuickDesk_<code>.app inside), and QuickDesk reads them from there. Renaming
// breaks neither an Authenticode signature (SmartScreen's reputation hangs on the hash, which stays the same for every customer) nor the signature of a .app.
//
// Where the program comes from is the rolling release "quickdesk-latest" of THIS (public) repository, as the agent comes from "agent-latest" (ThixDesk's CI puts it there; the ThixDesk repository is private): a manifest (quickdesk.json: version and, per
// system, file, sha256 and size) and the files. The files are checked against the manifest, kept in the data folder (quickdesk/) and handed out from there.
// MATGATE_QUICKDESK_URL names another feed - an address or a folder on this machine (the release's files in it).
public sealed class QuickDeskFiles(IHttpClientFactory http, ILogger<QuickDeskFiles> logger)
{
    public const string Windows = "windows";
    public const string MacArm = "macos";
    public const string MacIntel = "macos-x64";

    // The ways the download address may name a system.
    public static readonly IReadOnlyList<string> Systems = [Windows, MacArm, MacIntel];

    public const string Prefix = "QuickDesk_";

    // A file name is shorter than this: file systems, mail programs and browsers cut long ones.
    public const int MaxNameLength = 200;

    private const string ManifestName = "quickdesk.json";

    private static readonly TimeSpan ManifestLifetime = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_CACHE_SECONDS"), out var seconds) ? seconds : 1800);

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _verified = new(StringComparer.Ordinal);
    private (JsonObject? Manifest, DateTimeOffset CheckedAt)? _manifest;

    // The release's feed - GitHub's rolling release unless configured (an address, or a folder on this machine).
    public static string Feed => Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_URL") is { Length: > 0 } url
        ? url
        : "https://github.com/Real-TTX/Matgate/releases/download/quickdesk-latest/";

    private static string CacheFolder => Path.Combine(Environment.GetEnvironmentVariable("MATGATE_DATA_DIR") is { Length: > 0 } data ? data : Path.GetTempPath(), "quickdesk");

    // What a download is: its name and the file it comes from (in the data folder). A Windows file goes out as it is; for the Mac the zip is written with the app folder
    // renamed (Rename), straight to the response - nothing is held in memory.
    public sealed record Download(string FileName, string ContentType, string Path, string Version, ZipFolderRename? Rename)
    {
        public async Task WriteAsync(Stream target, CancellationToken cancellationToken)
        {
            await using var source = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            if (Rename is null)
            {
                await source.CopyToAsync(target, cancellationToken);
            }
            else
            {
                await Rename.WriteAsync(source, target, cancellationToken);
            }
        }
    }

    public enum Problem
    {
        None,
        UnknownSystem,
        NameTooLong,
        NotHttps,
        NotAvailable,
    }

    public sealed record Result(Download? Download, Problem Problem);

    public static bool IsAddressOk(Uri? server) =>
        server is { IsAbsoluteUri: true, UserInfo.Length: 0 }
        && (server.Scheme == Uri.UriSchemeHttps
            || (server.Scheme == Uri.UriSchemeHttp && (server.IsLoopback || server.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))));

    // The code in the name of the file: base64url of {"v":1,"u":"<address>","i":"<invitation>"} - the same as ThixDesk.Core's QuickDeskName reads.
    public static string Code(Uri server, string invite)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = Compact.Encoder }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("u", server.GetLeftPart(UriPartial.Path).TrimEnd('/'));
            writer.WriteString("i", invite);
            writer.WriteEndObject();
        }

        return Convert.ToBase64String(stream.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    // The name of the file for a system: QuickDesk_<code>.exe (Windows) or QuickDesk_<code>.zip (macOS); null when it would be too long.
    public static string? FileName(Uri server, string invite, string system)
    {
        var name = Prefix + Code(server, invite) + (system == Windows ? ".exe" : ".zip");
        return name.Length < MaxNameLength ? name : null;
    }

    // Whether an invitation for this server could be given a file name at all (a long address is refused when the invitation is made, not when it is loaded).
    public static bool CanName(Uri server, string invite) => FileName(server, invite, Windows) is not null;

    // Why a server's address cannot go into a QuickDesk file (None: it can): not https (and not this machine), or too long for a file name.
    public static Problem AddressProblem(Uri server, string invite) =>
        !IsAddressOk(server) ? Problem.NotHttps : CanName(server, invite) ? Problem.None : Problem.NameTooLong;

    // The program for a system, renamed for this server and invitation.
    public async Task<Result> GetAsync(string system, Uri server, string invite, CancellationToken cancellationToken)
    {
        if (!Systems.Contains(system))
        {
            return new Result(null, Problem.UnknownSystem);
        }

        if (AddressProblem(server, invite) is var problem and not Problem.None)
        {
            return new Result(null, problem);
        }

        var fileName = FileName(server, invite, system)!;
        var package = await PackageAsync(system, cancellationToken);
        if (package is null)
        {
            return new Result(null, Problem.NotAvailable);
        }

        if (system == Windows)
        {
            return new Result(new Download(fileName, "application/vnd.microsoft.portable-executable", package.Value.Path, package.Value.Version, null), Problem.None);
        }

        // The zip is read now (its central directory), so that one this class cannot rename in is refused before the first byte goes out.
        try
        {
            await using var file = File.OpenRead(package.Value.Path);
            var rename = ZipFolderRename.Read(file, fileName[..^".zip".Length] + ".app");
            return new Result(new Download(fileName, "application/zip", package.Value.Path, package.Value.Version, rename), Problem.None);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or IOException)
        {
            logger.LogWarning("The QuickDesk file for {System} is not a zip that can be renamed in: {Message}", system, exception.Message);
            return new Result(null, Problem.NotAvailable);
        }
    }

    // ---- where the program comes from

    private async Task<byte[]?> ReadAsync(string name, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var feed = Feed;
        if (!feed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !feed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var path = Path.Combine(feed, Path.GetFileName(name));
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
        }

        using var client = http.CreateClient();
        client.Timeout = timeout;
        return await client.GetByteArrayAsync(feed.TrimEnd('/') + "/" + Uri.EscapeDataString(name), cancellationToken);
    }

    private async Task<JsonObject?> ManifestAsync(CancellationToken cancellationToken)
    {
        if (_manifest is { Manifest: not null } known && DateTimeOffset.UtcNow - known.CheckedAt < ManifestLifetime)
        {
            return known.Manifest;
        }

        JsonObject? manifest = _manifest?.Manifest;
        try
        {
            if (await ReadAsync(ManifestName, TimeSpan.FromSeconds(10), cancellationToken) is { } bytes)
            {
                manifest = JsonNode.Parse(bytes) as JsonObject;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            logger.LogInformation("The QuickDesk release is not readable: {Message}", exception.Message);
        }

        _manifest = (manifest, DateTimeOffset.UtcNow);
        return manifest;
    }

    // The file of the release for a system, checked against the manifest and kept in the data folder; null when there is none (the release has no such system, cannot be read, or
    // does not match its manifest). The hash is taken once: when the file is written, and again the first time a file found in the folder is used after a start - not
    // for every download (which would read the whole file each time).
    private async Task<(string Path, string Version)?> PackageAsync(string system, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var manifest = await ManifestAsync(cancellationToken);
            var entry = manifest?[system == MacArm ? "macos-arm64" : system] as JsonObject;
            var file = entry?["file"]?.GetValue<string>();
            var sha256 = (entry?["sha256"]?.GetValue<string>() ?? "").ToUpperInvariant();
            var size = entry?["size"]?.GetValue<long>() ?? 0;
            var version = manifest?["version"]?.GetValue<string>() ?? "";
            if (file is not { Length: > 0 } || sha256.Length != 64 || size <= 0 || version.Length == 0)
            {
                return null;
            }

            Directory.CreateDirectory(CacheFolder);
            var path = Path.Combine(CacheFolder, $"quickdesk-{system}-{new string(version.Where(char.IsAsciiLetterOrDigit).ToArray())}.bin");
            if (File.Exists(path) && new FileInfo(path).Length == size)
            {
                if (_verified.Contains(path))
                {
                    return (path, version);
                }

                await using var kept = File.OpenRead(path);
                if (Convert.ToHexString(await SHA256.HashDataAsync(kept, cancellationToken)) == sha256)
                {
                    _verified.Add(path);
                    return (path, version);
                }
            }

            byte[]? bytes;
            try
            {
                bytes = await ReadAsync(file, TimeSpan.FromMinutes(5), cancellationToken);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
            {
                logger.LogInformation("QuickDesk for {System} cannot be fetched: {Message}", system, exception.Message);
                return null;
            }

            if (bytes is null || bytes.Length != size || Convert.ToHexString(SHA256.HashData(bytes)) != sha256)
            {
                // The rolling release may have moved on between manifest and download: read the manifest again next time.
                logger.LogWarning("The QuickDesk file {File} does not match its release (size or SHA-256) - not handed out.", file);
                _manifest = null;
                return null;
            }

            try
            {
                // Written beside and moved into place, so a half-written file is never taken for the real one.
                var partial = path + ".partial";
                await File.WriteAllBytesAsync(partial, bytes, cancellationToken);
                File.Move(partial, path, overwrite: true);
                _verified.Add(path);

                // One kept per system (one that is just being sent stays until the next time).
                foreach (var old in Directory.GetFiles(CacheFolder, $"quickdesk-{system}-*").Where(candidate => candidate != path))
                {
                    try
                    {
                        File.Delete(old);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            catch (IOException exception)
            {
                logger.LogWarning("QuickDesk for {System} cannot be kept in the data folder: {Message}", system, exception.Message);
                return null;
            }

            return (path, version);
        }
        finally
        {
            _gate.Release();
        }
    }
}
