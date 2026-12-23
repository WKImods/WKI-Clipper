using System;
using System.IO;
using System.Linq;
using NAudio.Wave;

namespace WKI_Clipper.Services;

internal sealed class SurroundStereoProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly (float Left, float Right)[] _weights;
    private float[] _input = Array.Empty<float>();

    public SurroundStereoProvider(ISampleProvider source, int channelMask)
    {
        _source = source;
        int channels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        int[] speakers = Enumerable.Range(0, 32).Where(bit => (channelMask & (1 << bit)) != 0).ToArray();
        if (speakers.Length != channels)
        {
            speakers = channels switch
            {
                4 => new[] { 0, 1, 4, 5 },
                5 => new[] { 0, 1, 2, 4, 5 },
                7 => new[] { 0, 1, 2, 3, 8, 9, 10 },
                8 => new[] { 0, 1, 2, 3, 4, 5, 9, 10 },
                _ => Enumerable.Range(0, channels).ToArray()
            };
        }
        // Not scaled down to what all speakers at full scale would need: most sound only plays on the front pair and came out 8 to 11 dB
        // quieter than on a stereo device. A sum that is too loud for once is limited in Read.
        _weights = speakers.Select(Weight).ToArray();
    }

    // WAVEFORMATEXTENSIBLE speaker bit indices, in interleaved channel order.
    private static (float Left, float Right) Weight(int speaker) => speaker switch
    {
        0 => (1, 0),
        1 => (0, 1),
        3 => (.25f, .25f),
        4 or 6 or 9 or 12 or 15 => (.707f, 0),
        5 or 7 or 10 or 14 or 17 => (0, .707f),
        _ => (.707f, .707f)
    };

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int channels = _weights.Length;
        int needed = count / 2 * channels;
        if (_input.Length < needed) _input = new float[needed];
        int frames = _source.Read(_input, 0, needed) / channels;
        for (int frame = 0; frame < frames; frame++)
        {
            float left = 0, right = 0;
            for (int channel = 0; channel < channels; channel++)
            {
                float value = _input[frame * channels + channel];
                left += value * _weights[channel].Left;
                right += value * _weights[channel].Right;
            }
            buffer[offset++] = Math.Clamp(left, -1f, 1f);
            buffer[offset++] = Math.Clamp(right, -1f, 1f);
        }
        return frames * 2;
    }

    internal static int ChannelMask(WaveFormatExtensible format)
    {
        // NAudio exposes SubFormat but not dwChannelMask. Serialize writes a four-byte
        // chunk length followed by the standard WAVEFORMATEXTENSIBLE descriptor.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        format.Serialize(writer);
        return BitConverter.ToInt32(stream.GetBuffer(), 24);
    }
}

internal sealed class StandardWaveProvider(IWaveProvider source, WaveFormat format) : IWaveProvider
{
    public WaveFormat WaveFormat { get; } = format;
    public int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
}
