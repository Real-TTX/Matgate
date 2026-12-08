using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Mat.Remote.Contracts.Desk;

// The key of a PC for a desk server (docs/thixdesk-plan.md, step 10): what lets the server give a PC the same Desk-ID every time - QuickDesk, ThixDesk "Diesen PC freigeben" and the
// installed agent compute the same key (they all use this code), and nothing is written to the disk for it.
//
//   pcKey = base64url( HMAC-SHA256( key = machine id, message = "matdesk-pc-v1|" + origin of the server ) )      43 characters, no padding
//
// The machine id is the system's own (Windows: HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid, macOS: IOPlatformUUID from ioreg, Linux: /etc/machine-id). The key depends on
// the server's origin as well, so two servers cannot tell that it is the same PC, and nobody who sees the key can compute another server's. The server keeps only the SHA-256 of
// the key (PcKey.Hash). Without a machine id there is no key (null) and the host asks for a random, short-lived id as before.
//
// Two environment variables are for scripts and tests that run several hosts on one PC (every one of them would have the same key, and a second one is turned away with 409 id_in_use):
// MATDESK_MACHINE_ID takes the place of the system's machine id, MATDESK_NO_PCKEY=1 switches the key off (a random id as before).
//
// Limits (docs/thixdesk-plan.md): whoever knows the machine id of a PC can compute its key and take its id while the PC is offline (the password and the question at the PC protect
// the session all the same); images and clones of a system share the machine id (and so the id) until it is made anew.
public static partial class PcKey
{
    public const string Context = "matdesk-pc-v1|";

    // base64url of 32 bytes.
    public const int Length = 43;

    private static readonly Lazy<string?> Machine = new(ReadMachineId);

    // The key of this PC for this server; null when the PC has no machine id.
    public static string? Compute(Uri server) => Environment.GetEnvironmentVariable(NoKeyVariable) == "1" ? null : Compute(Machine.Value, server);

    public const string MachineIdVariable = "MATDESK_MACHINE_ID";

    public const string NoKeyVariable = "MATDESK_NO_PCKEY";

    // The key for a machine id that is given (the tests, and the code above).
    public static string? Compute(string? machineId, Uri server)
    {
        if (string.IsNullOrWhiteSpace(machineId))
        {
            return null;
        }

        var key = Encoding.UTF8.GetBytes(machineId.Trim());
        var message = Encoding.UTF8.GetBytes(Context + Origin(server));
        return Base64Url(HMACSHA256.HashData(key, message));
    }

    // The server as the key sees it: scheme, host (lower case, punycode for international names) and a port that is not the default - no path, no user, no trailing slash. "https://Desk.Example.COM:443/x" and "https://desk.example.com" are the same.
    public static string Origin(Uri server)
    {
        var host = server.IdnHost.ToLowerInvariant();
        if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('['))
        {
            host = "[" + host + "]";
        }

        return server.Scheme.ToLowerInvariant() + "://" + host + (server.IsDefaultPort ? "" : ":" + server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // Whether this is a key (43 characters of the base64url alphabet).
    public static bool IsValid(string? key) => key is { Length: Length } && KeyPattern().IsMatch(key);

    // What the server keeps of a key: SHA-256, lower case hex (64 characters), over the UTF-8 bytes of the key as it was sent.
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    // The same for a Desk-ID: the list of ids that are not given again for a year keeps only these.
    public static string HashId(string deskId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("matdesk-id-v1|" + deskId)));

    // The machine id of this PC, or null. Read once.
    public static string? MachineId => Machine.Value;

    // Read once; an environment variable that is set wins over the system.
    private static string? ReadMachineId() => Usable(Environment.GetEnvironmentVariable(MachineIdVariable)) ?? ReadSystemMachineId();

    private static string? ReadSystemMachineId()
    {
        try
        {
            string? id = null;
            if (OperatingSystem.IsWindows())
            {
                id = ReadWindows();
            }
            else if (OperatingSystem.IsMacOS())
            {
                id = ReadMac();
            }
            else if (OperatingSystem.IsLinux())
            {
                id = ReadLinux();
            }

            return Usable(id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return null;
        }
    }

    // An id that is not one: empty, too short, or all zeros (some images ship that).
    private static string? Usable(string? id)
    {
        var text = id?.Trim();
        return text is { Length: >= 8 } && text.Any(character => character is not ('0' or '-')) ? text : null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadWindows()
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string;
    }

    private static string? ReadMac()
    {
        using var process = Process.Start(new ProcessStartInfo("/usr/sbin/ioreg", ["-rd1", "-c", "IOPlatformExpertDevice"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (process is null)
        {
            return null;
        }

        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            process.Kill();
            return null;
        }

        return MacPattern().Match(output.GetAwaiter().GetResult()) is { Success: true } match ? match.Groups[1].Value : null;
    }

    private static string? ReadLinux()
    {
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("\"IOPlatformUUID\"\\s*=\\s*\"([0-9A-Fa-f-]{36})\"")]
    private static partial Regex MacPattern();
}
