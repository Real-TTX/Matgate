using System.Runtime.InteropServices;

namespace Matgate.Display.Video;

// What came of one call to OpenH264Decoder.Decode.
public enum H264Result
{
    // The picture is in the BgrxPicture it was given.
    Picture,

    // The data was taken, but no picture is complete yet (parameter sets alone, say).
    NeedMoreData,

    // The data could not be decoded (it does not start at a key frame, a reference is missing, the stream is broken): the
    // caller asks the sender for a key frame and shows the old picture until it comes.
    Failed,
}

// The matrix of the colours in the stream: how the encoder turned red, green and blue into luma and chroma. What a stream's header says
// is not read out of the library, so the caller says (Matgate's agent encodes with BT.709, its own display engine with BT.601). Both are
// "limited range" (luma 16..235).
public enum YuvMatrix
{
    Bt709,
    Bt601,
}

// A picture as the screen wants it: four bytes a pixel (blue, green, red, unused), rows without gaps, top row first.
public sealed class BgrxPicture
{
    public byte[] Pixels { get; internal set; } = [];

    public int Width { get; internal set; }

    public int Height { get; internal set; }

    internal void Size(int width, int height)
    {
        if (Pixels.Length != width * height * 4)
        {
            Pixels = new byte[width * height * 4];
        }

        Width = width;
        Height = height;
    }
}

public sealed class OpenH264Exception(string message) : Exception(message);

// Cisco's OpenH264 as a decoder: H.264 (Annex B) in, the picture out as BGRX. The library is not part of this assembly and is not a
// system library either: whoever uses it says where the file is (OpenH264Binary fetches Cisco's own binary for Windows and macOS), and
// it is loaded at run time - so a program works without it, and a machine without it keeps the other picture format.
//
// Its API is a C++ interface (ISVCDecoder): three plain functions are exported by name, everything else is a virtual method called
// through the function pointers in the object's vtable, which no compiler checks. The slots are the order of the declarations in
// codec_api.h (the destructor comes after them), the structures are the ones of codec_app_def.h and codec_def.h. Because a new version of
// the library could change one of them, a library is only accepted after it has decoded a stream made here (H264PcmStream) into exactly the
// size and the samples that were put in.
//
// One decoder is for one stream and one thread at a time.
public sealed unsafe class OpenH264Decoder : IDisposable
{
    // ISVCDecoder's virtual methods in the order of their declaration.
    private const int SlotInitialize = 0;
    private const int SlotUninitialize = 1;
    private const int SlotDecodeFrame = 2;
    private const int SlotDecodeFrameNoDelay = 3;
    private const int SlotDecodeFrame2 = 4;
    private const int SlotFlushFrame = 5;
    private const int SlotDecodeParser = 6;
    private const int SlotDecodeFrameEx = 7;
    private const int SlotSetOption = 8;
    private const int SlotGetOption = 9;

    // DECODER_OPTION_TRACE_LEVEL; WELS_LOG_QUIET is 0 - the library writes its messages to stderr unless it is told not to.
    private const int OptionTraceLevel = 9;
    private const int LogQuiet = 0;

    private const int VideoBitstreamAvc = 0;
    private const int FormatI420 = 23;

    // The version of the library that the layout above is known for; any 2.x has it (the decoder's structures did not change in the
    // 2.x line), and the self-check decides in the end.
    private const uint SupportedMajorVersion = 2;

    private const int WidthOfCheck = 32;
    private const int HeightOfCheck = 16;

    private const int InputPadding = 16;

    private readonly nint _library;
    private readonly void* _decoder;
    private readonly delegate* unmanaged[Cdecl]<void*, void> _destroy;
    private byte[] _input = new byte[64 * 1024];
    private bool _disposed;

    private OpenH264Decoder(nint library, void* decoder, delegate* unmanaged[Cdecl]<void*, void> destroy, string version)
    {
        _library = library;
        _decoder = decoder;
        _destroy = destroy;
        Version = version;
    }

    // "2.7.0", as the library names itself.
    public string Version { get; }

    // The decoder of the library in this file. OpenH264Exception when the file is not a library that can be used - missing, not
    // OpenH264, another version, or one whose structures are not the ones known here.
    public static OpenH264Decoder Open(string libraryPath)
    {
        if (!TryOpen(libraryPath, out var decoder, out var problem))
        {
            throw new OpenH264Exception(problem!);
        }

        return decoder!;
    }

    public static bool TryOpen(string libraryPath, out OpenH264Decoder? decoder, out string? problem)
    {
        decoder = null;
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            problem = $"OpenH264's layout has not been verified for {RuntimeInformation.ProcessArchitecture}.";
            return false;
        }

