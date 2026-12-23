using System;
using NAudio.Wave;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// The buffer behind each source keeps the sound while ffmpeg takes none. Its size was fixed in bytes: 2.7 s of 96 kHz stereo, but
/// a third of a second at 192 kHz 7.1, and with 5.1 an overflow left part of a frame behind and moved the channels.
/// </summary>
public sealed class AudioSourceBufferTests
{
    [Theory]
    [InlineData(44100, 2)]
    [InlineData(48000, 2)]
    [InlineData(96000, 2)]
    [InlineData(48000, 6)]
    [InlineData(192000, 8)]
    public void It_holds_five_seconds_of_any_format_in_whole_frames(int rate, int channels)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        var buffer = AudioPipeService.CreateSourceBuffer(format);
        Assert.Equal(5, buffer.BufferDuration.TotalSeconds, precision: 3);
        Assert.Equal(0, buffer.BufferLength % format.BlockAlign);
    }

    [Fact]
    public void After_an_overflow_every_channel_is_still_in_its_place()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 6);
        var buffer = AudioPipeService.CreateSourceBuffer(format);
        var packet = new byte[480 * format.BlockAlign];   // only the left front speaker plays
        for (int frame = 0; frame < 480; frame++) BitConverter.TryWriteBytes(packet.AsSpan(frame * format.BlockAlign), 0.5f);

        var converted = AudioPipeService.ToTargetFormat(buffer);
        var samples = new float[960];
        for (int i = 0; i < 700; i++) buffer.AddSamples(packet, 0, packet.Length);   // 7 s: the last two do not fit
        for (int i = 0; i < 700; i++)
        {
            Assert.Equal(960, converted.Read(samples, 0, samples.Length));
            for (int frame = 0; frame < 480; frame++)
                Assert.True(samples[frame * 2] > 0 && samples[frame * 2 + 1] == 0, $"tick {i}: {samples[frame * 2]} / {samples[frame * 2 + 1]}");
            buffer.AddSamples(packet, 0, packet.Length);   // the source goes on, the buffer never runs dry
        }
    }
}
