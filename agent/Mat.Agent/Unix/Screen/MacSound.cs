using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Matgate.Agent.Screen;

namespace Matgate.Agent.Unix.Screen;

// What the Mac plays, from ScreenCaptureKit (macOS 13 and later): a stream of the main display that carries
// the sound of every program - its picture is set as small and rare as macOS allows, the screen itself comes
// from MacCapture. It needs the permission the screen needs ("Screen & System Audio Recording"), nothing more.
//
// ScreenCaptureKit is Objective-C: its answers come as blocks and its sound to an object of a class that
// says it is an SCStreamOutput. Both are made here - a block without captured state is a small structure with
// a C function in it, and the class is put together at run time with that function as its method.
internal sealed unsafe class MacSound : IDisposable
{
    private const int AudioOutput = 1;

    private static readonly ConcurrentDictionary<nint, MacSound> Outputs = new();
    private static readonly object ClassGate = new();
    private static readonly object AnswerGate = new();
    private static readonly ManualResetEventSlim Answered = new();
    private static nint _outputClass;
    private static nint _contentBlock;
    private static nint _startBlock;
    private static nint _answer;
    private static nint _answerError;

    private readonly AudioPackets _packets;
    private readonly object _gate = new();
    private nint _stream;
    private nint _output;
    private nint _queue;
    private volatile bool _disposed;
    private int _failures;

    public MacSound(bool opus, Action<byte[]> send)
    {
        if (!NativeLibrary.TryLoad(Mac.ScreenCaptureKit, out _) || Mac.objc_getClass("SCStream") == 0)
        {
            throw new InvalidOperationException("This Mac has no ScreenCaptureKit - its sound needs macOS 13 or later.");
        }

        if (Mac.CGPreflightScreenCaptureAccess() == 0)
        {
            throw new InvalidOperationException("macOS does not let the agent record the screen and its sound: allow it under System Settings > Privacy & Security > Screen & System Audio Recording.");
        }

        _packets = new AudioPackets(opus, send);
        var pool = Mac.objc_autoreleasePoolPush();
        try
        {
            Open();
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Mac.objc_autoreleasePoolPop(pool);
        }
    }

    private void Open()
    {
        var content = Ask("getShareableContentWithCompletionHandler:", ref _contentBlock, "v24@?0@8@16", Mac.objc_getClass("SCShareableContent"), withContent: true);
        try
        {
            var display = MainDisplay(content) ?? throw new InvalidOperationException("ScreenCaptureKit names no display.");
            var filter = Mac.Send(Mac.Call(Mac.objc_getClass("SCContentFilter"), "alloc"), Mac.sel_registerName("initWithDisplay:excludingWindows:"), display, Mac.Call(Mac.objc_getClass("NSArray"), "array"));
            var configuration = Mac.New("SCStreamConfiguration");
            try
            {
                Mac.Call(configuration, "setCapturesAudio:", 1);
                Mac.Call(configuration, "setSampleRate:", ScreenPlatform.AudioSampleRate);
                Mac.Call(configuration, "setChannelCount:", 2);
                Mac.Call(configuration, "setExcludesCurrentProcessAudio:", 1);
                // The picture of this stream goes nowhere: as small and as rare as it can be.
                Mac.Call(configuration, "setWidth:", 64);
                Mac.Call(configuration, "setHeight:", 64);
                Mac.Send(configuration, Mac.sel_registerName("setMinimumFrameInterval:"), new CMTime { Value = 1, Timescale = 1, Flags = 1 });
                _stream = Mac.Send(Mac.Call(Mac.objc_getClass("SCStream"), "alloc"), Mac.sel_registerName("initWithFilter:configuration:delegate:"), filter, configuration, 0);
            }
            finally
            {
                Mac.Call(filter, "release");
                Mac.Call(configuration, "release");
            }

            if (_stream == 0)
            {
                throw new InvalidOperationException("ScreenCaptureKit made no stream of the display.");
            }

            _output = Mac.Call(OutputClass(), "new");
            Outputs[_output] = this;
            _queue = Mac.dispatch_queue_create("Matgate sound", 0);
            nint error = 0;
            if (!Mac.Yes(Mac.Send(_stream, Mac.sel_registerName("addStreamOutput:type:sampleHandlerQueue:error:"), _output, AudioOutput, _queue, (nint)(&error))))
            {
                throw new InvalidOperationException("ScreenCaptureKit takes no sound from this stream: " + Mac.ErrorText(error));
            }

            Ask("startCaptureWithCompletionHandler:", ref _startBlock, "v16@?0@8", _stream, withContent: false);
        }
        finally
        {
            Mac.Call(content, "release");
        }
    }

