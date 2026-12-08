using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mat.Remote.Contracts.Desk;
using Matgate.Agent;
using Matgate.Models;
using Matgate.Services;
using Matgate.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Matgate.Desk.Tests;

// QuickDesk's way to the person who is supported (docs/thixdesk-plan.md, step 6): the file name with the server's address and the invitation in it, the program
// of the release checked and kept, the Mac zip with the app folder renamed, and GET /desk/quick/{invite}/{system} on a real listener. The release is a folder on
// this machine (MATGATE_QUICKDESK_URL), the one every test of this class shares - they run one after the other.
[Collection("QuickDesk feed")]
public sealed class QuickDeskFilesTests : IAsyncLifetime
{
    // The example of the plan: {"v":1,"u":"https://desk.rltx.de","i":"K7Q2"}
    private const string PlanCode = "eyJ2IjoxLCJ1IjoiaHR0cHM6Ly9kZXNrLnJsdHguZGUiLCJpIjoiSzdRMiJ9";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matgate-quickdesk-" + Guid.NewGuid().ToString("N"));
    private readonly string _release;
    private readonly byte[] _exe = [.. "MZ"u8.ToArray(), .. RandomNumberGenerator.GetBytes(4000)];
    private readonly byte[] _zip;
    private readonly string? _feedBefore = Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_URL");
    private readonly string? _cacheBefore = Environment.GetEnvironmentVariable("MATGATE_QUICKDESK_CACHE_SECONDS");
    private WebApplication? _app;
    private HttpClient? _http;

