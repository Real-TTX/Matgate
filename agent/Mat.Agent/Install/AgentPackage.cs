using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Matgate.Agent.Install;

// What an app tells a person when the agent cannot be set up: in words, as the person reads it. The message is the person's to see.
public class AgentSetupException(string message) : Exception(message);

// The question for administrator rights was declined (UAC: "Nein", the macOS password window closed): nothing was installed. QuickDesk tells the supporter "cancelled".
public sealed class AgentElevationDeclinedException(string message) : AgentSetupException(message);

// The Matgate agent program as it was loaded and checked: where it is, which version, for which system, and its sha256. The file is HELD open (nobody else may write, rename or delete it)
// from the check - made through this very handle - until this object is disposed: so it cannot be swapped between the check and the start with administrator rights. On macOS such a
// lock is only advisory; there the elevated shell command checks Sha256 again on a copy only root can write (ElevatedAgent).
public sealed class AgentProgram(string path, string version, string platform, string sha256, FileStream? hold) : IDisposable
{
    public string Path { get; } = path;

    public string Version { get; } = version;

    public string Platform { get; } = platform;

    // The checksum of the manifest the file was checked against (upper case hex).
    public string Sha256 { get; } = sha256;

    public void Dispose() => hold?.Dispose();
}

// The Matgate agent (the program an app installs as a service: ThixDesk "Unbeaufsichtigter Zugriff", QuickDesk "Dauerhafter Zugriff"): loaded from the rolling release agent-latest of the
// public Real-TTX/Matgate repository - the same place Matgate loads its updates from -, checked against the sha256 and the size of its manifest, kept in a folder of the app's. Only a version that
// knows what the app needs is taken (minimumVersion). MATGATE_AGENT_FEED (or the older THIXDESK_AGENT_FEED) points to another place (an address). This is the one way for both apps (step 11).
public static class AgentPackage
{
    // The first agent that sets itself up as a device for a desk server (setup --desk, uninstall --desk) / that also takes a permit of a QuickDesk session (setup --desk --permit-file, desk.uninstall).
    public const string MinimumVersion = "0.18.0";

    public const string PermitMinimumVersion = "0.20.0";

    public const string FeedVariable = "MATGATE_AGENT_FEED";

    public const string LegacyFeedVariable = "THIXDESK_AGENT_FEED";

    private const long MaxBytes = 400L * 1024 * 1024;

    // Tests answer for the release.
    public static Func<HttpMessageHandler>? HandlerForTests { get; set; }

    public static string Feed => (Environment.GetEnvironmentVariable(FeedVariable) is { Length: > 0 } feed
        ? feed
        : Environment.GetEnvironmentVariable(LegacyFeedVariable) is { Length: > 0 } legacy
            ? legacy
            : "https://github.com/Real-TTX/Matgate/releases/download/agent-latest/").TrimEnd('/', '\\') + "/";

    // win-x64, osx-arm64 or osx-x64: the build of this computer; null for a system the agent is not offered for here.
    public static string? Platform =>
        OperatingSystem.IsWindows() ? (RuntimeInformation.OSArchitecture == Architecture.X64 ? "win-x64" : null)
        : OperatingSystem.IsMacOS() ? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64")
        : null;

    public static string ManifestName(string platform) => platform == "win-x64" ? "matgate-agent.json" : $"matgate-agent-{platform}.json";

    public static string ProgramName(string platform) => platform == "win-x64" ? "matgate-agent.exe" : $"matgate-agent-{platform}";

    // True when version (0.18.0.57) is at least minimum.
    public static bool IsNewEnough(string? version, string minimum = MinimumVersion) =>
        Version.TryParse(version, out var found) && found >= Version.Parse(minimum);