    // The display the sound is taken with: the main one.
    private static nint? MainDisplay(nint content)
    {
        var displays = Mac.Call(content, "displays");
        var count = displays == 0 ? 0 : (long)Mac.Call(displays, "count");
        if (count == 0)
        {
            return null;
        }

        var main = Mac.CGMainDisplayID();
        for (var index = 0; index < count; index++)
        {
            var display = Mac.Call(displays, "objectAtIndex:", index);
            if ((uint)Mac.Call(display, "displayID") == main)
            {
                return display;
            }
        }

        return Mac.Call(displays, "objectAtIndex:", 0);
    }

    // Sends `selector` with a block as its last argument and waits for the block to be called. `withContent`:
    // the block hands over an object and an error (which comes back, retained), otherwise only an error.
    private static nint Ask(string selector, ref nint block, string signature, nint receiver, bool withContent)
    {
        lock (AnswerGate)
        {
            if (block == 0)
            {
                block = withContent
                    ? Blocks.Global((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnAnswer, signature)
                    : Blocks.Global((nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnDone, signature);
            }

            Answered.Reset();
            _answer = 0;
            _answerError = 0;
            Mac.Call(receiver, selector, block);
            if (!Answered.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException("ScreenCaptureKit did not answer.");
            }

            var error = _answerError;
            if (error != 0)
            {
                var text = Mac.ErrorText(error);
                Mac.Call(error, "release");
                if (_answer != 0)
                {
                    Mac.Call(_answer, "release");
                }

                throw new InvalidOperationException("ScreenCaptureKit: " + text);
            }

            if (withContent && _answer == 0)
            {
                throw new InvalidOperationException("ScreenCaptureKit gave nothing to record.");
            }

            return _answer;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAnswer(nint block, nint content, nint error)
    {
        // Kept beyond the block: whatever it hands over is gone when it returns.
        _answer = content == 0 ? 0 : Mac.Call(content, "retain");
        _answerError = error == 0 ? 0 : Mac.Call(error, "retain");
        Answered.Set();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(nint block, nint error)
    {
        _answerError = error == 0 ? 0 : Mac.Call(error, "retain");
        Answered.Set();
    }

    // The class of the object the sound is handed to: NSObject with the one method of SCStreamOutput.
    private static nint OutputClass()
    {
        lock (ClassGate)
        {
            if (_outputClass != 0)
            {
                return _outputClass;
            }

            var type = Mac.objc_getClass("MatgateSoundOutput");
            if (type == 0)
            {
                type = Mac.objc_allocateClassPair(Mac.objc_getClass("NSObject"), "MatgateSoundOutput", 0);
                if (type == 0)
                {
                    throw new InvalidOperationException("The Objective-C runtime made no class for the sound.");
                }

                Mac.class_addMethod(type, Mac.sel_registerName("stream:didOutputSampleBuffer:ofType:"),
                    (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnSample, "v@:@^{opaqueCMSampleBuffer=}q");
                if (Mac.objc_getProtocol("SCStreamOutput") is var protocol and not 0)
                {
                    Mac.class_addProtocol(type, protocol);
                }

                Mac.objc_registerClassPair(type);
            }

            return _outputClass = type;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSample(nint self, nint selector, nint stream, nint sample, nint type)
    {
        if (type != AudioOutput || sample == 0 || !Outputs.TryGetValue(self, out var sound) || sound._disposed)
        {
            return;
        }

        try
        {
            sound.Take(sample);
        }
        catch (Exception exception)
        {
            // Nothing may leave a function macOS called; a few bad buffers are said once.
            if (Interlocked.Increment(ref sound._failures) == 1)
            {
                AgentLog.Write("Screen sound: " + exception.Message);
            }
        }
    }

    // One buffer of sound: float or 16-bit samples, the channels side by side or one buffer each.
    private void Take(nint sample)
    {
        var format = Mac.CMAudioFormatDescriptionGetStreamBasicDescription(Mac.CMSampleBufferGetFormatDescription(sample));
        var frames = (int)Mac.CMSampleBufferGetNumSamples(sample);
        if (format is null || frames <= 0 || format->ChannelsPerFrame == 0)
        {
            return;
        }

        var isFloat = (format->FormatFlags & 1) != 0;
        var separate = (format->FormatFlags & 0x20) != 0;
        var bits = (int)format->BitsPerChannel;
        var channels = (int)format->ChannelsPerFrame;
        var rate = (int)Math.Round(format->SampleRate);
        if (!(isFloat && bits == 32) && bits != 16)
        {
            return;
        }

        var list = stackalloc byte[512];
        if (Mac.CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(sample, out _, list, 512, 0, 0, 1, out var block) != 0)
        {
            return;
        }

        try
        {
            // Where the left and the right channel are: two buffers, or one with every second sample.
            var count = (int)Math.Min(*(uint*)list, 30);
            var buffers = (AudioBuffer*)(list + 8);
            if (count == 0 || buffers[0].Data == 0)
            {
                return;
            }

            var bytes = bits / 8;
            var second = separate && channels > 1 && count > 1 && buffers[1].Data != 0;
            var leftData = buffers[0].Data;
            var rightData = second ? buffers[1].Data : buffers[0].Data;
            var leftSize = (int)buffers[0].ByteSize / bytes;
            var rightSize = second ? (int)buffers[1].ByteSize / bytes : leftSize;
            var step = separate ? 1 : channels;
            var rightOffset = separate ? 0 : channels > 1 ? 1 : 0;
            lock (_gate)
            {
                for (var frame = 0; frame < frames; frame++)
                {
                    var leftAt = frame * step;
                    var rightAt = frame * step + rightOffset;
                    if (leftAt >= leftSize || rightAt >= rightSize)
                    {
                        break;
                    }

                    var left = isFloat ? ((float*)leftData)[leftAt] : ((short*)leftData)[leftAt] / 32768f;
                    var right = isFloat ? ((float*)rightData)[rightAt] : ((short*)rightData)[rightAt] / 32768f;
                    _packets.Add(left, right, rate);
                }
            }
        }
        finally
        {
            if (block != 0)
            {
                Mac.CFRelease(block);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var pool = Mac.objc_autoreleasePoolPush();
        try
        {
            if (_stream != 0)
            {
                Mac.Call(_stream, "stopCaptureWithCompletionHandler:", 0);
                if (_output != 0)
                {
                    Mac.Send(_stream, Mac.sel_registerName("removeStreamOutput:type:error:"), _output, AudioOutput, 0);
                }

                Mac.Call(_stream, "release");
                _stream = 0;
            }

            if (_output != 0)
            {
                Outputs.TryRemove(_output, out _);
                Mac.Call(_output, "release");
                _output = 0;
            }

            if (_queue != 0)
            {
                Mac.dispatch_release(_queue);
                _queue = 0;
            }
        }
        finally
        {
            Mac.objc_autoreleasePoolPop(pool);
        }
    }

    // Blocks of the kind the compiler makes for a block that uses nothing around it: never copied, never freed.
    private static class Blocks
    {
        private const int IsGlobal = 1 << 28;
        private const int HasSignature = 1 << 30;

        [StructLayout(LayoutKind.Sequential)]
        private struct Literal
        {
            public nint Isa;
            public int Flags;
            public int Reserved;
            public nint Invoke;
            public nint Descriptor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Descriptor
        {
            public nuint Reserved;
            public nuint Size;
            public nint Signature;
        }

        public static nint Global(nint invoke, string signature)
        {
            var isa = Mac.Address(Mac.LibSystem, "_NSConcreteGlobalBlock");
            if (isa == 0)
            {
                throw new InvalidOperationException("macOS has no blocks to hand to ScreenCaptureKit.");
            }

            var descriptor = (Descriptor*)NativeMemory.AllocZeroed((nuint)sizeof(Descriptor));
            descriptor->Size = (nuint)sizeof(Literal);
            descriptor->Signature = Marshal.StringToCoTaskMemUTF8(signature);
            var literal = (Literal*)NativeMemory.AllocZeroed((nuint)sizeof(Literal));
            literal->Isa = isa;
            literal->Flags = IsGlobal | HasSignature;
            literal->Invoke = invoke;
            literal->Descriptor = (nint)descriptor;
            return (nint)literal;
        }
    }
}
