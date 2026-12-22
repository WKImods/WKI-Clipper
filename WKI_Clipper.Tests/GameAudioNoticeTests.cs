using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// The Audio tab must say when the game's sound is recorded through the Capture tab's coupling, whatever its own
/// switches show - and must not call system sound "off" then.
/// </summary>
[Collection("Language")]
public sealed class GameAudioNoticeTests
{
    [Theory]
    [InlineData(true, CaptureMode.Auto, true, SystemSoundState.On, true)]
    [InlineData(true, CaptureMode.Auto, false, SystemSoundState.GameOnly, true)]
    [InlineData(true, CaptureMode.Window, true, SystemSoundState.On, true)]
    [InlineData(true, CaptureMode.Window, false, SystemSoundState.GameOnly, true)]
    [InlineData(true, CaptureMode.Monitor, true, SystemSoundState.On, false)]
    [InlineData(true, CaptureMode.Monitor, false, SystemSoundState.Off, false)]
    [InlineData(false, CaptureMode.Auto, true, SystemSoundState.On, false)]
    [InlineData(false, CaptureMode.Auto, false, SystemSoundState.Off, false)]
    [InlineData(false, CaptureMode.Window, false, SystemSoundState.Off, false)]
    [InlineData(false, CaptureMode.Monitor, false, SystemSoundState.Off, false)]
    public void State_and_note_follow_coupling_mode_and_checkbox(bool coupled, CaptureMode mode, bool record,
        SystemSoundState state, bool hasNote)
    {
        var notice = GameAudioNotice.For(coupled, mode, record);

        Assert.Equal(state, notice.State);
        Assert.Equal(hasNote, notice.Note is not null);
    }

    [Fact]
    public void The_note_names_the_coupling_checkbox_in_german()
    {
        Assert.Equal("Der Ton des aufgenommenen Spiels ist immer dabei, solange im Aufnahme-Tab „Ton vom selben Ziel aufnehmen“ an ist. " +
                     "Die Auswahl hier gilt nur, wenn kein Spiel erkannt wird.",
                     GameAudioNotice.For(true, CaptureMode.Auto, false).Note);
    }

    [Fact]
    public void The_note_names_the_coupling_checkbox_in_english()
    {
        using var _ = TestLanguage.English();

        Assert.Equal("The captured game's sound is always included while “Capture audio from the same target” is on in the Capture tab. " +
                     "The choice here only applies when no game is detected.",
                     GameAudioNotice.For(true, CaptureMode.Window, true).Note);
    }
}
