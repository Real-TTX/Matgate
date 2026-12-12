using System.Runtime.InteropServices;

namespace Matgate.Agent.Unix.Screen;

[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint
{
    public double X;
    public double Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public double X;
    public double Y;
    public double Width;
    public double Height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CMTime
{
    public long Value;
    public int Timescale;
    public uint Flags;
    public long Epoch;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CFRange
{
    public nint Location;
    public nint Length;
}

// How sound comes in: rate, format and layout of its samples.
[StructLayout(LayoutKind.Sequential)]
internal struct AudioStreamBasicDescription
{
    public double SampleRate;
    public uint FormatId;
    public uint FormatFlags;
    public uint BytesPerPacket;
    public uint FramesPerPacket;
    public uint BytesPerFrame;
    public uint ChannelsPerFrame;
    public uint BitsPerChannel;
    public uint Reserved;
}

// One buffer of an AudioBufferList (which is a 32-bit count, then these, eight bytes in).
[StructLayout(LayoutKind.Sequential)]
internal struct AudioBuffer
{
    public uint Channels;
    public uint ByteSize;
    public nint Data;
}

// What the screen uses of macOS: CoreGraphics (the monitors, their modes, their picture and windows, mouse
// and keys), VideoToolbox with CoreMedia and CoreVideo (H.264 from the machine's own encoder), the
// accessibility API (bringing a window to the front), ScreenCaptureKit (the sound) and the Objective-C
// runtime for the pasteboard and ScreenCaptureKit.
internal static unsafe class Mac
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string HIServices = "/System/Library/Frameworks/ApplicationServices.framework/Frameworks/HIServices.framework/HIServices";
    private const string VideoToolbox = "/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox";
    private const string CoreMedia = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    public const string LibSystem = "/usr/lib/libSystem.B.dylib";
    public const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";
    public const string ScreenCaptureKit = "/System/Library/Frameworks/ScreenCaptureKit.framework/ScreenCaptureKit";

    // A constant a framework exports as a variable (a CFString, a CFBoolean): its value.
    public static nint Constant(string library, string name) =>
        NativeLibrary.TryLoad(library, out var handle) && NativeLibrary.TryGetExport(handle, name, out var address) ? *(nint*)address : 0;

    // A structure a framework exports: its address.
    public static nint Address(string library, string name) =>
        NativeLibrary.TryLoad(library, out var handle) && NativeLibrary.TryGetExport(handle, name, out var address) ? address : 0;

    public static nint VideoConstant(string name) => Constant(VideoToolbox, name);

    public static nint True => Constant(CoreFoundation, "kCFBooleanTrue");

    public static nint False => Constant(CoreFoundation, "kCFBooleanFalse");

    public static nint Number(int value) => CFNumberCreate(0, 3, &value);

    public static nint Dictionary(nint key, nint value) =>
        CFDictionaryCreate(0, &key, &value, 1, Address(CoreFoundation, "kCFTypeDictionaryKeyCallBacks"), Address(CoreFoundation, "kCFTypeDictionaryValueCallBacks"));

    public static nint GraphicsConstant(string name) => Constant(CoreGraphics, name);

    // A CFString of our own (released by whoever asked for it).
    public static nint Text(string text)
    {
        fixed (char* characters = text)
        {
            return CFStringCreateWithCharacters(0, characters, text.Length);
        }
    }

    // A CFString's text; null for anything that is not one.
    public static string? StringOf(nint value)
    {
        if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID())
        {
            return null;
        }

        var length = CFStringGetLength(value);
        if (length <= 0)
        {
            return "";
        }

        var buffer = new char[length];
        fixed (char* target = buffer)
        {
            CFStringGetCharacters(value, new CFRange { Location = 0, Length = length }, target);
        }

        return new string(buffer);
    }

    // A CFNumber as a whole number or as a fraction; null for anything that is not a number.
    public static long? LongOf(nint value)
    {
        long number = 0;
        return value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() && CFNumberGetValue(value, 4, &number) != 0 ? number : null;
    }

    public static double? DoubleOf(nint value)
    {
        double number = 0;
        return value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() && CFNumberGetValue(value, 13, &number) != 0 ? number : null;
    }

    public static bool? BoolOf(nint value) =>
        value != 0 && CFGetTypeID(value) == CFBooleanGetTypeID() ? CFBooleanGetValue(value) != 0 : null;

    // An Objective-C BOOL as objc_msgSend hands it back: only the lowest byte counts.
    public static bool Yes(nint value) => (value & 0xFF) != 0;

    // An NSError's sentence, for the log.
    public static string ErrorText(nint error)
    {
        if (error == 0)
        {
            return "no reason given";
        }

        var description = Send(error, sel_registerName("localizedDescription"));
        var text = description == 0 ? null : Marshal.PtrToStringUTF8(Send(description, sel_registerName("UTF8String")));
        return string.IsNullOrWhiteSpace(text) ? "error " + Send(error, sel_registerName("code")) : text;
    }

    // Whether this process may send mouse and keys. `ask`: if not, macOS shows the person at the Mac where it
    // is allowed (and lists this program there).
    public static bool Trusted(bool ask)
    {
        if (!ask)
        {
            return AXIsProcessTrusted() != 0;
        }

        var key = Constant(ApplicationServices, "kAXTrustedCheckOptionPrompt");
        var ownKey = key == 0 ? Text("AXTrustedCheckOptionPrompt") : 0;
        var options = Dictionary(key != 0 ? key : ownKey, True);
        try
        {
            return AXIsProcessTrustedWithOptions(options) != 0;
        }
        finally
        {
            CFRelease(options);
            if (ownKey != 0)
            {
                CFRelease(ownKey);
            }
        }
    }

    // The window server's number of a window the accessibility API names - a function of Apple's own that is
    // not in its headers, but has been there for many years. Zero where it is not.
    public static uint WindowOf(nint element)
    {
        if (WindowNumberFunction == 0 || element == 0)
        {
            return 0;
        }

        uint number = 0;
        return ((delegate* unmanaged[Cdecl]<nint, uint*, int>)WindowNumberFunction)(element, &number) == 0 ? number : 0;
    }

    private static readonly nint WindowNumberFunction = Address(HIServices, "_AXUIElementGetWindow") is var found and not 0
        ? found
        : Address(ApplicationServices, "_AXUIElementGetWindow");

    // ---- monitors and their picture ------------------------------------------------------------------------

    [DllImport(CoreGraphics)]
    public static extern uint CGMainDisplayID();

    [DllImport(CoreGraphics)]
    public static extern int CGGetActiveDisplayList(uint most, uint* displays, out uint count);

    [DllImport(CoreGraphics)]
    public static extern CGRect CGDisplayBounds(uint display);

    [DllImport(CoreGraphics)]
    public static extern nint CGDisplayCopyDisplayMode(uint display);

    [DllImport(CoreGraphics)]
    public static extern nuint CGDisplayModeGetPixelWidth(nint mode);

    [DllImport(CoreGraphics)]
    public static extern nuint CGDisplayModeGetPixelHeight(nint mode);

    [DllImport(CoreGraphics)]
    public static extern void CGDisplayModeRelease(nint mode);

    [DllImport(CoreGraphics)]
    public static extern nint CGDisplayCreateImage(uint display);

    [DllImport(CoreGraphics)]
    public static extern nuint CGImageGetWidth(nint image);

    [DllImport(CoreGraphics)]
    public static extern nuint CGImageGetHeight(nint image);

    [DllImport(CoreGraphics)]
    public static extern nuint CGImageGetBytesPerRow(nint image);

    [DllImport(CoreGraphics)]
    public static extern nuint CGImageGetBitsPerPixel(nint image);

    [DllImport(CoreGraphics)]
    public static extern nint CGImageGetDataProvider(nint image);

    [DllImport(CoreGraphics)]
    public static extern nint CGDataProviderCopyData(nint provider);

    [DllImport(CoreGraphics)]
    public static extern byte CGPreflightScreenCaptureAccess();

    [DllImport(CoreGraphics)]
    public static extern byte CGRequestScreenCaptureAccess();

    [DllImport(ApplicationServices)]
    public static extern byte AXIsProcessTrusted();

    [DllImport(ApplicationServices)]
    private static extern byte AXIsProcessTrustedWithOptions(nint options);

    // ---- the modes of a monitor ------------------------------------------------------------------------------

    [DllImport(CoreGraphics)]
    public static extern nint CGDisplayCopyAllDisplayModes(uint display, nint options);

    [DllImport(CoreGraphics)]
    public static extern nuint CGDisplayModeGetWidth(nint mode);

    [DllImport(CoreGraphics)]
    public static extern nuint CGDisplayModeGetHeight(nint mode);

    [DllImport(CoreGraphics)]
    public static extern double CGDisplayModeGetRefreshRate(nint mode);

    [DllImport(CoreGraphics)]
    public static extern byte CGDisplayModeIsUsableForDesktopGUI(nint mode);

    [DllImport(CoreGraphics)]
    public static extern int CGDisplaySetDisplayMode(uint display, nint mode, nint options);

    [DllImport(CoreGraphics)]
    public static extern void CGRestorePermanentDisplayConfiguration();

    // ---- the windows ---------------------------------------------------------------------------------------

    [DllImport(CoreGraphics)]
    public static extern nint CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);

    [DllImport(CoreGraphics)]
    public static extern byte CGRectMakeWithDictionaryRepresentation(nint dictionary, out CGRect rect);

    [DllImport(ApplicationServices)]
    public static extern nint AXUIElementCreateApplication(int pid);

    [DllImport(ApplicationServices)]
    public static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);

    [DllImport(ApplicationServices)]
    public static extern int AXUIElementSetAttributeValue(nint element, nint attribute, nint value);

    [DllImport(ApplicationServices)]
    public static extern int AXUIElementPerformAction(nint element, nint action);

    [DllImport(ApplicationServices)]
    public static extern int AXUIElementSetMessagingTimeout(nint element, float seconds);

    // ---- mouse and keys ------------------------------------------------------------------------------------

    [DllImport(CoreGraphics)]
    public static extern nint CGEventCreate(nint source);

    [DllImport(CoreGraphics)]
    public static extern CGPoint CGEventGetLocation(nint found);

    [DllImport(CoreGraphics)]
    public static extern nint CGEventCreateMouseEvent(nint source, uint type, CGPoint position, uint button);

    [DllImport(CoreGraphics)]
    public static extern nint CGEventCreateKeyboardEvent(nint source, ushort key, byte down);

    [DllImport(CoreGraphics)]
    public static extern nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint wheels, int first, int second, int third);

    [DllImport(CoreGraphics)]
    public static extern void CGEventSetFlags(nint sent, ulong flags);

    [DllImport(CoreGraphics)]
    public static extern void CGEventSetIntegerValueField(nint sent, uint field, long value);

    [DllImport(CoreGraphics)]
    public static extern void CGEventKeyboardSetUnicodeString(nint sent, nuint length, char* text);

    [DllImport(CoreGraphics)]
    public static extern void CGEventPost(uint tap, nint sent);

    // ---- CoreFoundation --------------------------------------------------------------------------------------

    [DllImport(CoreFoundation)]
    public static extern void CFRelease(nint value);

    [DllImport(CoreFoundation)]
    public static extern nint CFDataGetBytePtr(nint data);

    [DllImport(CoreFoundation)]
    public static extern nint CFDataGetLength(nint data);

    [DllImport(CoreFoundation)]
    private static extern nint CFNumberCreate(nint allocator, nint type, int* value);

    [DllImport(CoreFoundation)]
    private static extern nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks);

    [DllImport(CoreFoundation)]
    public static extern nint CFDictionaryGetValue(nint dictionary, nint key);

    [DllImport(CoreFoundation)]
    public static extern nint CFArrayGetCount(nint array);

    [DllImport(CoreFoundation)]
    public static extern nint CFArrayGetValueAtIndex(nint array, nint index);

    [DllImport(CoreFoundation)]
    public static extern nint CFRetain(nint value);

    [DllImport(CoreFoundation)]
    private static extern nuint CFGetTypeID(nint value);

    [DllImport(CoreFoundation)]
    private static extern nuint CFStringGetTypeID();

    [DllImport(CoreFoundation)]
    private static extern nuint CFNumberGetTypeID();

    [DllImport(CoreFoundation)]
    private static extern nuint CFBooleanGetTypeID();

    [DllImport(CoreFoundation)]
    private static extern nint CFStringGetLength(nint text);

    [DllImport(CoreFoundation)]
    private static extern void CFStringGetCharacters(nint text, CFRange range, char* buffer);

    [DllImport(CoreFoundation)]
    private static extern nint CFStringCreateWithCharacters(nint allocator, char* characters, nint length);

    [DllImport(CoreFoundation)]
    private static extern byte CFNumberGetValue(nint number, nint type, void* value);

    [DllImport(CoreFoundation)]
    private static extern byte CFBooleanGetValue(nint boolean);

    // ---- the encoder -----------------------------------------------------------------------------------------

    [DllImport(VideoToolbox)]
    public static extern int VTCompressionSessionCreate(nint allocator, int width, int height, uint codec, nint specification, nint sourceAttributes, nint dataAllocator, delegate* unmanaged[Cdecl]<nint, nint, int, uint, nint, void> output, nint context, out nint session);

    [DllImport(VideoToolbox)]
    public static extern int VTSessionSetProperty(nint session, nint key, nint value);

    [DllImport(VideoToolbox)]
    public static extern int VTCompressionSessionPrepareToEncodeFrames(nint session);

    [DllImport(VideoToolbox)]
    public static extern int VTCompressionSessionEncodeFrame(nint session, nint picture, CMTime time, CMTime duration, nint properties, nint frameContext, out uint flags);

    [DllImport(VideoToolbox)]
    public static extern int VTCompressionSessionCompleteFrames(nint session, CMTime until);

    [DllImport(VideoToolbox)]
    public static extern void VTCompressionSessionInvalidate(nint session);

    [DllImport(CoreVideo)]
    public static extern int CVPixelBufferCreate(nint allocator, nuint width, nuint height, uint format, nint attributes, out nint buffer);

    [DllImport(CoreVideo)]
    public static extern int CVPixelBufferLockBaseAddress(nint buffer, ulong flags);

    [DllImport(CoreVideo)]
    public static extern int CVPixelBufferUnlockBaseAddress(nint buffer, ulong flags);

    [DllImport(CoreVideo)]
    public static extern nint CVPixelBufferGetBaseAddressOfPlane(nint buffer, nuint plane);

    [DllImport(CoreVideo)]
    public static extern nuint CVPixelBufferGetBytesPerRowOfPlane(nint buffer, nuint plane);

    [DllImport(CoreMedia)]
    public static extern nint CMSampleBufferGetDataBuffer(nint sample);

    [DllImport(CoreMedia)]
    public static extern nint CMSampleBufferGetFormatDescription(nint sample);

    [DllImport(CoreMedia)]
    public static extern nuint CMBlockBufferGetDataLength(nint block);

    [DllImport(CoreMedia)]
    public static extern int CMBlockBufferCopyDataBytes(nint block, nuint offset, nuint length, byte* target);

    [DllImport(CoreMedia)]
    public static extern int CMVideoFormatDescriptionGetH264ParameterSetAtIndex(nint description, nuint index, out nint data, out nuint size, out nuint count, out int headerLength);

    // ---- sound -----------------------------------------------------------------------------------------------

    [DllImport(CoreMedia)]
    public static extern AudioStreamBasicDescription* CMAudioFormatDescriptionGetStreamBasicDescription(nint description);

    [DllImport(CoreMedia)]
    public static extern nint CMSampleBufferGetNumSamples(nint sample);

    [DllImport(CoreMedia)]
    public static extern int CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(nint sample, out nuint needed, byte* list, nuint size, nint structureAllocator, nint blockAllocator, uint flags, out nint block);

    [DllImport(LibSystem)]
    public static extern nint dispatch_queue_create(string label, nint attributes);

    [DllImport(LibSystem)]
    public static extern void dispatch_release(nint item);

    // ---- Objective-C (the pasteboard, ScreenCaptureKit) ----------------------------------------------------------

    [DllImport(ObjC)]
    public static extern nint objc_getClass(string name);

    [DllImport(ObjC)]
    public static extern nint sel_registerName(string name);

    [DllImport(ObjC)]
    public static extern nint objc_autoreleasePoolPush();

    [DllImport(ObjC)]
    public static extern void objc_autoreleasePoolPop(nint pool);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint first);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint first, nint second);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third, nint fourth);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern void Send(nint receiver, nint selector, CMTime time);

    [DllImport(ObjC)]
    public static extern nint objc_allocateClassPair(nint superclass, string name, nint extraBytes);

    [DllImport(ObjC)]
    public static extern void objc_registerClassPair(nint type);

    [DllImport(ObjC)]
    public static extern byte class_addMethod(nint type, nint selector, nint implementation, string types);

    [DllImport(ObjC)]
    public static extern byte class_addProtocol(nint type, nint protocol);

    [DllImport(ObjC)]
    public static extern nint objc_getProtocol(string name);

    // A message by name: [receiver name] and [receiver name:argument].
    public static nint Call(nint receiver, string selector) => Send(receiver, sel_registerName(selector));

    public static nint Call(nint receiver, string selector, nint argument) => Send(receiver, sel_registerName(selector), argument);

    // [[Class alloc] init]
    public static nint New(string type) => Call(Call(objc_getClass(type), "alloc"), "init");

    [DllImport("libc", EntryPoint = "stat")]
    private static extern int Stat(string path, byte* description);

    // Who owns the console: the person signed in at the screen - root while the sign-in window is shown.
    public static int ConsoleUser()
    {
        var description = stackalloc byte[512];
        if (Stat("/dev/console", description) != 0)
        {
            return -1;
        }

        // The owner's place in struct stat: after device, mode, links and a 64-bit file number on Apple's
        // processors; after device, a 32-bit file number, mode and links in the old layout "stat" still has on Intel.
        return *(int*)(description + (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 16 : 12));
    }
}
