using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>A hotkey another program holds already: one message, with the names and keys the user knows from the settings.</summary>
[Collection("Language")]
public class HotkeyConflictTests
{
    private static readonly HotkeyConflict SaveOnF9 = new(HotkeyActions.SaveReplay, HotkeyModifier.None, 0x78);
    private static readonly HotkeyConflict BufferOnCtrlF10 = new(HotkeyActions.ToggleBuffer, HotkeyModifier.Control, 0x79);

    [Fact]
    public void All_conflicts_are_in_one_text_with_readable_names_and_keys()
    {
        var settings = new AppSettings();
        settings.Streaming.Buttons.Add(new StreamButtonConfig { Slot = 2, Label = "Szene Spiel" });

        var text = HotkeyConflicts.Describe(settings, new[]
        {
            SaveOnF9, BufferOnCtrlF10, new HotkeyConflict(HotkeyService.StreamButtonPrefix + "2", HotkeyModifier.Alt, 0x31)
        });

        Assert.Equal("Schon belegt und deshalb ohne Wirkung:\n"
                     + "F9: Letzte Sekunden speichern\n"
                     + "Strg + F10: Replay-Buffer pause/resume\n"
                     + "Alt + 1: Streaming-Button \"Szene Spiel\"", text);
    }

    [Fact]
    public void The_text_follows_the_language()
    {
        using var _ = TestLanguage.English();

        Assert.Equal("Already taken, so they do nothing:\nF9: Save last seconds\nCtrl + F10: Replay buffer pause/resume",
            HotkeyConflicts.Describe(new AppSettings(), new[] { SaveOnF9, BufferOnCtrlF10 }));
    }

    [Fact]
    public void A_collision_names_the_action_the_way_the_hotkey_page_does()
    {
        var settings = new AppSettings();
        var f9 = new HotkeyBinding { Modifiers = HotkeyModifier.None, Key = 0x78 };

        Assert.Equal("Clipper-Aktion \"Letzte Sekunden speichern\"", HotkeyService.FindCollision(settings, f9));
        using var _ = TestLanguage.English();
        Assert.Equal("clipper action \"Save last seconds\"", HotkeyService.FindCollision(settings, f9));
    }

    [Fact]
    public void Every_action_that_can_have_a_hotkey_has_a_name_of_its_own()
    {
        var actions = typeof(HotkeyActions).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();

        var names = actions.Select(HotkeyNames.Of).ToList();

        Assert.DoesNotContain(null, names);
        Assert.Equal(actions.Count, names.Distinct().Count());
        Assert.Equal(actions.OrderBy(a => a), HotkeyNames.All.Select(n => n.Action).OrderBy(a => a));
        Assert.Null(HotkeyNames.Of("SomethingElse"));
    }

    [Fact]
    public void A_known_conflict_is_not_reported_again_after_a_recorder_closed_but_a_new_one_is()
    {
        var none = Array.Empty<HotkeyConflict>();
        var before = new List<HotkeyConflict> { SaveOnF9 };

        Assert.False(HotkeyConflicts.IsNews(before, none, settingsChanged: true));
        Assert.False(HotkeyConflicts.IsNews(before, new[] { SaveOnF9 }, settingsChanged: false));
        Assert.True(HotkeyConflicts.IsNews(before, new[] { SaveOnF9, BufferOnCtrlF10 }, settingsChanged: false));
        Assert.True(HotkeyConflicts.IsNews(none, new[] { SaveOnF9 }, settingsChanged: false));
        Assert.True(HotkeyConflicts.IsNews(before, new[] { SaveOnF9 }, settingsChanged: true));   // the user chose the taken key again
    }
}
