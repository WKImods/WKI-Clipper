using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Wave;
using WKI_Clipper.Services;
using Xunit;
using Xunit.Abstractions;

namespace WKI_Clipper.Tests;

/// <summary>
/// A device that does not run at 48 kHz: the writer reads its buffer empty after every packet and always asks for a full tick. The
/// resampler made up for the missing input with zeros, and the sound crackled dozens of times a second.
/// </summary>
public sealed class AudioResampleTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(16000, 1, 16)]    // a headset microphone
    [InlineData(32000, 2, 32)]
    [InlineData(44100, 2, 32)]
    [InlineData(44100, 2, 24)]
    [InlineData(48000, 2, 32)]    // no resampler
    [InlineData(88200, 2, 32)]
    [InlineData(96000, 2, 32)]
    [InlineData(192000, 8, 32)]
    public void A_buffer_that_is_read_empty_all_the_time_gives_a_clean_and_complete_sine(int rate, int channels, int bits)
    {
        var format = bits == 32 ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels) : new WaveFormat(rate, bits, channels);
        var buffer = AudioPipeService.CreateSourceBuffer(format);
        var converted = AudioPipeService.ToTargetFormat(buffer);
        var tick = new float[960];
        var heard = new List<float>();
        var random = new Random(1);
        int sent = 0;
        while (sent < 3 * rate)
        {
            int packet = random.Next(1, rate / 50);   // up to 20 ms
            buffer.AddSamples(Sine(format, sent, packet), 0, packet * format.BlockAlign);
            sent += packet;
            for (int read; (read = converted.Read(tick, 0, tick.Length)) > 0;)
                for (int i = 0; i < read; i += 2) heard.Add(tick[i]);
        }

        // In a sine every sample follows from the two before it; whatever does not is a break.
        double next = 2 * Math.Cos(2 * Math.PI * 200 / 48000);
        int breaks = Enumerable.Range(100, heard.Count - 102)
            .Count(i => Math.Abs(heard[i + 2] - next * heard[i + 1] + heard[i]) > 0.003);
        double expected = sent * 48000.0 / rate;
        output.WriteLine($"{breaks} breaks, {heard.Count} of {expected:F0} frames, {buffer.BufferedBytes / format.BlockAlign} left in the buffer");
        Assert.Equal(0, breaks);
        Assert.InRange(heard.Count, expected - 48, expected + 1);   // at most a millisecond waits for the next packet
    }

    /// <summary>The writer takes from the microphone what the system sound gave it in the same tick. A shortage is a gap in the voice.</summary>
    [Theory]
    [InlineData(44100, 16000)]
    [InlineData(44100, 48000)]
    [InlineData(48000, 16000)]
    [InlineData(96000, 48000)]
    public void The_microphone_keeps_step_with_the_system_sound(int systemRate, int microphoneRate)
    {
        var systemFormat = WaveFormat.CreateIeeeFloatWaveFormat(systemRate, 2);
        var microphoneFormat = WaveFormat.CreateIeeeFloatWaveFormat(microphoneRate, 2);
        var systemBuffer = AudioPipeService.CreateSourceBuffer(systemFormat);
        var microphoneBuffer = AudioPipeService.CreateSourceBuffer(microphoneFormat);
        var system = AudioPipeService.ToTargetFormat(systemBuffer);
        var microphone = AudioPipeService.ToTargetFormat(microphoneBuffer);
        var tick = new float[960];
        int streamFrames = 0, shortage = 0;
        for (int packet = 0; packet < 300; packet++)
        {
            systemBuffer.AddSamples(new byte[systemRate / 100 * 8], 0, systemRate / 100 * 8);
            microphoneBuffer.AddSamples(new byte[microphoneRate / 100 * 8], 0, microphoneRate / 100 * 8);
            for (int read; (read = system.Read(tick, 0, tick.Length)) > 0; streamFrames += read / 2)
                shortage += (read - microphone.Read(tick, 0, read)) / 2;
        }

        double waiting = microphoneBuffer.BufferedDuration.TotalMilliseconds;
        output.WriteLine($"{streamFrames} frames, the microphone was short of {shortage}, {waiting:F2} ms of it wait");
        Assert.InRange(streamFrames, 300 * 480 - 48, 300 * 480);
        Assert.InRange(shortage, 0, 48);    // once, at the start
        Assert.InRange(waiting, 0, 1);
    }

    private static byte[] Sine(WaveFormat format, int first, int frames)
    {
        var bytes = new byte[frames * format.BlockAlign];
        for (int frame = 0; frame < frames; frame++)
        {
            double value = 0.5 * Math.Sin(2 * Math.PI * 200 * (first + frame) / format.SampleRate);
            var left = bytes.AsSpan(frame * format.BlockAlign);
            if (format.BitsPerSample == 32) BitConverter.TryWriteBytes(left, (float)value);
            else if (format.BitsPerSample == 16) BitConverter.TryWriteBytes(left, (short)(value * short.MaxValue));
            else BitConverter.GetBytes((int)(value * int.MaxValue)).AsSpan(1, 3).CopyTo(left);
        }
        return bytes;
    }
}
