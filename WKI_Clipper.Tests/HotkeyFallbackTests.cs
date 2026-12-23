using System;
using System.Collections.Generic;
using WKI_Clipper.Models;
using WKI_Clipper.Services;
using Xunit;

namespace WKI_Clipper.Tests;

/// <summary>
/// The second way for the hotkeys (issue: F9 dead in Skyrim, whose exclusive keyboard switches RegisterHotKey off): one press is one
/// action, no matter which of the two signals arrives, in which order, or whether both do. Fake keys and a fake clock only.
/// </summary>
public class HotkeyFallbackTests
{
    private const uint F9 = 0x78, F10 = 0x79, G = 0x47, Num1 = 0x61, End = 0x23;
    private const uint Shift = 0x10, Ctrl = 0x11, Alt = 0x12, LWin = 0x5B;

    private static readonly TimeSpan Ms = TimeSpan.FromMilliseconds(1);

    /// <summary>A keyboard whose records reach the fallback, and Windows' own key state (which may be blind while a game owns the keyboard).</summary>
    private sealed class Rig : IDisposable
    {
        public readonly ManualTime Time = new();
        public readonly List<string> Fired = new();
        public readonly HashSet<uint> WindowsSeesDown = new();
        public bool WindowsKeyStateIsLive = true;
        public bool NumLock = true;
        public readonly HotkeyFallback Fallback;

        public Rig(params (string Action, HotkeyModifier Mods, uint Key)[] registered)
        {
            _start = Time.GetTimestamp() / TimeSpan.TicksPerMillisecond;
            Fallback = new HotkeyFallback(action => { Fired.Add(action); OnFired?.Invoke(); }, vk => WindowsKeyStateIsLive && WindowsSeesDown.Contains(vk), () => NumLock, run => run(), Time);
            foreach (var (action, mods, key) in registered) Fallback.Add(action, mods, key, Now);
        }

        private readonly long _start;

        /// <summary>The clock of the message times. It starts just before the wrap-around, which a PC reaches after 24.9 days.</summary>
        public int Now => unchecked(int.MaxValue - 500 + (int)(Time.GetTimestamp() / TimeSpan.TicksPerMillisecond - _start));

        /// <param name="at">When the key went down, if the UI thread gets to it later than that.</param>
        public void Down(uint vk, bool extended = false, int? at = null)
        {
            WindowsSeesDown.Add(vk);
            Fallback.OnKey(vk, Scan(vk), extended, up: false, at ?? Now);
        }

        public void Up(uint vk, bool extended = false, int? at = null)
        {
            WindowsSeesDown.Remove(vk);
            Fallback.OnKey(vk, Scan(vk), extended, up: true, at ?? Now);
        }

        /// <summary>WM_HOTKEY; its action runs like in HotkeyService.</summary>
        public void Hotkey(uint vk, int? at = null)
        {
            if (Fallback.OnHotkey(vk, at ?? Now)) RunByWindows++;
        }

        public int RunByWindows;

        /// <summary>What the action does while it runs.</summary>
        public Action? OnFired;

        /// <summary>What the user gets, whichever way it came.</summary>
        public int Actions => Fired.Count + RunByWindows;

        public void Tap(uint vk) { Down(vk); Up(vk); }

        public void Wait(int ms) => Time.Advance(ms * Ms);

        /// <summary>Longer than the fallback waits for WM_HOTKEY.</summary>
        public void Settle() => Wait(400);

        private static uint Scan(uint vk) => vk & 0x7F;   // any stable number will do

        public void Dispose() => Fallback.Dispose();
    }

    private static Rig Defaults() => new(
        ("SaveReplay", HotkeyModifier.None, F9),
        ("ToggleRecording", HotkeyModifier.Control, F9),
        ("Screenshot", HotkeyModifier.None, F10),
        ("ToggleOverlay", HotkeyModifier.Control | HotkeyModifier.Alt, G));

