using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// The pictures of a captured window go through a pipe. They used to be raw pictures that ffmpeg counted: 60 of them were one
/// second, no matter how long the pump took. Next to a game that takes the CPU the pump managed 11 per second, and the picture
/// ran ever further behind the sound. Every picture carries its own time now.
/// </summary>
public sealed class VideoPipeTimesTests
{
    private const int W = 64, H = 36, HeaderBytes = 32, PictureHeaderBytes = 12;

    /// <summary>What the pump wrote: the slot of each picture and the first four bytes of the picture.</summary>
    private static List<(long Slot, int Mark)> Read(VideoPipeService pipe, TimeSpan time, int msPerPicture, out byte[] header)
    {
        using var reader = new NamedPipeClientStream(".", pipe.FFmpegInputArgs.Split(@"\\.\pipe\")[1].TrimEnd('"'), PipeDirection.In);
        reader.Connect(10_000);
        var clock = Stopwatch.StartNew();
        reader.ReadExactly(header = new byte[HeaderBytes]);
        var pictures = new List<(long, int)>();
        var picture = new byte[PictureHeaderBytes + W * H * 4];
        while (clock.Elapsed < time)
        {
            reader.ReadExactly(picture);
            Assert.Equal(W * H * 4, BinaryPrimitives.ReadInt32LittleEndian(picture));
            pictures.Add((BinaryPrimitives.ReadInt64LittleEndian(picture.AsSpan(4)),
                BinaryPrimitives.ReadInt32LittleEndian(picture.AsSpan(PictureHeaderBytes))));
            if (msPerPicture > 0) Thread.Sleep(msPerPicture);
        }
        return pictures;
    }

    /// <summary>A pump whose pictures carry the millisecond they were taken at.</summary>
    private static VideoPipeService Pump(int fps, Stopwatch clock, Func<bool>? delivers = null, int msPerPicture = 0)
    {
        var pipe = new VideoPipeService(W, H, fps, picture =>
        {
            if (msPerPicture > 0) Thread.Sleep(msPerPicture);
            if (delivers?.Invoke() == false) return false;
            BinaryPrimitives.WriteInt32LittleEndian(picture, (int)clock.ElapsedMilliseconds);
            return true;
        });
        pipe.Start();
        return pipe;
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    public void The_stream_says_its_size_and_the_set_frame_rate(int fps)
    {
        using var pipe = Pump(fps, Stopwatch.StartNew());
        Read(pipe, TimeSpan.Zero, 0, out var header);
        Assert.Equal("DKIF", Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal("BGRA", Encoding.ASCII.GetString(header, 8, 4));
        Assert.Equal((W, H), (BitConverter.ToUInt16(header, 12), BitConverter.ToUInt16(header, 14)));
        Assert.Equal((fps, 1), (BitConverter.ToInt32(header, 16), BitConverter.ToInt32(header, 20)));
    }

    [Theory]
    [InlineData(0, 1)]        // early: the next slot, the pump waits for it
    [InlineData(100, 1)]      // slot 1 is due after 16.7 ms: 83 ms late, more than an ordinary hiccup
    [InlineData(60, 1)]
    [InlineData(1000, 1)]
    [InlineData(16, 100)]     // far ahead of the time: still never the same slot twice
    public void The_next_slot_only_leaves_the_row_when_the_pump_is_really_behind(int elapsedMs, long due)
    {
        long slot = VideoPipeService.NextSlot(due, TimeSpan.FromMilliseconds(elapsedMs), 60);
        bool behind = elapsedMs - due * 1000.0 / 60 > 50;
        Assert.Equal(behind ? elapsedMs * 60 / 1000 : due, slot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(240)]
    public void Slots_always_rise(int fps)
    {
        var random = new Random(fps);
        long due = 0;
        double ms = 0;
        for (int i = 0; i < 5000; i++)
        {
            ms += random.Next(20) == 0 ? random.Next(3000) : random.NextDouble() * 2000 / fps;
            long slot = VideoPipeService.NextSlot(due, TimeSpan.FromMilliseconds(ms), fps);
            Assert.True(slot >= due, $"{slot} after {due - 1}");
            Assert.True(ms - slot * 1000.0 / fps <= Math.Max(50, 1000.0 / fps) + 0.001, $"slot {slot} is still behind at {ms} ms");
            due = slot + 1;
        }
    }

    [Theory]
    [InlineData(false)]   // the encoder takes the pictures slowly
    [InlineData(true)]    // the capture hands them out slowly
    public void A_slow_pump_still_gives_each_picture_the_time_it_was_taken_at(bool slowSource)
    {
        var clock = Stopwatch.StartNew();
        using var pipe = Pump(60, clock, msPerPicture: slowSource ? 100 : 0);
        var pictures = Read(pipe, TimeSpan.FromSeconds(3), slowSource ? 0 : 100, out _);

        // The pipe itself holds a few of these tiny pictures, so the times are compared among each other.
        var (firstSlot, firstMark) = pictures[0];
        Assert.All(pictures.Zip(pictures.Skip(1)), p => Assert.True(p.Second.Slot > p.First.Slot));
        Assert.All(pictures, p => Assert.InRange((p.Slot - firstSlot) * 1000.0 / 60 - (p.Mark - firstMark), -250, 250));
    }

    [Fact]
    public void A_still_window_repeats_its_last_picture_without_a_hole()
    {
        var clock = Stopwatch.StartNew();
        using var pipe = Pump(60, clock, delivers: () => clock.ElapsedMilliseconds < 500);
        var pictures = Read(pipe, TimeSpan.FromSeconds(4), 0, out _);

        Assert.All(pictures.Zip(pictures.Skip(1)), p => Assert.True(p.Second.Slot > p.First.Slot));
        var still = pictures.Where(p => p.Slot > 60).ToList();
        Assert.Single(still.Select(p => p.Mark).Distinct());
        // A busy machine may cost a few slots, a source without news none.
        Assert.True(still.Count > 0.7 * 60 * 2.5, $"{still.Count} pictures in 3 s");
        Assert.True(still.Zip(still.Skip(1)).Max(p => p.Second.Slot - p.First.Slot) < 60);
    }

    [Theory]
    [InlineData(641, 361)]
    [InlineData(5120, 98)]
    [InlineData(66, 4320)]
    [InlineData(5121, 1441)]
    public void Every_byte_of_a_picture_arrives(int width, int height)
    {
        if (FFmpegTestSupport.Find() is not { } ffmpeg) return;
        var noise = new byte[width * height * 4];
        new Random(width).NextBytes(noise);
        using var pipe = new VideoPipeService(width, height, 60, picture => { noise.CopyTo(picture, 0); return true; });
        pipe.Start();
        var file = Path.Combine(Path.GetTempPath(), "wki_pipe_" + Guid.NewGuid().ToString("N") + ".raw");
        try
        {
            var (code, err) = FfRun.Run(ffmpeg, "-hide_banner -loglevel error -fflags +nobuffer+flush_packets -flags low_delay " +
                pipe.FFmpegInputArgs + $" -frames:v 1 -pix_fmt bgra -f rawvideo \"{file}\"", 60);
            Assert.True(code == 0, err);
            Assert.True(noise.AsSpan().SequenceEqual(File.ReadAllBytes(file)), "the picture changed on its way");
        }
        finally { File.Delete(file); }
    }

    // ffmpeg looks into the first pictures to find out about a stream. They must not decide its frame rate: AMF hands out the
    // bit rate by it, and the first seconds next to a loading game are slow.
    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    public void The_encoder_gets_the_set_frame_rate_even_when_the_pump_starts_slowly(int fps)
    {
        if (FFmpegTestSupport.Find() is not { } ffmpeg) return;
        var clock = Stopwatch.StartNew();
        int taken = 0;
        using var pipe = Pump(fps, clock, delivers: () => { taken++; return true; }, msPerPicture: 70);
        var (code, err) = FfRun.Run(ffmpeg, "-hide_banner -loglevel info -fflags +nobuffer+flush_packets -flags low_delay " +
            pipe.FFmpegInputArgs + " -frames:v 5 -fps_mode vfr -c:v libx264 -preset ultrafast -f null -", 60);
        Assert.True(code == 0, err);
        Assert.Equal(fps.ToString(CultureInfo.InvariantCulture), Regex.Match(err, @"Stream #0:0: Video: h264.*?([\d.]+k?) fps").Groups[1].Value);
        Assert.True(taken < 12, $"ffmpeg looked at {taken} pictures to encode 5");   // some wait in the pipe and in ffmpeg's queue
    }

    // How a recording ends when the window is gone: the pump stops wherever it is, here with a picture half written.
    [Fact]
    public async Task A_pipe_that_breaks_within_a_picture_leaves_a_playable_file()
    {
        if (FFmpegTestSupport.Find() is not { } ffmpeg) return;
        const int width = 2560, height = 1440;   // 14 MB, the pipe holds 4
        int taken = 0;
        using var pipe = new VideoPipeService(width, height, 60, _ => { Interlocked.Increment(ref taken); return true; });
        pipe.Start();
        var settings = new AppSettings();
        settings.Video.Codec = "libx264";
        settings.Video.Framerate = 60;
        settings.Video.Resolution = ResolutionPreset.Native;
        var file = Path.Combine(Path.GetTempPath(), "wki_pipe_" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            var recording = Task.Run(() => FfRun.Run(ffmpeg,
                FFmpegCommandBuilder.Build(settings, file, segmentOutput: false, videoInputArgs: pipe.FFmpegInputArgs), 60));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref taken) >= 30, 30_000), "ffmpeg took no pictures");
            pipe.Dispose();

            var (code, err) = await recording;
            Assert.True(code == 0, err);
            (code, err) = FfRun.Run(ffmpeg, $"-hide_banner -v error -i \"{file}\" -f null -");
            Assert.True(code == 0 && err.Trim().Length == 0, err);
            Assert.True(Mp4Duration.TryReadConcatDuration(file, out var length) && length.TotalSeconds > 0.2, $"{length}");
        }
        finally { File.Delete(file); }
    }

    // av_gettime, the clock behind -use_wallclock_as_timestamps, is the time of day: a correction of the system clock would
    // freeze the picture or tear a hole, and leave it beside the sound for the rest of the recording.
    [Fact]
    public void The_times_do_not_come_from_the_time_of_day()
    {
        using var pipe = new VideoPipeService(W, H, 60, _ => true);
        Assert.DoesNotContain("wallclock", pipe.FFmpegInputArgs);
        Assert.Contains("-f ivf", pipe.FFmpegInputArgs);
    }
}
