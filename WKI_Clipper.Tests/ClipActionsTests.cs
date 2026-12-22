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

/// <summary>The keys on the capture page's buttons read like on the hotkey page, not like in the log.</summary>
[Collection("Language")]
public sealed class BindingHintTests
{
    private static string Hint(HotkeyModifier modifiers, uint key)
    {
        var settings = new AppSettings();
        settings.Hotkeys[HotkeyActions.SaveReplay] = new HotkeyBinding { Modifiers = modifiers, Key = key };
        return ClipActions.BindingHint(settings, HotkeyActions.SaveReplay);
    }

    [Fact]
    public void Modifiers_are_named_in_the_language_of_the_app()
    {
        Assert.Equal("F9", Hint(HotkeyModifier.None, 0x78));
        Assert.Equal("Strg + Alt + G", Hint(HotkeyModifier.Control | HotkeyModifier.Alt, 0x47));
        Assert.Equal("unbelegt", Hint(HotkeyModifier.None, 0));
        using var _ = TestLanguage.English();
        Assert.Equal("Ctrl + F9", Hint(HotkeyModifier.Control, 0x78));
        Assert.Equal("unbound", Hint(HotkeyModifier.None, 0));
    }

    [Theory]
    [InlineData(0x60)] [InlineData(0x61)] [InlineData(0x69)]
    [InlineData(0x6A)] [InlineData(0x6B)] [InlineData(0x6D)] [InlineData(0x6E)] [InlineData(0x6F)]
    public void Numpad_keys_have_the_names_of_the_autoclicker_tab(uint key)
        => Assert.Equal(WKI_Clipper.Services.AutoClicker.ClickerHotkey.KeyName((int)key), Hint(HotkeyModifier.None, key));

    [Fact]
    public void A_numpad_digit_is_told_apart_from_the_digit_row()
    {
        Assert.Equal("Num 1", Hint(HotkeyModifier.None, 0x61));
        Assert.Equal("1", Hint(HotkeyModifier.None, 0x31));
    }
}
