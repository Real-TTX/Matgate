using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;

namespace Matgate.Display.Video;

// One of Cisco's binaries of OpenH264: what it is called on Cisco's server, how large and which hash it must have, and what the library
// file in the folder of the program that uses it is called.
public sealed record OpenH264Package(
    string Version,
    string Platform,
    string Url,
    long DownloadBytes,
    string DownloadSha256,
    string LibraryFileName,
    long LibraryBytes,
    string LibrarySha256);

// Cisco's own binary of OpenH264 (https://www.openh264.org/): the decoder (and encoder) in a form that a program may use without paying
// the H.264 patent royalties itself - Cisco pays them, under conditions that this class and whoever calls it keep (BINARY_LICENSE.txt):
//
//  1. The binary is downloaded to the end user's machine on its own (EnsureAsync does that) and is never part of the program's own
//     files or installer.
//  2. The end user can switch its use off and on again: a switch in the program's settings.
//  3. Where the user controls that, the program shows the notice (Notice).
//  4. The program reproduces Cisco's licence text (LicenseText) where it shows its licences.
//
// What is fetched is pinned: the version, the size and the SHA-256 of the download and of the library inside it, so a changed file on
// the way or in the folder is never loaded. Windows (x64, ARM64) and macOS (x64, ARM64) have a binary; elsewhere the distribution's
// own package is the way (Matgate's server image installs libopenh264).
public static class OpenH264Binary
{
    // "OpenH264 Video Codec provided by Cisco Systems, Inc." - condition 3.
    public const string Notice = "OpenH264 Video Codec provided by Cisco Systems, Inc.";

    public const string LicenseUrl = "https://www.openh264.org/BINARY_LICENSE.txt";

    public const string Version = "2.7.0";

    // The most a download may be: the largest of Cisco's files is a little over half a megabyte.
    private const long MostDownloadBytes = 4 * 1024 * 1024;

    private const string Server = "https://ciscobinary.openh264.org/";

    private static readonly OpenH264Package[] Packages =
    [
        new(Version, "win-x64", Server + "openh264-2.7.0-win64.dll.bz2", 456237,
            "7073fda55e904ac515f787d9728c4bcf9965ec7c91c9f84eae3f260ef9b9b37c",
            "openh264-2.7.0-win64.dll", 975352,
            "0ef5e7f3b38753b15c13afa0418d4d7805fa228e6adfd3e425bbf758cff1c288"),
        new(Version, "win-arm64", Server + "openh264-2.7.0-win-arm64.dll.bz2", 366313,
            "ec1b54b99089654cc58e0065ca6c65fc2f422f7956e2aec802c271704fa10e36",
            "openh264-2.7.0-win-arm64.dll", 795128,
            "2f8f11a40d1450fd5c7afc1c5e38b9f6ba6c95c47582845b16c0bfe154ed75a4"),
        new(Version, "osx-x64", Server + "libopenh264-2.7.0-mac-x64.dylib.bz2", 545598,
            "ad0da308841f532c14eaf6aee7c2284761862c834561ad2b7af1bfaae13b9130",
            "libopenh264-2.7.0-mac-x64.dylib", 1398128,
            "31d38bcbe9348e9b44ca38dd08fa1e2af79ffce6521276449ef05e3cd39136f4"),
        new(Version, "osx-arm64", Server + "libopenh264-2.7.0-mac-arm64.dylib.bz2", 467536,
            "c9f2338359093a3e0628e01717be373c6948994a6070a706d303f052013e2b5f",
            "libopenh264-2.7.0-mac-arm64.dylib", 1208304,
            "2e1ae3cd10c08328ca03a1f304fd2a1a2a7e5658c6d5a8582101a963f7995ef0"),
    ];

    private static readonly SemaphoreSlim Fetching = new(1, 1);