    [Fact]
    public void A_press_Windows_does_not_report_as_a_hotkey_runs_the_action_once()
    {
        using var rig = Defaults();

        rig.Tap(F9);
        Assert.Empty(rig.Fired);      // Windows gets its chance first
        rig.Settle();

        Assert.Equal(new[] { "SaveReplay" }, rig.Fired);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_press_Windows_reports_as_a_hotkey_is_left_to_it_whichever_signal_comes_first(bool hotkeyFirst)
    {
        using var rig = Defaults();

        if (hotkeyFirst) rig.Hotkey(F9);
        rig.Down(F9);
        if (!hotkeyFirst) rig.Hotkey(F9);
        rig.Up(F9);
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Fact]
    public void Two_quick_presses_are_two_actions()
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Wait(60);
        rig.Tap(F9);
        rig.Settle();

        Assert.Equal(new[] { "SaveReplay", "SaveReplay" }, rig.Fired);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_quick_presses_that_Windows_reports_stay_with_it_even_when_the_signals_come_bunched(bool hotkeysFirst)
    {
        using var rig = Defaults();

        if (hotkeysFirst) { rig.Hotkey(F9); rig.Hotkey(F9); }
        rig.Tap(F9);
        rig.Tap(F9);
        if (!hotkeysFirst) { rig.Hotkey(F9); rig.Hotkey(F9); }
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Fact]
    public void An_action_that_keeps_the_UI_thread_busy_does_not_run_again_when_its_key_record_is_read_late()
    {
        using var rig = Defaults();

        rig.Down(Ctrl);
        rig.Down(Alt);
        int pressed = rig.Now;
        rig.Hotkey(G);                // Windows hands WM_HOTKEY out first; the board opens and takes its time ...
        rig.Wait(600);
        rig.Down(G, at: pressed);     // ... and only then the record of the same press is read
        rig.Up(G, at: pressed + 80);
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(149)]
    [InlineData(150)]
    [InlineData(300)]
    [InlineData(5000)]
    public void Two_presses_that_pile_up_while_the_UI_thread_hangs_are_two_actions(int apart)
    {
        using var rig = Defaults();

        int first = rig.Now, second = unchecked(first + apart);
        rig.Wait(apart + 500);
        rig.Hotkey(F9, at: first);    // Windows hands both WM_HOTKEY out before any key record
        rig.Hotkey(F9, at: second);
        rig.Down(F9, at: first);
        rig.Up(F9, at: first + 40);
        rig.Down(F9, at: second);
        rig.Up(F9, at: second + 40);
        rig.Settle();

        Assert.Empty(rig.Fired);
        Assert.Equal(2, rig.Actions);
    }

    [Fact]
    public void The_save_key_pressed_while_the_overlay_still_opens_does_not_close_the_overlay_again()
    {
        using var rig = Defaults();

        rig.Down(Ctrl);
        rig.Down(Alt);
        int overlay = rig.Now, save = unchecked(overlay + 500);
        rig.Hotkey(G, at: overlay);   // the board opens and blocks the UI thread for a second
        rig.Wait(1000);
        rig.Hotkey(F9, at: save);
        rig.Down(G, at: overlay);
        rig.Up(G, at: overlay + 80);
        rig.Up(Alt, at: overlay + 90);
        rig.Up(Ctrl, at: overlay + 100);
        rig.Down(F9, at: save);
        rig.Up(F9, at: save + 80);
        rig.Settle();

        Assert.Empty(rig.Fired);
        Assert.Equal(2, rig.Actions);
    }

    [Fact]
    public void A_typed_letter_does_not_use_up_the_answer_to_the_hotkey_with_the_same_key()
    {
        using var rig = Defaults();
        rig.WindowsKeyStateIsLive = false;   // everything is released again when the records are read

        int typed = rig.Now, chord = unchecked(typed + 500);
        rig.Wait(1000);               // the UI thread hangs
        rig.Hotkey(G, at: chord);
        rig.Down(G, at: typed);
        rig.Up(G, at: typed + 60);
        rig.Down(Ctrl, at: chord - 40);
        rig.Down(Alt, at: chord - 20);
        rig.Down(G, at: chord);
        rig.Up(G, at: chord + 60);
        rig.Settle();

        Assert.Equal(1, rig.Actions);
    }

    [Theory]
    [InlineData(-20)]                 // the stamp of the second message is a little older than the first one
    [InlineData(20)]
    public void An_unanswered_hotkey_of_another_key_does_not_cost_an_answer_whatever_the_clock_does(int step)
    {
        using var rig = Defaults();

        rig.Wait(499);                // one millisecond before the clock wraps around
        int first = rig.Now, second = unchecked(first + step);
        rig.Hotkey(F9, at: first);
        rig.Hotkey(F10, at: second);
        rig.Down(F9, at: first);
        rig.Down(F10, at: second);
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Fact]
    public void Repeats_read_late_are_still_repeats()
    {
        using var rig = Defaults();

        int pressed = rig.Now;
        rig.Hotkey(F9);
        rig.Down(F9, at: pressed);
        rig.Wait(4000);               // the UI thread hangs while the key is held
        for (int ms = 500; ms < 4000; ms += 33) rig.Down(F9, at: pressed + ms);
        rig.Up(F9);
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Fact]
    public void A_hotkey_reported_without_a_key_record_does_not_swallow_a_later_press()
    {
        using var rig = Defaults();

        rig.Hotkey(F9);    // over an elevated window: WM_HOTKEY comes, the raw record does not
        rig.Settle();
        rig.Tap(F9);
        rig.Settle();

        Assert.Equal(new[] { "SaveReplay" }, rig.Fired);
    }

    [Fact]
    public void Hotkeys_reported_without_a_key_record_do_not_become_a_history()
    {
        using var rig = Defaults();

        for (int i = 0; i < 10; i++) { rig.Hotkey(F9); rig.Wait(10_000); }
        Assert.InRange(rig.Fallback.UnpairedCount, 1, 7);
        rig.Wait(60_000);
        rig.Hotkey(F9);

        Assert.Equal(1, rig.Fallback.UnpairedCount);
    }

    [Theory]
    [InlineData(140)]
    [InlineData(160)]
    [InlineData(300)]
    [InlineData(900)]
    [InlineData(1000)]
    public void A_hotkey_Windows_reports_late_is_still_the_same_press(int delay)
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Wait(delay);
        rig.Hotkey(F9);
        rig.Settle();
        Assert.Equal(1, rig.Actions);

        rig.Tap(F9);                  // and the late one is gone with it
        rig.Hotkey(F9);
        rig.Settle();
        Assert.Equal(2, rig.Actions);
    }

