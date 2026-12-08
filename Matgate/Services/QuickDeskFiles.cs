using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Matgate.Services;

// The QuickDesk program and the way it gets to the person who is to be supported (docs/thixdesk-plan.md, step 6).
//
// There is ONE signed QuickDesk per system; the server does not build or sign anything. It hands the file out renamed - the address of this server and the code of the
// invitation are in the file's name (QuickDesk_<code>.exe; for the Mac a zip with QuickDesk_<code>.app inside), and QuickDesk reads them from there. Renaming
// breaks neither an Authenticode signature (SmartScreen's reputation hangs on the hash, which stays the same for every customer) nor the signature of a .app.
//
// Where the program comes from is the rolling release "quickdesk-latest" of ThixDesk, as the agent comes from "agent-latest": a manifest (quickdesk.json: version and, per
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

    // The folder name inside the Mac zip as ThixDesk's CI makes it.
    private const string AppName = "QuickDesk.app";

    private static readonly TimeSpan ManifestLifetime = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_CACHE_SECONDS"), out var seconds) ? seconds : 1800);

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (JsonObject? Manifest, DateTimeOffset CheckedAt)? _manifest;

    // The release's feed - GitHub's rolling release unless configured (an address, or a folder on this machine).
    public static string Feed => Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_URL") is { Length: > 0 } url
        ? url
        : "https://github.com/Real-TTX/ThixDesk/releases/download/quickdesk-latest/";

    private static string CacheFolder => Path.Combine(Environment.GetEnvironmentVariable("MATGATE_DATA_DIR") is { Length: > 0 } data ? data : Path.GetTempPath(), "quickdesk");

    // What a download is: its name and what is in it.
    public sealed record Download(string FileName, string ContentType, byte[] Bytes, string Version);

    public enum Problem
    {
        None,
        UnknownSystem,
        NameTooLong,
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

    // The program for a system, renamed for this server and invitation.
    public async Task<Result> GetAsync(string system, Uri server, string invite, CancellationToken cancellationToken)
    {
        if (!Systems.Contains(system))
        {
            return new Result(null, Problem.UnknownSystem);
        }

        if (!IsAddressOk(server) || FileName(server, invite, system) is not { } fileName)
        {
            return new Result(null, Problem.NameTooLong);
        }

        var package = await PackageAsync(system, cancellationToken);
        if (package is null)
        {
            return new Result(null, Problem.NotAvailable);
        }

        if (system == Windows)
        {
            return new Result(new Download(fileName, "application/vnd.microsoft.portable-executable", package.Value.Bytes, package.Value.Version), Problem.None);
        }

        var appName = fileName[..^".zip".Length] + ".app";
        return new Result(new Download(fileName, "application/zip", RenameApp(package.Value.Bytes, appName), package.Value.Version), Problem.None);
    }

    // The Mac zip with the app folder under another name: every entry of QuickDesk.app/ (and of the AppleDouble copy under __MACOSX/) moves, nothing else changes - not the
    // content, not the unix permissions (the program must stay executable), not the dates, not a link. The signature of the app does not depend on the folder's name.
    public static byte[] RenameApp(byte[] zip, string appName)
    {
        using var source = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                var copy = target.CreateEntry(Renamed(entry.FullName, appName), CompressionLevel.Optimal);
                copy.LastWriteTime = entry.LastWriteTime;
                copy.ExternalAttributes = entry.ExternalAttributes;
                if (entry.FullName.EndsWith('/'))
                {
                    continue;
                }

                using var from = entry.Open();
                using var to = copy.Open();
                from.CopyTo(to);
            }
        }

        return output.ToArray();
    }

    private static string Renamed(string entry, string appName)
    {
        var rest = entry;
        var head = "";
        if (rest.StartsWith("__MACOSX/", StringComparison.Ordinal))
        {
            head = "__MACOSX/";
            rest = rest["__MACOSX/".Length..];
        }

        // "QuickDesk.app/..." and the AppleDouble "._QuickDesk.app"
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
    // does not match its manifest).
    private async Task<(byte[] Bytes, string Version)?> PackageAsync(string system, CancellationToken cancellationToken)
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
            if (File.Exists(path))
            {
                var cached = await File.ReadAllBytesAsync(path, cancellationToken);
                if (Convert.ToHexString(SHA256.HashData(cached)) == sha256)
                {
                    return (cached, version);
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

            await File.WriteAllBytesAsync(path, bytes, cancellationToken);
            // One kept per system.
            foreach (var old in Directory.GetFiles(CacheFolder, $"quickdesk-{system}-*").Where(candidate => candidate != path))
            {
                File.Delete(old);
            }

            return (bytes, version);
        }
        finally
        {
            _gate.Release();
        }
    }
}
