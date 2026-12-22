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

    [Theory]
    [InlineData(0x20, "Leertaste", "Space")]
    [InlineData(0x21, "Bild auf", "Page Up")]
    [InlineData(0x22, "Bild ab", "Page Down")]
    [InlineData(0x23, "Ende", "End")]
    [InlineData(0x24, "Pos1", "Home")]
    [InlineData(0x2D, "Einfg", "Insert")]
    [InlineData(0x2E, "Entf", "Delete")]
    [InlineData(0x2C, "Druck", "Print Screen")]
    [InlineData(0x13, "Pause", "Pause")]
    [InlineData(0x91, "Rollen", "Scroll Lock")]
    [InlineData(0x7B, "F12", "F12")]
    [InlineData(0x7C, "F13", "F13")]
    [InlineData(0x87, "F24", "F24")]
    // These two and the arrows are worded differently in the AutoClicker tab and stay as they were.
    [InlineData(0x0D, "Enter", "Enter")]
    [InlineData(0x08, "Backspace", "Backspace")]
    [InlineData(0x26, "↑", "↑")]
    public void Common_keys_have_a_name_in_both_languages(uint key, string german, string english)
    {
        Assert.Equal(german, Hint(HotkeyModifier.None, key));
        using var _ = TestLanguage.English();
        Assert.Equal(english, Hint(HotkeyModifier.None, key));
    }

    [Theory]
    [InlineData(0xBA)] [InlineData(0xBB)] [InlineData(0xBC)] [InlineData(0xBD)] [InlineData(0xBE)] [InlineData(0xBF)] [InlineData(0xC0)]
    [InlineData(0xDB)] [InlineData(0xDC)] [InlineData(0xDD)] [InlineData(0xDE)] [InlineData(0xE2)]
    public void Character_keys_have_the_names_of_the_autoclicker_tab_whatever_the_keyboard_layout(uint key)
    {
        var hint = Hint(HotkeyModifier.None, key);

        Assert.Equal(WKI_Clipper.Services.AutoClicker.ClickerHotkey.KeyName((int)key), hint);
        Assert.Equal(1, hint.Length);
    }

    [Fact]
    public void A_rare_key_still_shows_its_code()
        => Assert.Equal("VK_0xE8", Hint(HotkeyModifier.None, 0xE8));

    [Fact]
    public void A_numpad_digit_is_told_apart_from_the_digit_row()
    {
        Assert.Equal("Num 1", Hint(HotkeyModifier.None, 0x61));
        Assert.Equal("1", Hint(HotkeyModifier.None, 0x31));
    }
}