        nint library = 0;
        try
        {
            if (!NativeLibrary.TryLoad(libraryPath, out library))
            {
                problem = $"The library {Path.GetFileName(libraryPath)} could not be loaded.";
                return false;
            }

            if (!NativeLibrary.TryGetExport(library, "WelsGetCodecVersionEx", out var getVersion)
                || !NativeLibrary.TryGetExport(library, "WelsCreateDecoder", out var create)
                || !NativeLibrary.TryGetExport(library, "WelsDestroyDecoder", out var destroy))
            {
                NativeLibrary.Free(library);
                problem = $"{Path.GetFileName(libraryPath)} is not an OpenH264 library: it lacks the decoder's functions.";
                return false;
            }

            CodecVersion found = default;
            ((delegate* unmanaged[Cdecl]<CodecVersion*, void>)getVersion)(&found);
            var version = $"{found.Major}.{found.Minor}.{found.Revision}";
            if (found.Major != SupportedMajorVersion)
            {
                NativeLibrary.Free(library);
                problem = $"OpenH264 {version} is not a version whose decoder is known (2.x).";
                return false;
            }

            void* handle = null;
            var made = ((delegate* unmanaged[Cdecl]<void**, int>)create)(&handle);
            if (made != 0 || handle == null)
            {
                NativeLibrary.Free(library);
                problem = $"OpenH264 could not create a decoder (error {made}).";
                return false;
            }

            var candidate = new OpenH264Decoder(library, handle, (delegate* unmanaged[Cdecl]<void*, void>)destroy, version);
            if (!candidate.Initialize(out problem) || !candidate.SelfCheck(out problem) || !candidate.Reset(out problem))
            {
                candidate.Dispose();
                return false;
            }

            decoder = candidate;
            problem = null;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (library != 0)
            {
                try
                {
                    NativeLibrary.Free(library);
                }
                catch (Exception freeing) when (freeing is not OutOfMemoryException)
                {
                    // The library stays loaded; nothing else to do about it.
                }
            }

            problem = "OpenH264 could not be used: " + exception.Message;
            return false;
        }
    }

    // Decodes one access unit - the parameter sets and the picture of a key frame, or the slices of a later picture - given as Annex B
    // (start codes in front of the NAL units), and converts the picture that comes out to `picture`.
    public H264Result Decode(ReadOnlySpan<byte> stream, BgrxPicture picture, YuvMatrix matrix = YuvMatrix.Bt709)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (stream.Length == 0)
        {
            return H264Result.NeedMoreData;
        }

        if (_input.Length < stream.Length + InputPadding)
        {
            _input = new byte[Math.Max(_input.Length * 2, stream.Length + InputPadding)];
        }

        stream.CopyTo(_input);
        _input.AsSpan(stream.Length, InputPadding).Clear();

        var info = new BufferInfo();
        var planes = stackalloc byte*[3];
        int state;
        fixed (byte* source = _input)
        {
            state = ((delegate* unmanaged[Cdecl]<void*, byte*, int, byte**, BufferInfo*, int>)Method(SlotDecodeFrameNoDelay))(
                _decoder, source, stream.Length, planes, &info);
        }

        if (info.BufferStatus != 1)
        {
            // Bit 0 is "a picture is pending", which is no fault.
            return (state & ~(int)DecodingState.FramePending) == 0 ? H264Result.NeedMoreData : H264Result.Failed;
        }

        var (width, height) = (info.Width, info.Height);
        if (width < 2 || height < 2 || width > 16384 || height > 16384 || info.Format != FormatI420
            || info.StrideLuma < width || info.StrideChroma < width / 2 || info.PlaneY == null || info.PlaneU == null || info.PlaneV == null)
        {
            return H264Result.Failed;
        }

        picture.Size(width, height);
        I420Convert.ToBgrx(info.PlaneY, info.StrideLuma, info.PlaneU, info.PlaneV, info.StrideChroma, width, height, picture.Pixels, matrix);
        return H264Result.Picture;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            ((delegate* unmanaged[Cdecl]<void*, int>)Method(SlotUninitialize))(_decoder);
        }
        finally
        {
            _destroy(_decoder);
            NativeLibrary.Free(_library);
        }
    }

    // A new stream: whatever the decoder kept of the last one (parameter sets, the reference picture) is gone, and the next picture it takes
    // has to be a key frame.
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Reset(out var problem))
        {
            throw new OpenH264Exception(problem!);
        }
    }

    private bool Reset(out string? problem)
    {
        ((delegate* unmanaged[Cdecl]<void*, int>)Method(SlotUninitialize))(_decoder);
        return Initialize(out problem);
    }

    private bool Initialize(out string? problem)
    {
        var quiet = LogQuiet;
        ((delegate* unmanaged[Cdecl]<void*, int, void*, int>)Method(SlotSetOption))(_decoder, OptionTraceLevel, &quiet);

        // Zeroed room, a little more than the structure: a library that reads more than this file knows finds zeros.
        var room = stackalloc byte[sizeof(DecodingParameters) + 64];
        new Span<byte>(room, sizeof(DecodingParameters) + 64).Clear();
        ref var parameters = ref *(DecodingParameters*)room;
        parameters.TargetDqLayer = 0xFF;
        parameters.ErrorConcealment = 0;
        parameters.VideoProperty.Size = (uint)sizeof(VideoProperty);
        parameters.VideoProperty.BitstreamType = VideoBitstreamAvc;
        var result = ((delegate* unmanaged[Cdecl]<void*, DecodingParameters*, int>)Method(SlotInitialize))(_decoder, (DecodingParameters*)room);
        problem = result == 0 ? null : $"OpenH264's decoder did not initialise (error {result}).";
        return result == 0;
    }

    // A key picture and a copy of it, of known samples: the size, the format and the strides come out of the structure this file
    // describes, the colours out of the planes it points to.
    private bool SelfCheck(out string? problem)
    {
        var stream = new H264PcmStream(WidthOfCheck, HeightOfCheck);
        var y = new byte[WidthOfCheck * HeightOfCheck];
        for (var row = 0; row < HeightOfCheck; row++)
        {
            for (var column = 0; column < WidthOfCheck; column++)
            {
                y[row * WidthOfCheck + column] = (byte)(16 + column * 6 + row);
            }
        }

        var chroma = new byte[WidthOfCheck / 2 * (HeightOfCheck / 2)];
        Array.Fill(chroma, (byte)128);
        var picture = new BgrxPicture();
        if (Decode(stream.KeyPicture(y, chroma, chroma), picture) != H264Result.Picture || !Matches(picture, y))
        {
            problem = $"OpenH264 {Version} did not decode a test picture the way Matgate expects: the library's structures are not the ones known.";
            return false;
        }

        // The second picture is a copy: the decoder must have kept the first as its reference.
        if (Decode(stream.SamePicture(), picture) != H264Result.Picture || !Matches(picture, y))
        {
            problem = $"OpenH264 {Version} did not decode a copied picture of the test stream.";
            return false;
        }

        problem = null;
        return true;
    }

    // Grey with the luma of the test picture: BT.709 limited range turns luma l into (l - 16) * 255 / 219 on all three channels.
    private static bool Matches(BgrxPicture picture, byte[] luma)
    {
        if (picture.Width != WidthOfCheck || picture.Height != HeightOfCheck || picture.Pixels.Length != luma.Length * 4)
        {
            return false;
        }

        for (var index = 0; index < luma.Length; index++)
        {
            var expected = (luma[index] - 16) * 255.0 / 219;
            for (var channel = 0; channel < 3; channel++)
            {
                if (Math.Abs(picture.Pixels[index * 4 + channel] - expected) > 2)
                {
                    return false;
                }
            }
        }

        return true;
    }

    // An object of a C++ class with virtual methods starts with the pointer to its vtable.
    private void* Method(int slot) => (*(void***)_decoder)[slot];

    // DECODING_STATE
    [Flags]
    private enum DecodingState
    {
        ErrorFree = 0,
        FramePending = 1,
    }

    // OpenH264Version
    [StructLayout(LayoutKind.Sequential)]
    private struct CodecVersion
    {
        public uint Major;
        public uint Minor;
        public uint Revision;
        public uint Reserved;
    }

    // SVideoProperty
    [StructLayout(LayoutKind.Sequential)]
    private struct VideoProperty
    {
        public uint Size;
        public int BitstreamType;
    }

    // SDecodingParam. A C++ bool is one byte.
    [StructLayout(LayoutKind.Sequential)]
    private struct DecodingParameters
    {
        public byte* FileNameRestructed;
        public uint CpuLoad;
        public byte TargetDqLayer;
        public int ErrorConcealment;
        public byte ParseOnly;
        public VideoProperty VideoProperty;
    }

    // SBufferInfo with SSysMEMBuffer as its union: the status, the two timestamps, the size, the format and the two strides of the
    // picture, then the pointers to its three planes.
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferInfo
    {
        public int BufferStatus;
        public ulong InputTimeStamp;
        public ulong OutputTimeStamp;
        public int Width;
        public int Height;
        public int Format;
        public int StrideLuma;
        public int StrideChroma;
        public byte* PlaneY;
        public byte* PlaneU;
        public byte* PlaneV;
    }
}
