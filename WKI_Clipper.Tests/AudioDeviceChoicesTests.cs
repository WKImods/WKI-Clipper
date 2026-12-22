using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>The device list of the Audio tab: a saved device that is gone must not look like the first one.</summary>
[Collection("Language")]
public sealed class AudioDeviceChoicesTests
{
    private static readonly AudioDeviceInfo[] Devices =
    {
        new("{0.0.1.00000000}.{a}", "Webcam", AudioDeviceKind.Capture),
        new("{0.0.1.00000000}.{b}", "Headset", AudioDeviceKind.Capture)
    };

    [Theory]
    [InlineData("Headset", 1)]
    [InlineData("{0.0.1.00000000}.{b}", 1)]
    [InlineData("default", 0)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void A_present_or_unset_device_adds_no_entry(string? saved, int selected)
    {
        var choices = AudioDeviceChoices.Build(Devices, AudioDeviceKind.Capture, saved);

        Assert.Equal(2, choices.Items.Count);
        Assert.Equal(selected, choices.Selected);
        Assert.Null(choices.MissingId);
    }

    [Theory]
    [InlineData("Headset", "Headset")]
    [InlineData("{0.0.1.00000000}.{b}", "Headset")]
    [InlineData("Studio Mic", null)]
    [InlineData("default", null)]
    [InlineData(null, null)]
    public void The_saved_device_is_found_by_id_or_name_like_the_recording_does(string? saved, string? expected)
        => Assert.Equal(expected, AudioDeviceChoices.Saved(Devices, saved)?.Name);

    [Fact]
    public void A_missing_device_is_listed_and_selected_and_keeps_its_saved_value()
    {
        var choices = AudioDeviceChoices.Build(Devices, AudioDeviceKind.Capture, "Studio Mic");

        Assert.Equal(3, choices.Items.Count);
        Assert.Equal(2, choices.Selected);
        Assert.Equal("Studio Mic", choices.MissingId);
        Assert.Equal("Studio Mic", choices.Items[2].Id);
        Assert.Equal("Studio Mic (nicht verbunden, Windows-Standard wird genutzt)", choices.Items[2].Name);
    }

    [Fact]
    public void A_missing_device_saved_by_id_is_not_shown_as_an_id()
    {
        using var _ = TestLanguage.English();

        var choices = AudioDeviceChoices.Build(System.Array.Empty<AudioDeviceInfo>(), AudioDeviceKind.Render, "{0.0.0.00000000}.{c}");

        Assert.Equal("Saved device (not connected, Windows default is used)", Assert.Single(choices.Items).Name);
        Assert.Equal(0, choices.Selected);
    }
}
