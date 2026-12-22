using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>When a run counts as too slow for its frame rate, and how the pictures of a RAM segment are counted.</summary>
public sealed class FrameRateWatchTests
{
    private static readonly DateTime Start = new(2026, 12, 23, 20, 0, 0, DateTimeKind.Utc);

    /// <summary>Segments of five seconds each, one after another from <paramref name="from"/> on.</summary>
    private static List<SegmentPictures> Run(double from, params double[] fps)
        => fps.Select((f, i) => new SegmentPictures(Start.AddSeconds(from + 5 * (i + 1)), TimeSpan.FromSeconds(5), (int)Math.Round(f * 5))).ToList();

    [Fact]
    public void Three_slow_segments_in_a_row_are_reported_once_per_run()
    {
        var watch = new FrameRateWatch(60, Start);

        Assert.True(watch.ShouldReport(Run(60, 60, 20, 24, 28), out double measured));
        Assert.Equal(24, measured, 3);
        Assert.False(watch.ShouldReport(Run(90, 20, 20, 20), out _));

        Assert.True(new FrameRateWatch(60, Start).ShouldReport(Run(90, 20, 20, 20), out _));   // the next run may say it again
    }

    [Theory]
    [InlineData(20.0, 20.0)]              // not enough segments yet
    [InlineData(20.0, 60.0, 20.0)]
    [InlineData(20.0, 20.0, 20.0, 60.0)]      // it caught up again
    [InlineData(42.0, 42.0, 42.0)]          // exactly 70 %
    [InlineData(59.0, 58.0, 60.0)]
    public void Anything_else_is_not_reported(params double[] fps)
        => Assert.False(new FrameRateWatch(60, Start).ShouldReport(Run(60, fps), out _));

    [Fact]
    public void Segments_from_the_first_seconds_of_a_run_do_not_count()
    {
        // The first segment began 29 s after the start: only two of the three count.
        Assert.False(new FrameRateWatch(60, Start).ShouldReport(Run(29, 10, 10, 10), out _));
        Assert.True(new FrameRateWatch(60, Start).ShouldReport(Run(30, 10, 10, 10), out _));
    }

    [Fact]
    public void A_segment_without_a_length_is_not_judged()
        => Assert.False(new FrameRateWatch(60, Start).ShouldReport(
            Enumerable.Range(0, 3).Select(i => new SegmentPictures(Start.AddSeconds(60 + i), TimeSpan.Zero, 0)).ToList(), out _));

    [Fact]
    public void Amds_own_capture_is_never_judged()
    {
        Assert.Null(FrameRateWatch.For("amf", 60, Start));
        Assert.Equal(60, FrameRateWatch.For("dda", 60, Start)!.Fps);
        Assert.NotNull(FrameRateWatch.For("wgc", 60, Start));
    }

    [Theory]
    [InlineData("", 30)]
    [InlineData(",select='lt(mod(n\\,30)\\,18)'", 18)]
    public void The_ram_ring_knows_how_many_pictures_a_segment_holds(string holes, int perSecond)
    {
        var ffmpeg = FFmpegTestSupport.Find();
        if (ffmpeg is null) return;
        var path = Path.Combine(Path.GetTempPath(), "wki_rate_" + Guid.NewGuid().ToString("N") + ".ts");
        try
        {
            var (code, err) = FfRun.Run(ffmpeg,
                $"-hide_banner -loglevel error -f lavfi -i \"testsrc2=s=160x90:r=30{holes}\" -f lavfi -i sine=f=1000:r=48000 -t 6 " +
                "-map 0:v -map 1:a -c:v libx264 -preset ultrafast -bf 2 " +
                KeyframePolicy.EncoderArgs("libx264", 30, 1, KeyframeMode.ForcedAtSegmentBoundary) +
                $" -c:a aac -f mpegts -pes_payload_size 0 -y \"{path}\"");
            Assert.True(code == 0, err);

            using var store = new MemorySegmentStore(64L << 20);
            TsFootage.Feed(store.OpenWriter(0), File.ReadAllBytes(path), new[] { 1, 187, 4096, 100_000 });   // also split packets

            var segments = store.Snapshot();
            Assert.True(segments.Count >= 5, $"only {segments.Count} segments");
            Assert.All(segments.Take(5), s => Assert.Equal(perSecond, s.Pictures));
        }
        finally { File.Delete(path); }
    }
}
