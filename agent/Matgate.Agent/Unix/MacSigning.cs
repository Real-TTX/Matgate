using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Matgate.Agent;

// macOS binds the permissions a person gives a program (Screen & System Audio Recording, Accessibility) to
// the program's signature. A signature without an identity - what the build gives every Mac program - names
// the file's own hash: each new version is a stranger, and somebody at the Mac would have to allow it again
// after every update. Signed with a certificate, the permission names the certificate instead, and every
// version signed with it keeps it.
//
// That needs no Apple account: the agent makes a certificate of its own on each Mac, the first time it is
// installed there, and keeps it in a keychain of its own in the settings folder (root only - the keychain's
// password beside it is no use without the keychain). The key never leaves the Mac. The setup and every
// update sign the new program with it before it takes the old one's place. Should signing fail, or the signed
// program not start, the program stays as it came - then the permissions are asked for again, as before.
internal static class MacSigning
{
    public const string Identifier = "com.matgate.agent";

    private const string Security = "/usr/bin/security";
    private const string Codesign = "/usr/bin/codesign";

    private static string Folder => Path.Combine(UnixInstaller.DataFolder, "signing");

    private static string Keychain => Path.Combine(Folder, "matgate-agent.keychain-db");

    private static string SecretFile => Path.Combine(Folder, "keychain.secret");

    private static string IdentityFile => Path.Combine(Folder, "identity");

    // Signs the program at this path - a copy that is not in place yet - with this Mac's certificate. False: it
    // keeps the signature it had.
    public static bool Sign(string program, Action<string> log)
    {
        if (!OperatingSystem.IsMacOS() || !UnixInstaller.IsRoot)
        {
            return false;
        }

        var signing = program + ".signing";
        try
        {
            var (identity, secret) = Identity(log);
            // codesign looks for the key in the keychains of the search list (root's own list, nobody else's).
            AddToSearchList();
            Tool(Security, "unlock-keychain", "-p", secret, Keychain);
            File.Copy(program, signing, overwrite: true);
            File.SetUnixFileMode(signing, File.GetUnixFileMode(program));
            var signed = Tool(Codesign, "--force", "--sign", identity, "--keychain", Keychain, "--identifier", Identifier, "--timestamp=none", signing);
            if (signed.Code != 0)
            {
                log("Not signed with this Mac's own certificate (codesign: " + FirstLine(signed) + ") - macOS asks for its permissions again after this version.");
                return false;
            }

            var started = Tool(signing, "--version");
            if (started.Code != 0 || !Version.TryParse(started.Output.Trim(), out _))
            {
                log("Signed with this Mac's own certificate, the program did not start (" + FirstLine(started) + ") - it stays as it came.");
                return false;
            }

            File.Move(signing, program, overwrite: true);
            log("Signed with this Mac's own certificate: what macOS allowed the agent stays allowed for new versions.");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            log("Not signed with this Mac's own certificate: " + exception.Message);
            return false;
        }
        finally
        {
            try
            {
                File.Delete(signing);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // The keychain goes with the settings (uninstalled without keeping them): out of root's search list, off the disk.
    public static void Forget()
    {
        try
        {
            if (OperatingSystem.IsMacOS() && File.Exists(Keychain))
            {
                Tool(Security, "delete-keychain", Keychain);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // The folder goes all the same.
        }
    }

    // This Mac's certificate - made on the first call, in the keychain from then on.
    private static (string Identity, string Secret) Identity(Action<string> log)
    {
        if (File.Exists(Keychain) && File.Exists(SecretFile) && File.Exists(IdentityFile))
        {
            return (File.ReadAllText(IdentityFile).Trim(), File.ReadAllText(SecretFile).Trim());
        }

        // Whatever is left of an earlier attempt goes: a keychain without its password is of no use.
        Directory.CreateDirectory(Folder);
        File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.Exists(Keychain))
        {
            Tool(Security, "delete-keychain", Keychain);
        }

        foreach (var file in Directory.GetFiles(Folder))
        {
            File.Delete(file);
        }

        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Matgate Agent (this Mac)", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3", "Code Signing")], true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
        var bundle = Path.Combine(Folder, "identity.p12");
        try
        {
            // The old way of protecting the bundle: what "security import" reads on every macOS.
            File.WriteAllBytes(bundle, certificate.ExportPkcs12(Pkcs12ExportPbeParameters.Pkcs12TripleDesSha1, secret));
            File.SetUnixFileMode(bundle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Require(Tool(Security, "create-keychain", "-p", secret, Keychain), "create-keychain");
            // Never locks by itself; every signing unlocks it first anyway (after a restart it is locked).
            Tool(Security, "set-keychain-settings", Keychain);
            Tool(Security, "unlock-keychain", "-p", secret, Keychain);
            Require(Tool(Security, "import", bundle, "-k", Keychain, "-P", secret, "-f", "pkcs12", "-T", Codesign), "import");
            // codesign may use the key without asking anybody - there is nobody at a service to ask.
            Tool(Security, "set-key-partition-list", "-S", "apple-tool:,apple:,codesign:", "-s", "-k", secret, Keychain);
        }
        finally
        {
            File.Delete(bundle);
        }

        // codesign takes the certificate's SHA-1 as the name of the identity.
        var identity = certificate.GetCertHashString();
        File.WriteAllText(SecretFile, secret);
        File.SetUnixFileMode(SecretFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(IdentityFile, identity);
        log("Made this Mac's own certificate for the agent's signature.");
        return (identity, secret);
    }

    private static void AddToSearchList()
    {
        var listed = Tool(Security, "list-keychains", "-d", "user");
        if (listed.Code != 0)
        {
            return;
        }

        var keychains = listed.Output.Split('\n').Select(line => line.Trim().Trim('"')).Where(line => line.Length > 0).ToList();
        if (keychains.Contains(Keychain, StringComparer.Ordinal))
        {
            return;
        }

        keychains.Add(Keychain);
        Tool(Security, ["list-keychains", "-d", "user", "-s", .. keychains]);
    }

    private static void Require((int Code, string Output, string Errors) result, string step)
    {
        if (result.Code != 0)
        {
            throw new InvalidOperationException("security " + step + ": " + FirstLine(result));
        }
    }

    private static string FirstLine((int Code, string Output, string Errors) result)
    {
        var said = (result.Errors.Trim().Length > 0 ? result.Errors : result.Output).Trim();
        return "exit " + result.Code + (said.Length > 0 ? ", " + said.Split('\n')[0].Trim() : "");
    }

    // A tool, with nobody to answer its questions: a question ends it (no input), a tool that waits ends after 30 s.
    // What it was called with is not logged - the keychain's password is among it.
    private static (int Code, string Output, string Errors) Tool(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException(Path.GetFileName(program) + " did not start.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            return (-1, "", Path.GetFileName(program) + " gave no answer");
        }

        return (process.ExitCode, output.Result, errors.Result);
    }
}