    // Loads (once) and checks the agent of this system and returns the file, held open: the caller disposes the result when the program has been started. folder: where the app keeps it (a folder
    // per version below it); userAgent: what the app calls itself towards the release.
    public static async Task<AgentProgram> EnsureAsync(string folder, string minimumVersion, string userAgent, Action<string>? log, CancellationToken cancellationToken)
    {
        var platform = Platform ?? throw new AgentSetupException("Für dieses System gibt es keinen Matgate-Agent (Windows x64, macOS).");
        var feed = Feed;
        using var http = HandlerForTests is { } handler ? new HttpClient(handler(), disposeHandler: true) : new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(5);
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        try
        {
            var manifest = await ReadManifestAsync(http, feed, platform, cancellationToken);
            if (!IsNewEnough(manifest.Version, minimumVersion))
            {
                throw new AgentSetupException($"Der Matgate-Agent in der Veröffentlichung ist die Version {manifest.Version}; hier braucht es mindestens {minimumVersion}. Bitte später noch einmal versuchen.");
            }

            var versionFolder = Path.Combine(folder, "agent", manifest.Version);
            var path = Path.Combine(versionFolder, ProgramName(platform));
            if (File.Exists(path) && HoldIfMatches(path, manifest) is { } held)
            {
                return new AgentProgram(path, manifest.Version, platform, manifest.Sha256, held);
            }

            Directory.CreateDirectory(versionFolder);
            var partial = path + ".part";
            using (var response = await Open(http, feed + ProgramName(platform), cancellationToken))
            {
                if (response.Content.Headers.ContentLength is { } length && length != manifest.Size)
                {
                    throw new AgentSetupException("Der Matgate-Agent in der Veröffentlichung wird gerade ausgetauscht – bitte gleich noch einmal versuchen.");
                }

                await using var target = File.Create(partial);
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await source.CopyToAsync(target, cancellationToken);
            }

            File.Move(partial, path, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            // Held first, then checked through the same handle: what was checked is what stays.
            var loaded = HoldIfMatches(path, manifest);
            if (loaded is null)
            {
                File.Delete(path);
                throw new AgentSetupException("Der geladene Matgate-Agent passt nicht zu seiner Prüfsumme (die Veröffentlichung wird vielleicht gerade ausgetauscht) – bitte gleich noch einmal versuchen.");
            }

            log?.Invoke($"Matgate agent {manifest.Version} ({platform}) loaded from {feed}.");
            return new AgentProgram(path, manifest.Version, platform, manifest.Sha256, loaded);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke($"Matgate agent from {feed}: {exception.GetType().Name}: {exception.Message}");
            throw new AgentSetupException("Der Matgate-Agent konnte nicht geladen werden (die Veröffentlichung ist nicht erreichbar oder die Datei nicht schreibbar).");
        }
    }

    private sealed record Manifest(string Version, string Sha256, long Size);

    private static async Task<Manifest> ReadManifestAsync(HttpClient http, string feed, string platform, CancellationToken cancellationToken)
    {
        using var response = await Open(http, feed + ManifestName(platform), cancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        var version = json?["version"]?.GetValue<string>() ?? "";
        var sha256 = (json?["sha256"]?.GetValue<string>() ?? "").ToUpperInvariant();
        var size = json?["size"]?.GetValue<long>() ?? 0;
        if (!Version.TryParse(version, out _) || sha256.Length != 64 || size <= 0 || size > MaxBytes)
        {
            throw new AgentSetupException("Die Veröffentlichung des Matgate-Agents ist nicht lesbar (kein gültiges Manifest).");
        }

        return new Manifest(version, sha256, size);
    }

    private static async Task<HttpResponseMessage> Open(HttpClient http, string address, CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            throw new AgentSetupException("Ein Ordner als Quelle des Agents wird nicht unterstützt (MATGATE_AGENT_FEED braucht eine Adresse).");
        }

        var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        return response;
    }

    // Opens the file so that nobody else can write to it, rename it or delete it (read sharing only, no delete sharing), checks size and sha256 through that handle and gives the handle
    // back to be kept; null when the file is not the one of the manifest (or cannot be held: somebody else has it open for writing).
    private static FileStream? HoldIfMatches(string path, Manifest manifest)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length == manifest.Size && Convert.ToHexString(SHA256.HashData(stream)) == manifest.Sha256)
            {
                stream.Position = 0;
                return stream;
            }
        }
        catch (IOException)
        {
            // held by somebody for writing: not trusted
        }

        stream?.Dispose();
        return null;
    }
}
