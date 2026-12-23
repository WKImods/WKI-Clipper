using System;
using NAudio.Wave;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// Cutting the backlog of a source. A cut that ended inside a frame shifted every following byte: the floats became noise at full
/// scale and NaN, and the resampler of a 96 kHz device kept the NaN - the track stayed silent until the buffer restarted.
/// </summary>
public sealed class AudioTrimTests
{
    private static BufferedWaveProvider Buffer(WaveFormat format) => new(format)
    {
        BufferLength = 4 * format.AverageBytesPerSecond, DiscardOnBufferOverflow = true, ReadFully = false
    };

    [Theory]
    [InlineData(44100, 2)]
    [InlineData(48000, 2)]
    [InlineData(96000, 2)]
    [InlineData(192000, 2)]
    [InlineData(48000, 6)]
    [InlineData(48000, 8)]
    public void A_trim_only_removes_whole_frames_whatever_the_backlog(int rate, int channels)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        var source = Buffer(format);
        int cut = 0;
        for (int frames = rate * 151 / 1000; frames < rate * 7 / 10; frames += 97)
        {
            source.ClearBuffer();
            source.AddSamples(new byte[frames * format.BlockAlign], 0, frames * format.BlockAlign);
            AudioPipeService.TrimIfStale(source, "sys", owedFrames: 0, new AudioPipeReport());
            Assert.True(source.BufferedBytes % format.BlockAlign == 0,
                $"{frames} frames: {source.BufferedBytes % format.BlockAlign} bytes of a frame left over");
            if (source.BufferedBytes < frames * format.BlockAlign) cut++;
        }
        Assert.True(cut > 100, $"only {cut} backlogs were cut");
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    [InlineData(192000)]
    public void The_sound_after_a_trim_is_finite_and_no_louder_than_the_source(int rate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        for (int run = 0; run < 20; run++)
        {
            var random = new Random(run);
            var source = Buffer(format);
            var converted = AudioPipeService.ToTargetFormat(source);
            long position = 0;
            void Feed(int frames)
            {
                var bytes = new byte[frames * 8];
                for (int i = 0; i < frames; i++, position++)
                {
                    float value = (float)(0.2 * Math.Sin(2 * Math.PI * 440 * position / rate) + 0.02 * (random.NextDouble() - 0.5));
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 8), value);
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 8 + 4), value);
                }
                source.AddSamples(bytes, 0, bytes.Length);
            }
            void Check(string when)
            {
                var samples = new float[960];
                int read;
                while ((read = converted.Read(samples, 0, samples.Length)) > 0)
                    for (int i = 0; i < read; i++)
                        Assert.True(float.IsFinite(samples[i]) && Math.Abs(samples[i]) < 0.5f, $"run {run}, {when}: {samples[i]}");
            }
            Feed(rate / 20);
            Check("before");
            Feed(rate / 4 + random.Next(rate / 100));
            AudioPipeService.TrimIfStale(source, "sys", owedFrames: 0, new AudioPipeReport());
            Check("right after the trim");
            Feed(rate / 4);
            Check("later");
        }
    }
}
