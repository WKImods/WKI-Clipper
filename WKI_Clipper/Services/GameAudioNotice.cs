using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

/// <summary>What the Audio tab may claim about system sound.</summary>
public enum SystemSoundState
{
    Off,
    On,
    /// <summary>The system sound switch is off, but the coupling still records the captured game's sound.</summary>
    GameOnly
}

/// <summary>
/// The Capture tab's coupling records the game's sound whatever the Audio tab's switches say (see
/// <see cref="CaptureTargetResolver"/>); the Audio tab has to say so instead of showing "off".
/// </summary>
public readonly record struct GameAudioNotice(SystemSoundState State, string? Note)
{
    /// <summary>The coupling checkbox of the Capture tab, shared so the note cannot name a different one.</summary>
    public static string CoupleLabel => L.T("Ton vom selben Ziel aufnehmen", "Capture audio from the same target");

    public static GameAudioNotice For(bool coupleAudio, CaptureMode mode, bool recordSystemSound)
    {
        // A whole monitor has no target program, so there is nothing to couple to.
        bool coupled = coupleAudio && mode != CaptureMode.Monitor;
        var state = recordSystemSound ? SystemSoundState.On
                  : coupled ? SystemSoundState.GameOnly
                  : SystemSoundState.Off;
        string? note = coupled
            ? L.T($"Der Ton des aufgenommenen Spiels ist immer dabei, solange im Aufnahme-Tab „{CoupleLabel}“ an ist. Die Auswahl hier gilt nur, wenn kein Spiel erkannt wird.",
                  $"The captured game's sound is always included while “{CoupleLabel}” is on in the Capture tab. The choice here only applies when no game is detected.")
            : null;
        return new GameAudioNotice(state, note);
    }
}