    public QuickDeskFilesTests()
    {
        _release = Path.Combine(_folder, "release");
        Directory.CreateDirectory(_release);
        _zip = MacZip();
        File.WriteAllBytes(Path.Combine(_release, "QuickDesk.exe"), _exe);
        File.WriteAllBytes(Path.Combine(_release, "QuickDesk-macOS-arm64.zip"), _zip);
        File.WriteAllBytes(Path.Combine(_release, "QuickDesk-macOS-x64.zip"), _zip);
        WriteManifest("1.2.3");
        Environment.SetEnvironmentVariable("MATGATE_QUICKDESK_URL", _release);
        Environment.SetEnvironmentVariable("MATGATE_QUICKDESK_CACHE_SECONDS", "0");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        Environment.SetEnvironmentVariable("MATGATE_QUICKDESK_URL", _feedBefore);
        Environment.SetEnvironmentVariable("MATGATE_QUICKDESK_CACHE_SECONDS", _cacheBefore);
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private void WriteManifest(string version, string? exeHash = null)
    {
        var manifest = new JsonObject
        {
            ["version"] = version,
            ["windows"] = new JsonObject { ["file"] = "QuickDesk.exe", ["sha256"] = exeHash ?? Hash(_exe), ["size"] = _exe.Length },
            ["macos-arm64"] = new JsonObject { ["file"] = "QuickDesk-macOS-arm64.zip", ["sha256"] = Hash(_zip), ["size"] = _zip.Length },
            ["macos-x64"] = new JsonObject { ["file"] = "QuickDesk-macOS-x64.zip", ["sha256"] = Hash(_zip), ["size"] = _zip.Length },
        };
        File.WriteAllText(Path.Combine(_release, "quickdesk.json"), manifest.ToJsonString());
    }

    // The zip that `ditto -c -k --keepParent QuickDesk.app` makes: the app's folders and files with their unix modes, and the AppleDouble copies under __MACOSX.
    private static byte[] MacZip()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content, int mode)
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = mode << 16;
                entry.LastWriteTime = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
                if (!name.EndsWith('/'))
                {
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    writer.Write(content);
                }
            }

            Add("QuickDesk.app/", "", 0x41ED);
            Add("QuickDesk.app/Contents/", "", 0x41ED);
            Add("QuickDesk.app/Contents/MacOS/", "", 0x41ED);
            Add("QuickDesk.app/Contents/MacOS/QuickDesk", "#!executable", 0x81ED);
            Add("QuickDesk.app/Contents/MacOS/QuickDesk.dll", "library", 0x81A4);
            Add("QuickDesk.app/Contents/Info.plist", "<plist/>", 0x81A4);
            Add("QuickDesk.app/Contents/_CodeSignature/CodeResources", "seal", 0x81A4);
            Add("__MACOSX/QuickDesk.app/._Contents", "apple double", 0x81A4);
            Add("__MACOSX/._QuickDesk.app", "apple double", 0x81A4);
            Add("Readme.txt", "kept as it is", 0x81A4);
        }

        return output.ToArray();
    }

    private async Task<(HttpClient Http, DeskRegistry Registry, DeskSettingsStore Settings, MatgateUser Anna, AppDeviceStore Devices)> StartAsync(string? publicUrl = null)
    {
        var data = Path.Combine(_folder, "server");
        Directory.CreateDirectory(data);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = data, EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["Matgate:DataDirectory"] = data;
        if (publicUrl is not null)
        {
            builder.Configuration["MAT_PUBLIC_URL"] = publicUrl;
        }

        builder.Services.AddAuthorization();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<SecretProtector>();
        builder.Services.AddSingleton<JsonDataStore>();
        builder.Services.AddSingleton<AppDeviceStore>();
        builder.Services.AddSingleton<DeskRegistry>();
        builder.Services.AddSingleton<DeskSettingsStore>();
        builder.Services.AddSingleton<DeskQuickLimiter>();
        builder.Services.AddSingleton<DeskDownloadLimiter>();
        builder.Services.AddSingleton<AgentClientPool>();
        builder.Services.AddSingleton<QuickDeskFiles>();
        builder.Services.AddSingleton<HtmlViews>();
        builder.Services.AddSingleton<DeskService>();
        builder.Services.AddSingleton<DeskRelay>();
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapDeskEndpoints();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        var store = _app.Services.GetRequiredService<JsonDataStore>();
        var anna = new MatgateUser { UserName = "anna", DisplayName = "Anna Meier" };
        await store.UpdateUsersAsync(users => users.Add(anna));
        return (_http, _app.Services.GetRequiredService<DeskRegistry>(), _app.Services.GetRequiredService<DeskSettingsStore>(), anna, _app.Services.GetRequiredService<AppDeviceStore>());
    }

    private static string Token(AppDeviceStore devices, MatgateUser user)
    {
        const string redirect = "http://127.0.0.1:50123/callback";
        var verifier = AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = AppDeviceStore.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var now = DateTimeOffset.UtcNow;
        var code = devices.CreateCode(user.Id, "thixdesk", "TEST-PC", redirect, challenge, now);
        var pending = devices.RedeemCode(code, verifier, redirect, now)!;
        return devices.AddDevice(pending, "127.0.0.1", now).Token;
    }

    private static QuickDeskFiles Files() => new(new SingleClientFactory(), Microsoft.Extensions.Logging.Abstractions.NullLogger<QuickDeskFiles>.Instance);

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static QuickDeskFiles.Download Ok(QuickDeskFiles.Result result)
    {
        Assert.Equal(QuickDeskFiles.Problem.None, result.Problem);
        return result.Download!;
    }

    // What a download writes to the response (the Mac zip, renamed on the way).
    private static async Task<byte[]> Written(QuickDeskFiles.Download download)
    {
        using var output = new MemoryStream();
        await download.WriteAsync(output, CancellationToken.None);
        return output.ToArray();
    }

    // The renamed zip of an in-memory zip, written to a stream that cannot seek (as a response is).
    private static async Task<byte[]> Renamed(byte[] zip, string appName)
    {
        var rename = ZipFolderRename.Read(new MemoryStream(zip), appName);
        using var output = new MemoryStream();
        await rename.WriteAsync(new MemoryStream(zip), new ForwardOnly(output), CancellationToken.None);
        return output.ToArray();
    }

    // "Version made by" of every entry in the central directory: 0 says MS-DOS (unzip then ignores the unix permissions), 3 says unix.
    private static List<byte> MadeBy(byte[] zip)
    {
        var made = new List<byte>();
        for (var at = 0; at <= zip.Length - 46; at++)
        {
            if (zip[at] == 0x50 && zip[at + 1] == 0x4b && zip[at + 2] == 0x01 && zip[at + 3] == 0x02)
            {
                made.Add(zip[at + 5]);
                at += 45 + BitConverter.ToUInt16(zip, at + 28);
            }
        }

        return made;
    }

    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }

    // A zip as a streaming writer makes it (a stream that cannot seek: every entry has a data descriptor), with a big, hard-to-pack entry and a comment-less end.
    private static byte[] DescriptorZip()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(new ForwardOnly(output), ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in new[]
            {
                ("QuickDesk.app/Contents/MacOS/QuickDesk", RandomNumberGenerator.GetBytes(70_000)),
                ("QuickDesk.app/Contents/Resources/a.txt", Encoding.UTF8.GetBytes(new string('a', 5000))),
                ("QuickDesk.app/Contents/Empty", Array.Empty<byte>()),
                ("Readme.txt", Encoding.UTF8.GetBytes("kept")),
            })
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.ExternalAttributes = 0x81ED << 16;
                using var stream = entry.Open();
                stream.Write(content);
            }
        }

        return output.ToArray();
    }

    // ---- the name

    [Fact]
    public void The_name_of_the_file_is_the_one_of_the_plan()
    {
        Assert.Equal(PlanCode, QuickDeskFiles.Code(new Uri("https://desk.rltx.de"), "K7Q2"));
        Assert.Equal($"QuickDesk_{PlanCode}.exe", QuickDeskFiles.FileName(new Uri("https://desk.rltx.de"), "K7Q2", QuickDeskFiles.Windows));
        Assert.Equal($"QuickDesk_{PlanCode}.zip", QuickDeskFiles.FileName(new Uri("https://desk.rltx.de/"), "K7Q2", QuickDeskFiles.MacArm));
        Assert.Equal($"QuickDesk_{PlanCode}.zip", QuickDeskFiles.FileName(new Uri("https://desk.rltx.de"), "K7Q2", QuickDeskFiles.MacIntel));
    }

    [Fact]
    public void The_address_is_https_or_this_machine_and_the_name_is_shorter_than_200_characters()
    {
        Assert.True(QuickDeskFiles.IsAddressOk(new Uri("https://desk.example.com")));
        Assert.True(QuickDeskFiles.IsAddressOk(new Uri("http://localhost:7000")));
        Assert.True(QuickDeskFiles.IsAddressOk(new Uri("http://127.0.0.1:18300")));
        Assert.False(QuickDeskFiles.IsAddressOk(new Uri("http://desk.example.com")));
        Assert.False(QuickDeskFiles.IsAddressOk(new Uri("https://anna:pw@desk.example.com")));

        var path = new Uri("https://" + new string('a', 50) + ".example.com/" + new string('b', 60) + "/" + new string('c', 40));
        Assert.Null(QuickDeskFiles.FileName(path, "K7Q2", QuickDeskFiles.Windows));
        Assert.False(QuickDeskFiles.CanName(path, "K7Q2"));
        Assert.True(QuickDeskFiles.CanName(new Uri("https://desk.example.com"), "K7Q2"));
    }

    // ---- the program

    [Fact]
    public async Task Windows_gets_the_program_as_it_is_under_a_new_name()
    {
        var download = Ok(await Files().GetAsync(QuickDeskFiles.Windows, new Uri("https://desk.rltx.de"), "K7Q2", CancellationToken.None));

        Assert.Equal($"QuickDesk_{PlanCode}.exe", download.FileName);
        Assert.Equal(_exe, File.ReadAllBytes(download.Path));
        Assert.Equal("1.2.3", download.Version);
    }

    [Theory]
    [InlineData(QuickDeskFiles.MacArm)]
    [InlineData(QuickDeskFiles.MacIntel)]
    public async Task The_Mac_zip_has_the_app_folder_under_the_new_name_and_nothing_else_changed(string system)
    {
        var download = Ok(await Files().GetAsync(system, new Uri("https://desk.rltx.de"), "K7Q2", CancellationToken.None));

        Assert.Equal($"QuickDesk_{PlanCode}.zip", download.FileName);
        var app = $"QuickDesk_{PlanCode}.app";
        using var original = new ZipArchive(new MemoryStream(_zip), ZipArchiveMode.Read);
        var renamedBytes = await Written(download);
        using var renamed = new ZipArchive(new MemoryStream(renamedBytes), ZipArchiveMode.Read);
        Assert.Equal(original.Entries.Count, renamed.Entries.Count);
        Assert.DoesNotContain(renamed.Entries, entry => entry.FullName.StartsWith("QuickDesk.app", StringComparison.Ordinal) || entry.FullName.Contains("/QuickDesk.app", StringComparison.Ordinal) || entry.FullName.Contains("._QuickDesk.app", StringComparison.Ordinal));
        foreach (var (before, after) in original.Entries.Zip(renamed.Entries))
        {
            var expected = before.FullName
                .Replace("QuickDesk.app", app, StringComparison.Ordinal);
            Assert.Equal(expected, after.FullName);
            // the unix mode (the program must stay executable), the date, the content
            Assert.Equal(before.ExternalAttributes, after.ExternalAttributes);
            Assert.Equal(before.LastWriteTime, after.LastWriteTime);
            if (!before.FullName.EndsWith('/'))
            {
                using var a = before.Open();
                using var b = after.Open();
                using var left = new MemoryStream();
                using var right = new MemoryStream();
                a.CopyTo(left);
                b.CopyTo(right);
                Assert.Equal(left.ToArray(), right.ToArray());
            }
        }

        Assert.Equal(0x81ED, (renamed.GetEntry($"{app}/Contents/MacOS/QuickDesk")!.ExternalAttributes >>> 16) & 0xFFFF);
        Assert.NotNull(renamed.GetEntry("Readme.txt"));
    }

    [Fact]
    public async Task What_the_release_does_not_hold_or_does_not_match_is_not_handed_out()
    {
        var server = new Uri("https://desk.rltx.de");

        Assert.Equal(QuickDeskFiles.Problem.UnknownSystem, (await Files().GetAsync("linux", server, "K7Q2", CancellationToken.None)).Problem);
        Assert.Equal(QuickDeskFiles.Problem.NotHttps, (await Files().GetAsync(QuickDeskFiles.Windows, new Uri("http://desk.example.com"), "K7Q2", CancellationToken.None)).Problem);
        Assert.Equal(QuickDeskFiles.Problem.NameTooLong, (await Files().GetAsync(QuickDeskFiles.Windows, new Uri("https://" + new string('a', 60) + "." + new string('b', 60) + ".example.com/" + new string('c', 60)), "K7Q2", CancellationToken.None)).Problem);

        // The file does not match the hash of the manifest: the rolling release moved on between the two - nothing is sent.
        WriteManifest("1.2.4", exeHash: new string('A', 64));
        Assert.Equal(QuickDeskFiles.Problem.NotAvailable, (await Files().GetAsync(QuickDeskFiles.Windows, server, "K7Q2", CancellationToken.None)).Problem);

        File.Delete(Path.Combine(_release, "quickdesk.json"));
        Assert.Equal(QuickDeskFiles.Problem.NotAvailable, (await Files().GetAsync(QuickDeskFiles.Windows, server, "K7Q2", CancellationToken.None)).Problem);
    }

    // ---- the Mac zip, renamed on its bytes

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renaming_copies_the_packed_data_the_made_by_byte_and_the_permissions_as_they_are(bool withDescriptors)
    {
        var zip = withDescriptors ? DescriptorZip() : MacZip();
        var renamed = await Renamed(zip, "QuickDesk_abc.app");

        using var before = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        using var after = new ZipArchive(new MemoryStream(renamed), ZipArchiveMode.Read);
        Assert.Equal(before.Entries.Count, after.Entries.Count);
        foreach (var (a, b) in before.Entries.Zip(after.Entries))
        {
            Assert.Equal(a.FullName.Replace("QuickDesk.app", "QuickDesk_abc.app", StringComparison.Ordinal), b.FullName);
            Assert.Equal(a.ExternalAttributes, b.ExternalAttributes);
            Assert.Equal(a.Crc32, b.Crc32);
            Assert.Equal(a.CompressedLength, b.CompressedLength);
            Assert.Equal(a.Length, b.Length);
            using var left = a.Open();
            using var right = b.Open();
            using var leftBytes = new MemoryStream();
            using var rightBytes = new MemoryStream();
            left.CopyTo(leftBytes);
            right.CopyTo(rightBytes);
            Assert.Equal(leftBytes.ToArray(), rightBytes.ToArray());
        }

        // Not packed again: the size changes by the longer name (twice per renamed entry, local header and central directory), nothing else.
        var renamedEntries = before.Entries.Count(entry => entry.FullName.Contains("QuickDesk.app", StringComparison.Ordinal));
        Assert.Equal(zip.Length + (2 * renamedEntries * ("QuickDesk_abc.app".Length - "QuickDesk.app".Length)), renamed.Length);

        // "Made by" says what it said (a zip written on Windows says MS-DOS here, and the unix permissions in the attributes stay what they were).
        Assert.Equal(MadeBy(zip), MadeBy(renamed));
    }

    [Fact]
    public async Task What_unzip_extracts_keeps_the_program_executable()
    {
        // The test of the real thing, where an unzip exists (Linux, macOS): a zip written on any system, renamed, unpacked by the tool the customer's Mac uses (Archive Utility
        // reads the same fields).
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/unzip"))
        {
            return;
        }

        var renamed = await Renamed(DescriptorZip(), "QuickDesk_abc.app");
        var folder = Path.Combine(_folder, "unzipped");
        Directory.CreateDirectory(folder);
        var zipPath = Path.Combine(_folder, "renamed.zip");
        await File.WriteAllBytesAsync(zipPath, renamed);
        using (var unzip = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/unzip", ["-q", zipPath, "-d", folder]) { RedirectStandardError = true }))
        {
            await unzip!.WaitForExitAsync();
            Assert.Equal(0, unzip.ExitCode);
        }

        var program = Path.Combine(folder, "QuickDesk_abc.app", "Contents", "MacOS", "QuickDesk");
        Assert.True(File.Exists(program));
        Assert.True(File.GetUnixFileMode(program).HasFlag(UnixFileMode.UserExecute));
        Assert.False(Directory.Exists(Path.Combine(folder, "QuickDesk.app")));
    }

    [Fact]
    public void A_zip_that_cannot_be_renamed_in_is_refused_before_anything_is_sent()
    {
        Assert.Throws<InvalidDataException>(() => ZipFolderRename.Read(new MemoryStream("this is no zip at all"u8.ToArray()), "x.app"));
        Assert.Throws<InvalidDataException>(() => ZipFolderRename.Read(new MemoryStream([]), "x.app"));
    }

    // ---- GET /desk/quick/{invite}/{system}

    [Fact]
    public async Task The_download_of_an_invitation_is_open_to_the_person_who_has_the_code_and_carries_this_servers_address()
    {
        var (http, registry, _, anna, _) = await StartAsync();
        var code = registry.CreateInvite(anna.Id, "Frau Müller").Code;

        var response = await http.GetAsync($"/desk/quick/{code}/windows");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var name = response.Content.Headers.ContentDisposition!.FileName!.Trim('"');
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition.DispositionType);
        Assert.Equal(_exe, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(QuickDeskFiles.FileName(http.BaseAddress!, code, QuickDeskFiles.Windows), name);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        // What QuickDesk reads from the name: this server's address and the invitation.
        var encoded = name["QuickDesk_".Length..^".exe".Length].Replace('-', '+').Replace('_', '/');
        var json = JsonNode.Parse(Convert.FromBase64String(encoded.PadRight(encoded.Length + ((4 - (encoded.Length % 4)) % 4), '=')))!;
        Assert.Equal((1, http.BaseAddress!.GetLeftPart(UriPartial.Authority), code), (json["v"]!.GetValue<int>(), json["u"]!.GetValue<string>(), json["i"]!.GetValue<string>()));

        // The code as it is typed (lower case) and the Mac.
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/desk/quick/{code.ToLowerInvariant()}/macos")).StatusCode);
        var mac = await http.GetAsync($"/desk/quick/{code}/macos-x64");
        Assert.EndsWith(".zip", mac.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
    }

    [Fact]
    public async Task The_public_address_of_the_server_is_the_one_in_the_name()
    {
        var (http, registry, _, anna, _) = await StartAsync("https://desk.rltx.de");
        var code = registry.CreateInvite(anna.Id, null).Code;

        var response = await http.GetAsync($"/desk/quick/{code}/windows");

        Assert.Equal(QuickDeskFiles.FileName(new Uri("https://desk.rltx.de"), code, QuickDeskFiles.Windows), response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
    }

    [Fact]
    public async Task An_unknown_invitation_an_unknown_system_QuickDesk_off_and_a_missing_release_are_told_apart()
    {
        var (http, registry, settings, anna, _) = await StartAsync();
        var code = registry.CreateInvite(anna.Id, null).Code;

        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/desk/quick/ZZZZ/windows")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/desk/quick/{code}/linux")).StatusCode);

        File.Delete(Path.Combine(_release, "quickdesk.json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync($"/desk/quick/{code}/windows")).StatusCode);
        WriteManifest("1.2.3");

        settings.Save(DeskApi.QuickOff, null);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/desk/quick/{code}/windows")).StatusCode);
    }

    [Fact]
    public async Task An_invitation_names_the_downloads_for_every_system_and_one_that_would_not_fit_in_a_name_is_refused()
    {
        var (http, _, _, anna, devices) = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, DeskApi.InvitesPath) { Content = JsonContent.Create(new InviteRequest("Frau Müller"), options: DeskApi.Json) };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token(devices, anna));

        var invite = (await (await http.SendAsync(request)).Content.ReadFromJsonAsync<InviteResponse>(DeskApi.Json))!;

        Assert.Equal(["windows", "macos", "macos-x64"], invite.Downloads.Keys.ToArray());
        Assert.Equal($"/desk/quick/{invite.Code}/macos-x64", invite.Downloads["macos-x64"]);

        // A public address that cannot be a file name's: no invitation (and nothing is kept).
        await _app!.StopAsync();
        var (longHttp, longRegistry, _, longAnna, longDevices) = await StartAsync("https://" + new string('a', 60) + "." + new string('b', 60) + ".example.com/" + new string('c', 60));
        var tooLong = new HttpRequestMessage(HttpMethod.Post, DeskApi.InvitesPath) { Content = JsonContent.Create(new InviteRequest("x"), options: DeskApi.Json) };
        tooLong.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token(longDevices, longAnna));
        var refused = await longHttp.SendAsync(tooLong);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("address_too_long", (await refused.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        Assert.Empty(longRegistry.InvitesOf(longAnna.Id));
    }

    [Fact]
    public async Task Trying_codes_is_slowed_for_an_address_and_a_good_code_is_turned_away_the_same_way()
    {
        var (http, registry, _, anna, _) = await StartAsync();
        var code = registry.CreateInvite(anna.Id, null).Code;

        for (var count = 0; count < DeskDownloadLimiter.PerMinute; count++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/desk/quick/ZZ{count:00}/windows")).StatusCode);
        }

        // Past the limit nothing tells a live invitation from a dead one any more: both get the same answer.
        var wrong = await http.GetAsync("/desk/quick/ZZZZ/windows");
        var good = await http.GetAsync($"/desk/quick/{code}/windows");
        Assert.Equal(HttpStatusCode.TooManyRequests, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, good.StatusCode);
        Assert.Equal("60", good.Headers.RetryAfter?.ToString());
    }

    [Fact]
    public async Task An_invitation_for_an_address_that_is_not_https_says_so()
    {
        var (http, registry, _, anna, devices) = await StartAsync("http://192.168.1.20:7000");
        var request = new HttpRequestMessage(HttpMethod.Post, DeskApi.InvitesPath) { Content = JsonContent.Create(new InviteRequest("x"), options: DeskApi.Json) };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token(devices, anna));

        var refused = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("address_not_https", (await refused.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        Assert.Empty(registry.InvitesOf(anna.Id));
    }
}
