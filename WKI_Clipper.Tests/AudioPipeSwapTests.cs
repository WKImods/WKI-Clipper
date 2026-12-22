using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;
using Xunit.Abstractions;

namespace WKI_Clipper.Tests;

/// <summary>
/// The system source changes (another game) while ffmpeg is behind: the stream still owes the last sound of the old source. It has
/// to come before the new one, otherwise it is missing and the new source plays too early for as long as ffmpeg lags.
/// </summary>
public sealed class AudioPipeSwapTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1000)]   // ffmpeg a second behind
    [InlineData(0)]      // and not behind at all
    public async Task A_swap_loses_nothing_and_keeps_the_new_source_in_time(int lagMs)
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, lagMs, [1500], new NumberedCapture(clock, channel: 0), new NumberedCapture(clock, channel: 1));
        AssertOneTimeline(heard, newSource: 1);
    }

    [Fact]
    public async Task Two_swaps_in_a_row_play_both_rests_in_order()
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, 1000, [1500, 1800], new NumberedCapture(clock, channel: 0),
            new NumberedCapture(clock, channel: 1), new NumberedCapture(clock, channel: 0));
        AssertOneTimeline(heard, newSource: 1);
    }

    [Fact]
    public async Task A_new_source_that_does_not_start_leaves_the_old_one_and_its_backlog_alone()
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, 1000, [1500], new NumberedCapture(clock, channel: 0),
            new NumberedCapture(clock, channel: 1, fails: true));
        AssertOneTimeline(heard, newSource: 0);
    }

    [Fact]
    public void A_rest_that_does_not_fill_the_tick_is_topped_up_by_the_new_source()
    {
        var old = Filled(0.25f, frames: 100);
        var next = Filled(0.5f, frames: 480);
        var source = new SwappedSourceProvider((old.ToSampleProvider(), old), next.ToSampleProvider());
        Assert.Equal(100, source.RestFrames);

        var samples = new float[960];
        Assert.Equal(960, source.Read(samples, 0, 960));

        Assert.All(samples.Take(200), v => Assert.Equal(0.25f, v));
        Assert.All(samples.Skip(200), v => Assert.Equal(0.5f, v));
        Assert.Equal(0, source.RestFrames);
    }

    [Fact]
    public void The_rest_of_a_source_that_was_never_read_comes_out_whole()
    {
        var buffers = Enumerable.Range(0, 3)
            .Select(_ => AudioPipeService.CreateSourceBuffer(WaveFormat.CreateIeeeFloatWaveFormat(96000, 2))).ToArray();
        foreach (var buffer in buffers) buffer.AddSamples(new byte[28800 * 8], 0, 28800 * 8);   // 300 ms each
        var providers = buffers.Select(AudioPipeService.ToTargetFormat).ToArray();
        var source = new SwappedSourceProvider((new SwappedSourceProvider((providers[0], buffers[0]), providers[1]), buffers[1]), providers[2]);
        Assert.Equal(2, source.RestCount);
        Assert.Equal(28800, source.RestFrames);

        var samples = new float[960];
        int frames = 0, read;
        while ((read = source.Read(samples, 0, samples.Length)) > 0) frames += read / 2;

        Assert.InRange(frames, 43200 - 20, 43200 + 20);
        Assert.All(buffers, buffer => Assert.Equal(0, buffer.BufferedBytes));
    }

    [Fact]
    public void Many_swaps_do_not_build_a_chain_of_old_buffers()
    {
        var buffer = Filled(0.5f, frames: 480);
        ISampleProvider source = buffer.ToSampleProvider();
        var samples = new float[960];
        for (int i = 0; i < 100; i++)
        {
            var next = Filled(0.5f, frames: 480);
            var swapped = new SwappedSourceProvider((source, buffer), next.ToSampleProvider());
            Assert.Equal(1, swapped.RestCount);
            Assert.Equal(960, swapped.Read(samples, 0, 960));   // the rest, topped up
            Assert.Equal(2, swapped.Read(samples, 0, 2));       // now the new source, most of it is the next rest
            Assert.Equal(0, swapped.RestCount);
            (source, buffer) = (swapped, next);
        }
    }

    private static BufferedWaveProvider Filled(float value, int frames)
    {
        var buffer = AudioPipeService.CreateSourceBuffer(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        var bytes = new byte[frames * 8];
        for (int i = 0; i < bytes.Length; i += 4) BitConverter.TryWriteBytes(bytes.AsSpan(i), value);
        buffer.AddSamples(bytes, 0, bytes.Length);
        return buffer;
    }

    /// <summary>Whatever source carries it: every millisecond is there once, at the distance to the stream it had from the start.</summary>
    private void AssertOneTimeline(short[] heard, int newSource)
    {
        var sound = Enumerable.Range(0, heard.Length / 96)
            .Select(ms => (Ms: ms, Number: Math.Max(heard[ms * 96], heard[ms * 96 + 1]))).Where(x => x.Number != 0).ToArray();
        int span = sound[^1].Number - sound[0].Number + 1;
        int missing = span - sound.Select(x => x.Number).Distinct().Count();
        var offsets = sound.Select(x => x.Number - x.Ms).ToArray();
        output.WriteLine($"{span} ms, {missing} ms missing, offset {offsets.Min()} to {offsets.Max()} ms");

        Assert.True(span > 2500, $"only {span} ms arrived");
        Assert.True(missing <= 200, $"{missing} of {span} ms missing");
        Assert.InRange(offsets.Max() - offsets.Min(), 0, 250);
        Assert.Contains(heard.Where((_, i) => i % 2 == newSource), v => v != 0);
    }

    private static async Task<short[]> RunAsync(Stopwatch clock, int lagMs, int[] swapsAtMs, params NumberedCapture[] sources)
    {
        const int feedMs = 3000;
        var settings = new AppSettings();
        settings.Audio.RecordMicrophone = false;
        settings.Audio.SystemVolume = 1;
        var next = new Queue<NumberedCapture>(sources);
        using var pipe = new AudioPipeService(settings, SystemAudioMode.AllAudio) { CaptureFactory = _ => next.Dequeue() };
        Assert.True(pipe.Start(), pipe.LastError);
        using var reader = AudioPipeTestReader.Connect(pipe);
        return await Task.Factory.StartNew(() =>
        {
            var heard = new List<short>();
            var chunk = new byte[100 * 192];
            var swaps = new Queue<int>(swapsAtMs);
            double start = clock.Elapsed.TotalMilliseconds;
            double Now() => clock.Elapsed.TotalMilliseconds - start;
            void Take()
            {
                reader.ReadExactly(chunk);
                for (int i = 0; i < chunk.Length; i += 2) heard.Add(BitConverter.ToInt16(chunk, i));
            }
            for (int taken = 0; Now() < feedMs; taken += 100)
            {
                while (Now() < taken + lagMs)
                {
                    Thread.Sleep(2);
                    if (swaps.TryPeek(out int at) && Now() >= at) { swaps.Dequeue(); pipe.SwapSystemSource(SystemAudioMode.AllAudio, null); }
                }
                Take();
            }
            foreach (var source in sources) source.StopRecording();
            for (int ms = 0; ms < lagMs + 500; ms += 100) Take();
            return heard.ToArray();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
