using System;
using System.Globalization;
using System.Threading;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// What the audio writer tells the log. A line every five seconds and one per trim filled it with 30,000 lines a day and pushed out
/// what mattered; how far ffmpeg was behind was not in there at all.
/// </summary>
public sealed class AudioPipeReportTests
{
    public AudioPipeReportTests() => Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

    [Fact]
    public void The_throughput_is_logged_once_a_minute()
        => Assert.Equal(TimeSpan.FromSeconds(60), AudioPipeReport.Interval);

    [Fact]
    public void Only_the_first_trim_is_logged_at_once()
    {
        var report = new AudioPipeReport();
        Assert.Equal("Audio drift trimmed: sys buffer was 310 ms, dropped 230 ms", report.Trimmed("sys", 310, 230));
        Assert.Null(report.Trimmed("sys", 250, 170));
        Assert.Null(report.Trimmed("mic", 200, 120));

        report.Line(TimeSpan.FromSeconds(60), 0, 0, 0);
        Assert.Null(report.Trimmed("sys", 250, 170));   // a new minute is no new first trim
    }

    [Fact]
    public void The_line_sums_up_the_trims_and_names_the_largest_backlog_of_its_minute()
    {
        var report = new AudioPipeReport();
        report.Trimmed("sys", 310, 230);
        report.Trimmed("sys", 250, 170);
        report.Trimmed("mic", 200, 120);
        report.Behind(48 * 40);
        report.Behind(48 * 1290);
        report.Behind(48 * 15);
        report.Silence(48 * 6000);

        string line = report.Line(TimeSpan.FromSeconds(60), sysBytes: 60L * 768_000, micBytes: 0, outBytes: 60L * 192_000);

        Assert.Equal("Audio throughput  ·  sys 750.0 KB/s  ·  mic 0.0 KB/s  ·  out 187.5 KB/s  ·  silence 100 ms/s" +
                     "  ·  max behind 1290 ms  ·  trimmed 3x, 520 ms", line);
    }

    [Fact]
    public void A_quiet_minute_has_neither_and_starts_from_zero()
    {
        var report = new AudioPipeReport();
        report.Trimmed("sys", 310, 230);
        report.Behind(48 * 1290);
        report.Silence(480);
        report.Line(TimeSpan.FromSeconds(60), 0, 0, 0);
        report.Behind(-480);   // ahead of the clock

        Assert.Equal("Audio throughput  ·  sys 0.0 KB/s  ·  mic 0.0 KB/s  ·  out 187.5 KB/s  ·  max behind 0 ms",
            report.Line(TimeSpan.FromSeconds(60), 0, 0, 60L * 192_000));
    }
}
