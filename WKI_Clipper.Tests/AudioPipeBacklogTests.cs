using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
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
/// The real writer loop against a reader that stays a second behind - ffmpeg holds the audio back like that while its video lags.
/// The backlog in the source buffer is then exactly what the stream still owes: nothing of it may be thrown away and replaced by
/// silence. Every millisecond of the sources carries its own number, so the tests count what arrived instead of measuring times;
/// a busy machine only makes the reader later, never the result different.
/// </summary>
public sealed class AudioPipeBacklogTests(ITestOutputHelper output)
{
    private const int LagMs = 1000;
    private const int FeedMs = 3000;

    [Fact]
    public async Task System_sound_survives_a_reader_that_lags()
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, mic: null, new NumberedCapture(clock, channel: 0));
        AssertComplete("system", heard, channel: 0);
    }

    [Fact]
    public async Task The_microphone_alone_survives_a_reader_that_lags()
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, new NumberedCapture(clock, channel: 1));
        AssertComplete("microphone", heard, channel: 1);
    }

    [Fact]
    public async Task The_microphone_survives_while_the_system_is_silent()
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, new NumberedCapture(clock, channel: 1), new NumberedCapture(clock, channel: 0, idle: true));
        AssertComplete("microphone", heard, channel: 1);
    }

    [Fact]
    public async Task Both_sources_survive_together()
    {
        var clock = Stopwatch.StartNew();
        var heard = await RunAsync(clock, new NumberedCapture(clock, channel: 1), new NumberedCapture(clock, channel: 0));
        AssertComplete("system", heard, channel: 0);
        AssertComplete("microphone", heard, channel: 1);
    }

    [Fact]
    public async Task After_a_stall_longer_than_the_buffer_the_sound_is_back_in_its_place()
    {
        var clock = Stopwatch.StartNew();
        using var pipe = Start(null, new NumberedCapture(clock, channel: 0));
        using var reader = AudioPipeTestReader.Connect(pipe);
        double start = clock.Elapsed.TotalMilliseconds;
        var heard = await Task.Factory.StartNew(() =>
        {
            var samples = new List<short>();
            var chunk = new byte[10 * 192];
            while (samples.Count < 96 * 1000) Read(reader, chunk, samples);
            Thread.Sleep(7000);   // the buffer holds 5 s, the rest is lost
            // Catch up with real time first, a busy machine takes longer for that. Two seconds later everything is settled.
            while (samples.Count / 96 < clock.Elapsed.TotalMilliseconds - start - 150) Read(reader, chunk, samples);
            for (int ms = 0; ms < 2000; ms += 10) Read(reader, chunk, samples);
            return samples.ToArray();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        int Offset(int ms) => heard[ms * 96] - ms;
        int before = Offset(900);
        var after = Enumerable.Range(heard.Length / 96 - 1400, 1400).Where(ms => heard[ms * 96] != 0).Select(Offset).ToArray();
        output.WriteLine($"offset before {before} ms, after {after.DefaultIfEmpty().Min()} to {after.DefaultIfEmpty().Max()} ms, {after.Length} of 1400 ms sound");
        Assert.True(after.Length > 1200, $"only {after.Length} of 1400 ms have sound after the stall");
        Assert.All(after, offset => Assert.InRange(offset - before, -500, 500));
    }

    /// <summary>At most a tenth missing or silent; cutting a backlog that is owed loses a third and more.</summary>
    private void AssertComplete(string source, short[] heard, int channel)
    {
        var (missing, silent, span) = Count(heard, channel);
        output.WriteLine($"{source}: {span} ms sent, {missing} ms missing, {silent} ms of silence in between");
        Assert.True(span > FeedMs * 3 / 4, $"{source}: only {span} ms of the source arrived at all");
        Assert.True(missing <= span / 10, $"{source}: {missing} of {span} ms missing");
        Assert.True(silent <= span / 10, $"{source}: {silent} ms of silence within {span} ms of sound");
    }

    private static (int Missing, int Silent, int Span) Count(short[] heard, int channel)
    {
        var numbers = new HashSet<short>();
        int first = -1, last = -1, silentFrames = 0, pending = 0;
        for (int i = channel; i < heard.Length; i += 2)
        {
            if (heard[i] == 0) { if (first >= 0) pending++; continue; }
            if (first < 0) first = heard[i];
            last = heard[i];
            numbers.Add(heard[i]);
            silentFrames += pending;
            pending = 0;
        }
        int span = first < 0 ? 0 : last - first + 1;
        return (span - numbers.Count, silentFrames / 48, span);
    }

    private static AudioPipeService Start(NumberedCapture? mic, params NumberedCapture[] system)
    {
        var settings = new AppSettings();
        settings.Audio.RecordMicrophone = mic is not null;
        settings.Audio.MicVolume = settings.Audio.SystemVolume = 1;
        var next = new Queue<NumberedCapture>(system);
        var pipe = new AudioPipeService(settings, system.Length > 0 ? SystemAudioMode.AllAudio : SystemAudioMode.None)
        {
            CaptureFactory = microphone => microphone ? mic! : next.Dequeue()
        };
        Assert.True(pipe.Start(), pipe.LastError);
        return pipe;
    }

    private static async Task<short[]> RunAsync(Stopwatch clock, NumberedCapture? mic, params NumberedCapture[] system)
    {
        using var pipe = Start(mic, system);
        using var reader = AudioPipeTestReader.Connect(pipe);
        return await Task.Factory.StartNew(() =>
        {
            var heard = new List<short>();
            var chunk = new byte[256 * 192];   // 256 ms, what ffmpeg takes at once while it holds the audio back
            double start = clock.Elapsed.TotalMilliseconds;
            for (int taken = 0; clock.Elapsed.TotalMilliseconds - start < FeedMs; taken += 256)
            {
                while (clock.Elapsed.TotalMilliseconds - start < taken + LagMs) Thread.Sleep(5);
                Read(reader, chunk, heard);
            }
            // The sources end; whatever they delivered must still come out.
            var sources = system.Append(mic).Where(s => s is not null).ToArray();
            foreach (var source in sources) source!.StopRecording();
            int rest = LagMs + FeedMs;
            for (int read = 0; read < rest; read += 256) Read(reader, chunk, heard);
            return heard.ToArray();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void Read(NamedPipeClientStream reader, byte[] chunk, List<short> heard)
    {
        reader.ReadExactly(chunk);
        for (int i = 0; i < chunk.Length; i += 2) heard.Add(BitConverter.ToInt16(chunk, i));
    }
}
