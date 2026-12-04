using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class ClipActionsTests
{
    [Theory]
    [InlineData(1800, 60, 60)]
    [InlineData(30, 1800, 30)]
    [InlineData(60, 0, 0)]
    public void Explicit_actions_never_expand_the_available_ring(int requested, int available, int expected)
        => Assert.Equal(expected, ClipActions.ClampToCapacity(requested, available));

    [Fact]
    public void Action_lengths_do_not_change_capacity_or_game_profiles()
    {
        var settings = new AppSettings();
        settings.ReplayBuffer.DurationSeconds = 30;
        int before = EffectiveSettings.LongestClipSeconds(settings);
        settings.ReplayBuffer.ClipActionSeconds[HotkeyActions.SaveReplayLong] = 1800;
        Assert.Equal(before, EffectiveSettings.LongestClipSeconds(settings));
        Assert.Equal(1800, ClipActions.RequestedSeconds(settings, HotkeyActions.SaveReplayLong));
        Assert.Equal(0u, settings.Hotkeys[HotkeyActions.SaveReplayLong].Key);
    }
}
