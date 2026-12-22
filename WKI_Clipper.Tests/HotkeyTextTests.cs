using System.Linq;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>Texts that name a key have to name the user's binding, not the shipped default.</summary>
[Collection("Language")]
public sealed class HotkeyTextTests
{
    private static string ClipperRow(bool running, string? clipKey, string? bufferKey)
        => PreflightChecks.Evaluate(new PreflightInput(false, null, false, false, false, false, "Mic", running, 500,
                ClipKey: clipKey, BufferKey: bufferKey))
            .Single(c => c.Title == "Clipper-Replay-Buffer").Detail;

    [Fact]
    public void The_preflight_row_names_the_bound_keys()
    {
        Assert.Equal("Läuft — Clip speichern: F11.", ClipperRow(true, "F11", "F12"));
        Assert.Equal("Aus — Buffer ein/aus: F12.", ClipperRow(false, "F11", "F12"));
        Assert.Equal("Aus — Buffer ein/aus: unbelegt.", ClipperRow(false, null, null));
    }

    [Fact]
    public void The_crosshair_hint_names_the_bound_toggle_key()
    {
        var s = new AppSettings();
        s.Hotkeys[HotkeyActions.ToggleCrosshair] = new HotkeyBinding { Key = 0x7B };

        Assert.StartsWith("Ein-/Ausschalten: F12.", WKI_Clipper.Views.CrosshairView.HotkeyHintText(s));
    }

    [Fact]
    public void The_tray_entry_names_the_bound_overlay_key()
    {
        var s = new AppSettings();
        s.Hotkeys[HotkeyActions.ToggleOverlay] = new HotkeyBinding { Key = 0x7B };
        Assert.Equal("Overlay öffnen  (F12)", TrayHost.OpenOverlayText(s));

        s.Hotkeys[HotkeyActions.ToggleOverlay] = new HotkeyBinding();
        Assert.Equal("Overlay öffnen  (unbelegt)", TrayHost.OpenOverlayText(s));
        Assert.Equal("Overlay öffnen", TrayHost.OpenOverlayText(null));
    }
}
