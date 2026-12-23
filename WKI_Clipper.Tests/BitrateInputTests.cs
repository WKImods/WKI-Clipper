using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;
using CaptureSource = WKI_Clipper.Services.CaptureSource;

namespace WKI_Clipper.Tests;

/// <summary>The manual bitrate field and the hint under the quality picker on the video page.</summary>
[Collection("Language")]
public sealed class BitrateInputTests
{
    [Theory]
    [InlineData("25000000", 25_000_000, false)]
    [InlineData(" 25 000_000 ", 25_000_000, false)]
    [InlineData("25", 100_000, true)]
    [InlineData("-5", 100_000, true)]
    [InlineData("99999999999", 500_000_000, true)]
    public void Numbers_are_clamped_to_the_limits_of_the_normalization(string text, int expected, bool clamped)
    {
        Assert.True(BitrateInput.TryParse(text, out int bps, out bool wasClamped));
        Assert.Equal(expected, bps);
        Assert.Equal(clamped, wasClamped);
    }

    [Theory]
    [InlineData("")]
    [InlineData("25 Mbps")]
    [InlineData("abc")]
    [InlineData(null)]
    public void Text_that_is_no_number_is_refused(string? text)
        => Assert.False(BitrateInput.TryParse(text, out _, out _));

    [Fact]
    public void The_limits_are_the_ones_a_loaded_file_is_held_to()
    {
        var s = new AppSettings();
        s.Video.Bitrate = 1;
        SettingsNormalization.Ensure(s);
        BitrateInput.TryParse("1", out int low, out _);
        Assert.Equal(s.Video.Bitrate, low);

        s.Video.Bitrate = int.MaxValue;
        SettingsNormalization.Ensure(s);
        BitrateInput.TryParse(int.MaxValue.ToString(), out int high, out _);
        Assert.Equal(s.Video.Bitrate, high);
    }

    [Theory]
    [InlineData(1920, 1080, 15)]
    [InlineData(2560, 1440, 25)]
    [InlineData(3440, 1440, 33)]
    [InlineData(3840, 2160, 55)]
    public void The_native_hint_names_the_bitrate_of_the_recorded_monitor(int width, int height, int mbps)
    {
        var source = new CaptureSource("d", @"\\.\DISPLAY1", 0, 0, 0, null, width, height, "monitor", default!);

        string hint = BitrateInput.Hint(new AppSettings(), source, clamped: false);

        Assert.Contains($"{mbps} Mbps", hint);
        Assert.Contains("Monitorgröße", hint);
    }

    [Theory]
    [InlineData(100_000, "0,1", "0.1")]
    [InlineData(999_999, "0,9", "0.9")]
    [InlineData(1_000_000, "1", "1")]
    public void A_bitrate_below_one_mbps_is_not_shown_as_zero(int bps, string german, string english)
    {
        var s = new AppSettings();
        s.Video.Quality = QualityPreset.Custom;
        s.Video.Bitrate = bps;

        Assert.Equal($"Manuell: {german} Mbps", BitrateInput.Hint(s, null, clamped: false));
        using var _ = TestLanguage.English();
        Assert.Equal($"Manual: {english} Mbps", BitrateInput.Hint(s, null, clamped: false));
    }

    [Fact]
    public void A_clamped_manual_value_names_the_allowed_range_in_both_languages()
    {
        var s = new AppSettings();
        s.Video.Quality = QualityPreset.Custom;
        s.Video.Bitrate = 100_000;

        Assert.Contains("100000 bis 500000000 bps", BitrateInput.Hint(s, null, clamped: true));
        Assert.DoesNotContain("100000 bis", BitrateInput.Hint(s, null, clamped: false));
        using var _ = TestLanguage.English();
        Assert.Contains("100000 to 500000000 bps", BitrateInput.Hint(s, null, clamped: true));
    }
}
