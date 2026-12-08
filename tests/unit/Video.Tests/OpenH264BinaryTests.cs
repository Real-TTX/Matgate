using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;

namespace Matgate.Display.Video.Tests;

// What of Cisco's binary can be checked without a network: which file belongs to which system, that only the pinned bytes are ever taken,
// and that the notice Cisco's conditions ask for is there.
public sealed class OpenH264BinaryTests
{
    [Theory]
    [InlineData("win", Architecture.X64, "openh264-2.7.0-win64.dll")]
    [InlineData("win", Architecture.Arm64, "openh264-2.7.0-win-arm64.dll")]
    [InlineData("osx", Architecture.X64, "libopenh264-2.7.0-mac-x64.dylib")]
    [InlineData("osx", Architecture.Arm64, "libopenh264-2.7.0-mac-arm64.dylib")]
    public void Windows_and_macOS_have_a_binary_from_Ciscos_server(string system, Architecture architecture, string library)
    {
        var package = OpenH264Binary.For(system, architecture);
        Assert.NotNull(package);
        Assert.Equal(library, package.LibraryFileName);
        Assert.StartsWith("https://ciscobinary.openh264.org/", package.Url);
        Assert.EndsWith(".bz2", package.Url);
        Assert.Equal(OpenH264Binary.Version, package.Version);
        Assert.Matches("^[0-9a-f]{64}$", package.DownloadSha256);
        Assert.Matches("^[0-9a-f]{64}$", package.LibrarySha256);
        Assert.InRange(package.DownloadBytes, 100_000, 3_000_000);
        Assert.InRange(package.LibraryBytes, 500_000, 3_000_000);
    }

    [Theory]
    [InlineData("other", Architecture.X64)]
    [InlineData("win", Architecture.X86)]
    [InlineData("win", Architecture.Arm)]
    public void Other_systems_have_none(string system, Architecture architecture) =>
        Assert.Null(OpenH264Binary.For(system, architecture));

    [Fact]
    public void The_notice_is_Ciscos_words_and_the_licence_has_the_conditions()
    {
        Assert.Equal("OpenH264 Video Codec provided by Cisco Systems, Inc.", OpenH264Binary.Notice);
        Assert.Contains(OpenH264Binary.Notice, OpenH264Binary.LicenseText);
        Assert.Contains("separately downloaded to an end user", OpenH264Binary.LicenseText);
        Assert.Contains("must have the ability to control", OpenH264Binary.LicenseText);
        Assert.Contains("reproduce all of the above text", OpenH264Binary.LicenseText);
    }

    // 20000 bytes of the test's own (the bytes i * i % 251), packed with bzip2: a package whose "library" they are, so the unpacking and the checks
    // run without Cisco's file.
    private const string FakeDownload = "QlpoOTFBWSZTWY+UMrYAACf//+6m56yNomwU/jjvbwa1e74IhUp8JCOOA18m6TsoYmogUASeAAAAAAcAAAAAAAAAAAAAAAAAAAAAOAAAAAAAAAAAAAAAAAAAAAHAAAAAAAAAAAAAAAAAAAAADgAAAAAAAAAAAAAAAAAAAAAUqqk0A0ep6hpo0Yj1GgzUNBpiaepo9J6IPU0wE9Gpk8p5IeU9Mpk/UZomU3VUb3x6o3YTr1RywnmVR5ITwBN/VHaCcqqPRqjzQmsE4gTsBOhVH8BOZVHBqjECZwTKqjVCZFUduqOqE2wnGCbATkBMeqN6EwhPqqjUCdAJhCc+qNUJ2QnKqjfBMmqOIEwBOuE2AnXqjvBM6qNYJ7lUc6qN8E2gmaE6QTICYKoxgmvVHHCZYTLCdOqPWCfoE3YTPCcwJ2wnOCbgTuBOqE3gTOqj6wmjVGWE7ATECa4TXqjYqjdBM+qOEEzwnnhO4E5ITUqjqBMITeVRqVRmBNqqMQJthOLVGVVHWCaQT1AnRqjMCalUe8E2wmLVGOE7FUd0Jvwm5VHpBORVHaCd6qOYEyQmcEwBMsJ1qo0AmEJ/QT8wncCeAJ9gT/gnCCYKo+MJhCfuEw1R1gns1RpBMoJpVRwQmnVGuExgnUCf6E41Ud0JsVRjhNCqM0Js1RlBMyqNEJshOAE2gmSE74T1aowVR84TuhOkEwVRvwm3VHDCbYTgBP5qjohNYJzao74Tl1RnBOyEzAmcE0QnPqjTqjJCagTkhNoJwKo3AmME8FUcUJphMoJqhOOE74T5Ko2ao2QmGqOGE2gm7qjshP2qjxVR5QToBNIJ/YT8QmCqPlCbYTzqo1wnxBNAJ06o3KoxAnzBPDVGWE0aoyAmqE5oTUqjaCYtUdMJ+oTXCY9UbNUYoTHCeEJmhOiE/8XckU4UJCPlDK2A";

