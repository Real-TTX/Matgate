using Concentus;
using Concentus.Enums;

namespace Matgate.Agent.Screen;

// Sound as the browser takes it: 20 ms packets of 48 kHz stereo, Opus where the browser can decode it,
// otherwise plain 16-bit PCM. Samples come in at whatever rate the system plays and are brought to 48 kHz
// (linear - good enough for a remote screen's sound). Not thread-safe: one source feeds it.
public sealed class AudioPackets
{
    private const int FrameSamples = 960;

    private readonly IOpusEncoder? _opus;
    private readonly Action<byte[]> _send;
    private readonly float[] _frame = new float[FrameSamples * 2];
    private readonly byte[] _packet = new byte[4000];
    private int _filled;
    private double _position;
    private float _lastLeft;
    private float _lastRight;

    public AudioPackets(bool opus, Action<byte[]> send)
    {
        _send = send;
        if (opus)
        {
            _opus = OpusCodecFactory.CreateEncoder(ScreenPlatform.AudioSampleRate, 2, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
            _opus.Bitrate = 128000;
        }
    }

    public string Codec => _opus is null ? "pcm" : "opus";

    // One sample of each channel, played at `rate` per second.
    public void Add(float left, float right, int rate)
    {
        if (rate == ScreenPlatform.AudioSampleRate || rate <= 0)
        {
            Push(left, right);
            return;
        }

        var step = (double)rate / ScreenPlatform.AudioSampleRate;
        while (_position <= 1)
        {
            Push(_lastLeft + (float)((left - _lastLeft) * _position), _lastRight + (float)((right - _lastRight) * _position));
            _position += step;
        }

        _position -= 1;
        _lastLeft = left;
        _lastRight = right;
    }

    private void Push(float left, float right)
    {
        _frame[_filled * 2] = left;
        _frame[_filled * 2 + 1] = right;
        if (++_filled < FrameSamples)
        {
            return;
        }

        _filled = 0;
        if (_opus is not null)
        {
            var length = _opus.Encode(_frame, FrameSamples, _packet, _packet.Length);
            if (length > 0)
            {
                _send(_packet[..length]);
            }

            return;
        }

        var pcm = new byte[FrameSamples * 4];
        for (var i = 0; i < FrameSamples * 2; i++)
        {
            var value = (short)Math.Clamp(_frame[i] * 32767f, -32768f, 32767f);
            pcm[i * 2] = (byte)value;
            pcm[i * 2 + 1] = (byte)(value >> 8);
        }

        _send(pcm);
    }
}
