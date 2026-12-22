using WKI_Clipper.Models;
using WKI_Clipper.Services;
using WKI_Clipper.Views;
using Xunit;

namespace WKI_Clipper.Tests;

public sealed class GalleryEmptyHintTests
{
    [Fact]
    public void The_hint_names_the_keys_the_user_has_bound()
    {
        var settings = new AppSettings();
        settings.Hotkeys[HotkeyActions.SaveReplay] = new HotkeyBinding { Key = 0x75 };   // F6
        settings.Hotkeys[HotkeyActions.Screenshot] = new HotkeyBinding { Key = 0x76 };   // F7

        var text = ClipsView.EmptyText(settings);

        Assert.Contains(ClipActions.BindingHint(settings, HotkeyActions.SaveReplay), text);
        Assert.Contains(ClipActions.BindingHint(settings, HotkeyActions.Screenshot), text);
        Assert.DoesNotContain("F9", text);
        Assert.DoesNotContain("F10", text);
    }

    [Fact]
    public void An_unbound_key_is_said_to_be_unbound()
    {
        var settings = new AppSettings();
        settings.Hotkeys[HotkeyActions.Screenshot] = new HotkeyBinding();

        Assert.Contains(ClipActions.BindingHint(settings, HotkeyActions.Screenshot), ClipsView.EmptyText(settings));
    }
}