    private static (OpenH264Package Package, byte[] Download, byte[] Library) FakePackage()
    {
        var library = new byte[20_000];
        for (var index = 0; index < library.Length; index++)
        {
            library[index] = (byte)(index * index % 251);
        }

        var download = Convert.FromBase64String(FakeDownload);
        var package = new OpenH264Package(
            "9.9.9", "test", "https://ciscobinary.openh264.org/x.bz2", download.Length, Convert.ToHexStringLower(SHA256.HashData(download)),
            "fake-openh264.dll", library.Length, Convert.ToHexStringLower(SHA256.HashData(library)));
        return (package, download, library);
    }

    [Fact]
    public void The_pinned_download_is_unpacked_into_the_folder_and_found_again()
    {
        var (package, download, library) = FakePackage();
        var folder = Directory.CreateTempSubdirectory("matgate-cisco-");
        try
        {
            Assert.Null(OpenH264Binary.Installed(folder.FullName, package));
            var path = OpenH264Binary.Install(folder.FullName, package, download);
            Assert.Equal(Path.Combine(folder.FullName, "fake-openh264.dll"), path);
            Assert.Equal(library, File.ReadAllBytes(path));
            Assert.Equal(path, OpenH264Binary.Installed(folder.FullName, package));
            Assert.Equal([path], Directory.GetFiles(folder.FullName));

            // A file in the folder that is not the pinned one is never taken.
            File.WriteAllBytes(path, library.Select(value => (byte)(value ^ 1)).ToArray());
            Assert.Null(OpenH264Binary.Installed(folder.FullName, package));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_download_that_is_not_the_pinned_one_is_refused_and_leaves_nothing_behind()
    {
        var (package, download, _) = FakePackage();
        var folder = Directory.CreateTempSubdirectory("matgate-cisco-");
        try
        {
            var changed = (byte[])download.Clone();
            changed[changed.Length / 2] ^= 1;
            Assert.Throws<InvalidDataException>(() => OpenH264Binary.Install(folder.FullName, package, changed));
            Assert.Throws<InvalidDataException>(() => OpenH264Binary.Install(folder.FullName, package, download[..^1]));

            // Right download, but the file inside is not the one the package says.
            var wrongInside = package with { LibrarySha256 = new string('0', 64) };
            Assert.Throws<InvalidDataException>(() => OpenH264Binary.Install(folder.FullName, wrongInside, download));
            Assert.Empty(Directory.GetFiles(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_library_of_an_older_version_is_removed_when_the_new_one_comes()
    {
        var (package, download, _) = FakePackage();
        var folder = Directory.CreateTempSubdirectory("matgate-cisco-");
        try
        {
            var older = Path.Combine(folder.FullName, "fake-openh264-old.dll");
            var other = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(older, "old");
            File.WriteAllText(other, "mine");
            OpenH264Binary.Install(folder.FullName, package, download);
            Assert.False(File.Exists(older));
            Assert.True(File.Exists(other));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