    [Theory]
    [InlineData(160)]
    [InlineData(900)]
    public void A_late_hotkey_is_recognised_as_well_when_the_UI_thread_reads_it_first(int delay)
    {
        using var rig = Defaults();

        int pressed = rig.Now;
        rig.Wait(delay + 200);
        rig.Hotkey(F9, at: pressed + delay);
        rig.Down(F9, at: pressed);
        rig.Up(F9, at: pressed + 80);
        rig.Settle();

        Assert.Equal(1, rig.Actions);
    }

    [Fact]
    public void A_hotkey_that_comes_while_the_action_already_runs_from_here_is_the_same_press()
    {
        using var rig = Defaults();
        rig.OnFired = () => { rig.OnFired = null; rig.Hotkey(F9); };   // the action opens a dialog, which reads the messages meanwhile

        rig.Tap(F9);
        rig.Settle();

        Assert.Equal(1, rig.Actions);
    }

    [Fact]
    public void A_press_long_after_one_that_ran_from_here_is_not_swallowed()
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Wait(1001);
        rig.Hotkey(F9);               // over an elevated window: no key record

        Assert.Equal(2, rig.Actions);
    }

    [Fact]
    public void A_late_hotkey_swallows_nothing_of_another_key()
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Settle();
        rig.Hotkey(F10);
        rig.Tap(F10);
        rig.Settle();

        Assert.Equal(2, rig.Actions);
    }

    [Fact]
    public void Two_quick_presses_are_two_actions_when_the_first_one_ran_from_here_and_Windows_reports_the_second()
    {
        using var rig = Defaults();

        rig.Tap(F9);                  // the game is still in front: Windows never reports this one
        rig.Wait(200);
        rig.Tap(F9);
        rig.Hotkey(F9);
        Assert.Equal(2, rig.Actions); // the second belongs to its own key record and runs at once
        rig.Settle();

        Assert.Equal(2, rig.Actions);
    }

    [Fact]
    public void The_second_of_two_quick_presses_runs_a_moment_later_when_its_hotkey_is_read_before_its_key_record()
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Wait(200);
        rig.Hotkey(F9);               // could be the first press, reported late
        Assert.Equal(1, rig.Actions);
        rig.Tap(F9);
        rig.Settle();

        Assert.Equal(2, rig.Actions);
    }

    [Theory]
    [InlineData(60, 140)]
    [InlineData(60, 300)]
    [InlineData(200, 160)]
    [InlineData(200, 300)]
    [InlineData(200, 900)]
    [InlineData(400, 900)]
    [InlineData(500, 600)]            // the first hotkey comes right after the second press, the second one more than a second after the first press
    [InlineData(600, 650)]
    [InlineData(800, 1000)]
    public void Two_quick_presses_that_Windows_reports_late_are_two_actions(int apart, int delay)
    {
        using var rig = Defaults();

        var steps = new List<(int At, Action Do)>
        {
            (0, () => rig.Tap(F9)), (apart, () => rig.Tap(F9)), (delay, () => rig.Hotkey(F9)), (apart + delay, () => rig.Hotkey(F9))
        };
        steps.Sort((a, b) => a.At.CompareTo(b.At));
        int now = 0;
        foreach (var (at, step) in steps) { rig.Wait(at - now); now = at; step(); }
        rig.Settle();

        Assert.Equal(2, rig.Actions);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(600)]
    public void Registering_again_after_the_action_ran_from_here_does_not_run_it_twice(int offFor)
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Wait(160);
        rig.Fallback.Clear();
        rig.Wait(offFor);
        rig.Fallback.Add("SaveReplay", HotkeyModifier.None, F9, rig.Now);
        rig.Hotkey(F9);
        rig.Settle();

        Assert.Equal(1, rig.Actions);
    }

    [Fact]
    public void Presses_that_ran_from_here_do_not_become_a_history()
    {
        using var rig = Defaults();

        for (int i = 0; i < 10; i++) { rig.Tap(F9); rig.Wait(10_000); }

        Assert.InRange(rig.Fallback.UnpairedCount, 1, 7);
    }

    [Fact]
    public void Holding_the_key_is_one_press()
    {
        using var rig = Defaults();

        rig.Down(F9);
        rig.Wait(1000);               // the longest repeat delay Windows offers
        for (int i = 0; i < 60; i++) { rig.Down(F9); rig.Wait(33); }
        rig.Up(F9);
        rig.Settle();

        Assert.Equal(new[] { "SaveReplay" }, rig.Fired);
    }

    [Fact]
    public void A_missed_key_up_does_not_block_the_key_for_good()
    {
        using var rig = Defaults();

        rig.Down(F9);                 // released over the lock screen, which nobody else hears
        rig.Settle();
        rig.Fired.Clear();
        rig.Wait(5000);
        rig.Tap(F9);
        rig.Settle();

        Assert.Equal(new[] { "SaveReplay" }, rig.Fired);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]    // a game that owns the keyboard may keep Windows' key state from following it: ours has to do then
    public void The_modifiers_must_match_exactly_as_with_RegisterHotKey(bool windowsKeyStateIsLive)
    {
        using var rig = Defaults();
        rig.WindowsKeyStateIsLive = windowsKeyStateIsLive;

        rig.Down(Ctrl);
        rig.Tap(F9);
        rig.Tap(F10);                 // Ctrl+F10 is not bound here: nothing, and not the plain F10 action either
        rig.Down(Alt);
        rig.Tap(G);
        rig.Up(Alt);
        rig.Up(Ctrl);
        rig.Down(Shift);
        rig.Tap(F9);
        rig.Up(Shift);
        rig.Settle();

        Assert.Equal(new[] { "ToggleRecording", "ToggleOverlay" }, rig.Fired);
    }

    [Fact]
    public void One_of_two_held_control_keys_still_counts_after_the_other_goes_up()
    {
        using var rig = Defaults();
        rig.WindowsKeyStateIsLive = false;

        rig.Down(Ctrl);
        rig.Down(Ctrl, extended: true);
        rig.Up(Ctrl);
        rig.Tap(F9);
        rig.Settle();

        Assert.Equal(new[] { "ToggleRecording" }, rig.Fired);
    }

    [Fact]
    public void A_modifier_whose_key_up_was_missed_does_not_block_the_hotkeys()
    {
        using var rig = Defaults();

        rig.Down(LWin);               // Win+L: the lock screen gets the key-up
        rig.WindowsSeesDown.Remove(LWin);
        rig.Tap(F9);
        rig.Settle();

        // The probe runs while F9 is down, so Windows' key state is known to be current.
        Assert.Equal(new[] { "SaveReplay" }, rig.Fired);
    }

    [Fact]
    public void AltGr_counts_as_Ctrl_and_Alt_like_Windows_does()
    {
        using var rig = new Rig(("AltQ", HotkeyModifier.Alt, 0x51), ("CtrlAltQ", HotkeyModifier.Control | HotkeyModifier.Alt, 0x51));

        rig.WindowsSeesDown.Add(Ctrl);        // Windows adds the control key by itself; no key record says so
        rig.Down(Alt, extended: true);
        rig.Tap(0x51);
        rig.Settle();

        Assert.Equal(new[] { "CtrlAltQ" }, rig.Fired);
    }

    [Fact]
    public void Taking_the_bindings_off_silences_a_waiting_press_and_every_later_one()
    {
        using var rig = Defaults();

        rig.Tap(F9);
        rig.Fallback.Clear();         // a hotkey recorder opened (HotkeyService.Suspend)
        rig.Settle();
        rig.Tap(F9);
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Fact]
    public void A_key_that_is_held_while_it_gets_bound_does_not_fire()
    {
        using var rig = new Rig();

        rig.Down(F9);                 // recorded as the new hotkey ...
        rig.Fallback.Add("SaveReplay", HotkeyModifier.None, F9, rig.Now);
        for (int i = 0; i < 10; i++) { rig.Wait(33); rig.Down(F9); }   // ... and still held
        rig.Up(F9);
        rig.Settle();
        Assert.Empty(rig.Fired);

        rig.Tap(F9);
        rig.Settle();
        Assert.Equal(new[] { "SaveReplay" }, rig.Fired);
    }

    [Fact]
    public void Registering_again_between_the_two_signals_does_not_run_the_action_twice()
    {
        using var rig = Defaults();

        rig.WindowsSeesDown.Add(F9);
        rig.Hotkey(F9);    // runs the action, which changes a setting and registers everything again
        rig.Fallback.Clear();
        rig.Fallback.Add("SaveReplay", HotkeyModifier.None, F9, rig.Now);
        rig.Tap(F9);
        rig.Settle();

        Assert.Empty(rig.Fired);
    }

    [Theory]
    [InlineData(End, true, "Num")]     // the record names the key by its scan code
    [InlineData(Num1, true, "Num")]    // ... or with Num Lock already applied
    [InlineData(End, false, "End")]
    public void A_numpad_key_is_the_key_Num_Lock_makes_of_it(uint reported, bool numLock, string expected)
    {
        using var rig = new Rig(("Num", HotkeyModifier.None, Num1), ("End", HotkeyModifier.None, End));
        rig.NumLock = numLock;

        rig.Tap(reported);
        rig.Settle();

        Assert.Equal(new[] { expected }, rig.Fired);
    }

    [Fact]
    public void The_End_key_of_its_own_is_never_the_numpad()
    {
        using var rig = new Rig(("Num", HotkeyModifier.None, Num1), ("End", HotkeyModifier.None, End));

        rig.Down(End, extended: true);
        rig.Up(End, extended: true);
        rig.Settle();

        Assert.Equal(new[] { "End" }, rig.Fired);
    }

    [Fact]
    public void Keys_that_are_not_bound_leave_no_trace()
    {
        using var rig = Defaults();

        for (uint vk = 0x41; vk <= 0x5A; vk++) if (vk != G) rig.Down(vk);

        Assert.Equal(0, rig.Fallback.HeldKeyCount);
        rig.Down(F9);
        Assert.Equal(1, rig.Fallback.HeldKeyCount);
    }
}
