using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

/// <summary>
/// What the user calls the clipper's own hotkey actions. One list for the hotkey page and for every message about a hotkey, so a
/// conflict names an action exactly the way the page does.
/// </summary>
internal static class HotkeyNames
{
    /// <summary>In the order of the hotkey page.</summary>
    public static (string Action, string Name)[] All => new[]
    {
        (HotkeyActions.SaveReplay,        L.T("Letzte Sekunden speichern", "Save last seconds")),
        (HotkeyActions.SaveReplayShort,   L.T("Extra-Clip kurz", "Extra clip short")),
        (HotkeyActions.SaveReplayMedium,  L.T("Extra-Clip mittel", "Extra clip medium")),
        (HotkeyActions.SaveReplayLong,    L.T("Extra-Clip lang", "Extra clip long")),
        (HotkeyActions.Screenshot,        L.T("Screenshot vom aktiven Monitor", "Screenshot of the active monitor")),
        (HotkeyActions.ToggleRecording,   L.T("Recording Start/Stop", "Recording start/stop")),
        (HotkeyActions.ToggleOverlay,     L.T("Overlay öffnen/schließen", "Open/close overlay")),
        (HotkeyActions.ToggleBuffer,      L.T("Replay-Buffer pause/resume", "Replay buffer pause/resume")),
        (HotkeyActions.ToggleCrosshair,   L.T("Crosshair ein-/ausblenden", "Show/hide crosshair")),
        (HotkeyActions.SaveGif,           L.T("Sofort-GIF speichern", "Save instant GIF")),
        (HotkeyActions.SpotifyPlayPause,  L.T("Spotify: Abspielen/Pause", "Spotify: play/pause")),
        (HotkeyActions.SpotifyNext,       L.T("Spotify: Nächster Titel", "Spotify: next track")),
        (HotkeyActions.SpotifyPrevious,   L.T("Spotify: Vorheriger Titel", "Spotify: previous track")),
        (HotkeyActions.TogglePerfOverlay, L.T("Leistungs-Overlay ein/aus", "Performance overlay on/off")),
    };

    /// <summary>null for an id that is not one of them (a stream-deck tile, a shortcut, an old settings file).</summary>
    public static string? Of(string action)
    {
        foreach (var (id, name) in All)
            if (id == action) return name;
        return null;
    }
}
