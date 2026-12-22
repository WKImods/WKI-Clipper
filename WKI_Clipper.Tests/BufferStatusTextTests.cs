using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

[Collection("Language")]
public sealed class BufferStatusTextTests
{
    private const long GiB = 1L << 30;

    private static BufferStatus Status(int possible, int filled, LookbackLimit reason = LookbackLimit.None,
        long bytes = 0, string drive = "", bool running = true)
        => new(running, 300, possible, filled, reason, bytes, drive);

    [Fact]
    public void A_filling_buffer_says_how_far_it_is()
        => Assert.Equal("Rückblick 40 s von 5 min, füllt sich noch", BufferStatusText.Lookback(Status(300, 40), 2));

    [Theory]
    [InlineData(300)]
    [InlineData(298)]   // the segment still open is not counted
    public void A_full_buffer_shows_only_the_length(int filled)
        => Assert.Equal("Rückblick 5 min", BufferStatusText.Lookback(Status(300, filled), 2));

    [Theory]
    [InlineData(LookbackLimit.LowRam, "", "wenig Arbeitsspeicher frei, wird von selbst wieder länger")]
    [InlineData(LookbackLimit.DriveFull, "C:", "auf C: ist zu wenig Platz, wird wieder länger, sobald Platz frei ist")]
    [InlineData(LookbackLimit.DiskLimit, "C:", "durch „Festplatten-Cache maximal“ (2")]
    [InlineData(LookbackLimit.RamLimit, "", "„Automatisch“ oder „Nur Festplatte“")]
    public void A_shortened_buffer_names_both_lengths_and_the_reason(LookbackLimit reason, string drive, string expected)
    {
        string text = BufferStatusText.Lookback(Status(90, 45, reason, 2 * GiB, drive), 2);

        Assert.StartsWith("Rückblick 45 s, höchstens 1:30 min statt 5 min: ", text);
        Assert.Contains(expected, text);
    }

    [Fact]
    public void A_buffer_that_could_not_start_says_why()
        => Assert.Contains("auf D: ist zu wenig Platz",
            BufferStatusText.Stopped(Status(0, 0, LookbackLimit.DriveFull, GiB, "D:", running: false)));

    [Fact]
    public void A_buffer_that_is_just_off_gives_no_reason()
        => Assert.Null(BufferStatusText.Stopped(Status(300, 0, running: false)));

    [Fact]
    public void English_names_both_lengths()
    {
        using var _ = TestLanguage.English();

        Assert.StartsWith("Lookback 45 s, at most 1:30 min instead of 5 min: low free memory",
            BufferStatusText.Lookback(Status(90, 45, LookbackLimit.LowRam, GiB), 2));
    }
}