    // Cisco's text, to be shown wherever the program shows its licences (condition 4). The words are Cisco's: the BSD licence, the patent
    // licence notice and the conditions of the binary (http://www.openh264.org/BINARY_LICENSE.txt, v1.0).
    public const string LicenseText = """
        About The Cisco-Provided Binary of OpenH264 Video Codec

        Cisco provides this program under the terms of the BSD license.

        Additionally, this binary is licensed under Cisco's AVC/H.264 Patent Portfolio License from MPEG LA, at no cost to you, provided that the requirements and conditions shown below in the AVC/H.264 Patent Portfolio sections are met.

        As with all AVC/H.264 codecs, you may also obtain your own patent license from MPEG LA or from the individual patent owners, or proceed at your own risk. Your rights from Cisco under the BSD license are not affected by this choice.

        For more information on the OpenH264 binary licensing, please see the OpenH264 FAQ found at http://www.openh264.org/faq.html#binary

        A corresponding source code to this binary program is available under the same BSD terms, which can be found at http://www.openh264.org

        BSD License

        Copyright © 2014 Cisco Systems, Inc.

        All rights reserved.

        Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:

        1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.

        2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.

        THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS “AS IS” AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

        AVC/H.264 Patent Portfolio License Notice

        The binary form of this Software is distributed by Cisco under the AVC/H.264 Patent Portfolio License from MPEG LA, and is subject to the following requirements, which may or may not be applicable to your use of this software:

        THIS PRODUCT IS LICENSED UNDER THE AVC PATENT PORTFOLIO LICENSE FOR THE PERSONAL USE OF A CONSUMER OR OTHER USES IN WHICH IT DOES NOT RECEIVE REMUNERATION TO (i) ENCODE VIDEO IN COMPLIANCE WITH THE AVC STANDARD (“AVC VIDEO”) AND/OR (ii) DECODE AVC VIDEO THAT WAS ENCODED BY A CONSUMER ENGAGED IN A PERSONAL ACTIVITY AND/OR WAS OBTAINED FROM A VIDEO PROVIDER LICENSED TO PROVIDE AVC VIDEO. NO LICENSE IS GRANTED OR SHALL BE IMPLIED FOR ANY OTHER USE. ADDITIONAL INFORMATION MAY BE OBTAINED FROM MPEG LA, L.L.C. SEE HTTP://WWW.MPEGLA.COM

        Accordingly, please be advised that content providers and broadcasters using AVC/H.264 in their service may be required to obtain a separate use license from MPEG LA, referred to as “(b) sublicenses” in the SUMMARY OF AVC/H.264 LICENSE TERMS from MPEG LA found at http://www.openh264.org/mpegla

        AVC/H.264 Patent Portfolio License Conditions

        In addition, the Cisco-provided binary of this Software is licensed under Cisco's license from MPEG LA only if the following conditions are met:

        1. The Cisco-provided binary is separately downloaded to an end user's device, and not integrated into or combined with third party software prior to being downloaded to the end user's device;

        2. The end user must have the ability to control (e.g., to enable, disable, or re-enable) the use of the Cisco-provided binary;

        3. Third party software, in the location where end users can control the use of the Cisco-provided binary, must display the following text:

               “OpenH264 Video Codec provided by Cisco Systems, Inc.”

        4. Any third-party software that makes use of the Cisco-provided binary must reproduce all of the above text, as well as this last condition, in the EULA and/or in another location where licensing information is to be presented to the end user.

        v1.0
        """;

    // The binary for this machine; null where Cisco has none (Linux, other processors).
    public static OpenH264Package? ForThisSystem => For(
        OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "other",
        RuntimeInformation.ProcessArchitecture);

    public static OpenH264Package? For(string system, Architecture architecture) =>
        Packages.FirstOrDefault(package => package.Platform == system + "-" + architecture.ToString().ToLowerInvariant());

    // Where the library of this package lies in the folder.
    public static string LibraryPath(string folder, OpenH264Package package) => Path.Combine(folder, package.LibraryFileName);

