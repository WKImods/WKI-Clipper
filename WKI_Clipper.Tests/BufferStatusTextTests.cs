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
    [InlineData(LookbackLimit.RamLimit, "", "für die volle Länge braucht der Buffer die Festplatte (Einstellungen unter Video)")]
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

    private static DiskForecast Forecast(int effective, LookbackLimit reason, long bytes)
        => new(1800, 7 * GiB, 3 * GiB, "C:", true, new DiskDecision(effective, effective > 0, effective == 0, 7 * GiB, 4 * GiB),
            new LimitCause(reason, bytes, "C:"));

    [Fact]
    public void The_disk_limit_is_named_as_the_reason_not_the_drive()
    {
        string text = BufferStatusText.ForecastWarning(Forecast(900, LookbackLimit.DiskLimit, 8 * GiB))!;

        Assert.StartsWith("„Festplatten-Cache maximal“ (8", text);
        Assert.Contains("15 min", text);
        Assert.DoesNotContain("zu wenig Platz", text);
    }

    [Theory]
    [InlineData(900, "Der Rückblick ist auf 15 min begrenzt.")]
    [InlineData(0, "Der Buffer kann nicht starten.")]
    public void A_full_drive_is_named_as_the_reason(int effective, string consequence)
    {
        string text = BufferStatusText.ForecastWarning(Forecast(effective, LookbackLimit.DriveFull, 3 * GiB))!;

        Assert.StartsWith("Auf C: ist zu wenig Platz", text);
        Assert.Contains(consequence, text);
    }

    [Fact]
    public void A_length_that_fits_has_no_warning()
        => Assert.Null(BufferStatusText.ForecastWarning(
            new(300, GiB, 9 * GiB, "C:", true, new DiskDecision(300, false, false, GiB, 8 * GiB))));

    private static StorageDecision Memory(StorageReason reason, int seconds, bool shortened)
        => new(BufferStorageKind.Memory, reason, GiB, 2 * GiB, seconds, shortened);

    [Fact]
    public void The_memory_limit_is_named_with_its_value()
    {
        string text = BufferStatusText.MemoryWarning(Memory(StorageReason.MemoryChosen, 120, true))!;

        Assert.StartsWith("Das Arbeitsspeicher-Limit (2", text);
        Assert.Contains("2 min", text);
        Assert.DoesNotContain("Zu wenig", text);
    }

    [Fact]
    public void Too_little_free_memory_is_still_named_as_such()
        => Assert.StartsWith("Zu wenig Arbeitsspeicher",
            BufferStatusText.MemoryWarning(Memory(StorageReason.LowMemory, 120, true)));

    [Fact]
    public void Memory_instead_of_a_full_disk_names_the_disk_and_does_not_advise_what_is_already_chosen()
    {
        string text = BufferStatusText.MemoryWarning(Memory(StorageReason.DiskTooSmall, 120, true))!;

        Assert.StartsWith("Auf dem Pufferlaufwerk ist zu wenig Platz", text);
        Assert.Contains("hält 2 min.", text);
        Assert.Contains("„Festplatten-Cache maximal“ erhöhen", text);
        // Freed space alone changes nothing while the buffer runs.
        Assert.EndsWith("Platz schaffen und den Buffer aus- und wieder einschalten.", text);
        Assert.DoesNotContain("Automatisch", text);
        Assert.DoesNotContain("Nur Festplatte", text);
    }

    [Fact]
    public void A_memory_ring_that_fits_has_no_warning()
        => Assert.Null(BufferStatusText.MemoryWarning(Memory(StorageReason.MemoryChosen, 300, false)));

    [Fact]
    public void English_names_both_lengths()
    {
        using var _ = TestLanguage.English();

        Assert.StartsWith("Lookback 45 s, at most 1:30 min instead of 5 min: little free memory",
            BufferStatusText.Lookback(Status(90, 45, LookbackLimit.LowRam, GiB), 2));
    }
}
