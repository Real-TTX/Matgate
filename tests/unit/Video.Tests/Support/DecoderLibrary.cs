using System.Runtime.InteropServices;

namespace Matgate.Display.Video.Tests;

// An OpenH264 library the decoder tests can load, or none (the tests are skipped then): the file in MATGATE_OPENH264_DECODER, Cisco's binary
// where there is one for this system (fetched once into the temp folder; offline it is simply not there), or the distribution's package.
internal static class DecoderLibrary
{
    private static readonly Lazy<string?> Found = new(Find);

    public static string? Path => Found.Value;

    public static string Why => "no OpenH264 library: set MATGATE_OPENH264_DECODER, or be online (Windows, macOS) or install libopenh264 (Linux).";

    private static string? Find()
    {
        if (Environment.GetEnvironmentVariable("MATGATE_OPENH264_DECODER") is { Length: > 0 } given)
        {
            return given;
        }

        if (OpenH264Binary.ForThisSystem is not null)
        {
            try
            {
                var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "matgate-openh264-tests");
                return OpenH264Binary.EnsureAsync(folder).GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
            {
                return null;
            }
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (var name in new[] { "libopenh264.so.7", "libopenh264.so.8", "libopenh264.so" })
            {
                if (NativeLibrary.TryLoad(name, out var handle))
                {
                    NativeLibrary.Free(handle);
                    return name;
                }
            }
        }

        return null;
    }
}