    // The library in the folder, when it is there and is the very file the package pins; null otherwise. Whatever else lies in the folder is
    // never loaded.
    public static string? Installed(string folder, OpenH264Package? package = null)
    {
        package ??= ForThisSystem;
        if (package is null)
        {
            return null;
        }

        var path = LibraryPath(folder, package);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != package.LibraryBytes)
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream)) == package.LibrarySha256 ? path : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The path of the library, fetched from Cisco's server first when the folder does not have it. HttpRequestException, IOException or
    // InvalidDataException when it cannot be had (offline, a changed file, a full disk): the caller keeps the other picture format.
    public static async Task<string> EnsureAsync(string folder, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        var package = ForThisSystem
            ?? throw new PlatformNotSupportedException("Cisco has no OpenH264 binary for this system.");
        await Fetching.WaitAsync(cancellationToken);
        try
        {
            if (Installed(folder, package) is { } there)
            {
                return there;
            }

            Directory.CreateDirectory(folder);
            return await FetchAsync(folder, package, client, cancellationToken);
        }
        finally
        {
            Fetching.Release();
        }
    }

    private static async Task<string> FetchAsync(string folder, OpenH264Package package, HttpClient? client, CancellationToken cancellationToken)
    {
        var own = client is null;
        client ??= new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        try
        {
            using var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } announced && announced > MostDownloadBytes)
            {
                throw new InvalidDataException("The OpenH264 download is larger than Cisco's files are.");
            }

            var downloaded = new MemoryStream();
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    downloaded.Write(buffer, 0, read);
                    if (downloaded.Length > MostDownloadBytes)
                    {
                        throw new InvalidDataException("The OpenH264 download is larger than Cisco's files are.");
                    }
                }
            }

            return Install(folder, package, downloaded.ToArray());
        }
        finally
        {
            if (own)
            {
                client.Dispose();
            }
        }
    }

    // The downloaded bytes, checked against the package, unpacked and put in the folder; its path. InvalidDataException when the bytes are
    // not the package's.
    internal static string Install(string folder, OpenH264Package package, byte[] downloaded)
    {
        if (downloaded.Length != package.DownloadBytes || Convert.ToHexStringLower(SHA256.HashData(downloaded)) != package.DownloadSha256)
        {
            throw new InvalidDataException("The OpenH264 download is not the file Cisco published for this version.");
        }

        var temporary = Path.Combine(folder, package.LibraryFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var packed = new MemoryStream(downloaded))
            using (var unpacked = BZip2Stream.Create(packed, CompressionMode.Decompress, decompressConcatenated: false))
            using (var output = File.Create(temporary))
            {
                var copied = 0L;
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = unpacked.Read(buffer, 0, buffer.Length)) > 0)
                {
                    copied += read;
                    if (copied > package.LibraryBytes)
                    {
                        throw new InvalidDataException("The unpacked OpenH264 library is larger than Cisco's is.");
                    }

                    output.Write(buffer, 0, read);
                }
            }

            var info = new FileInfo(temporary);
            using (var check = File.OpenRead(temporary))
            {
                if (info.Length != package.LibraryBytes || Convert.ToHexStringLower(SHA256.HashData(check)) != package.LibrarySha256)
                {
                    throw new InvalidDataException("The unpacked OpenH264 library is not the file Cisco published for this version.");
                }
            }

            var path = LibraryPath(folder, package);
            File.Move(temporary, path, overwrite: true);
            RemoveOlder(folder, package);
            return path;
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary file is no harm.
            }
        }
    }

    // The libraries of earlier versions: not needed any more.
    private static void RemoveOlder(string folder, OpenH264Package package)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*openh264-*"))
        {
            if (!string.Equals(Path.GetFileName(file), package.LibraryFileName, StringComparison.Ordinal)
                && Packages.All(known => !string.Equals(Path.GetFileName(file), known.LibraryFileName, StringComparison.Ordinal)))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Still in use by a running program: it goes next time.
                }
            }
        }
    }
}
