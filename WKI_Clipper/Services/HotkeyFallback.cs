using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WKI_Clipper.Models;

namespace WKI_Clipper.Services;

/// <summary>
/// The second way for the clipper's hotkeys, for games that switch the first one off. A game that opens the keyboard exclusively
/// through DirectInput (Skyrim does) makes Windows ignore every RegisterHotKey hotkey while it is in front (RIDEV_NOHOTKEYS): the
/// registration succeeds, but WM_HOTKEY never comes. Raw input still reaches a background window (RIDEV_INPUTSINK), so
/// <see cref="HotkeyService"/> feeds the key records in here, and a registered combination that Windows does not report within
/// <see cref="WaitMs"/> milliseconds runs its action from here instead.
/// <para>
/// What this class promises: a key goes no further than the comparison with the registered combinations. Nothing is logged, stored or
/// kept as a history. The only state is which modifier keys and which <b>registered</b> keys are down right now, and the presses of
/// registered combinations that still lack one of their two signals; the next such press drops what is older than a minute. It is the
/// keyboard only, it only listens (no hook, nothing is taken away from the game), and it is silent whenever the hotkeys are off.
/// </para>
/// <para>
/// The mouse-patterns design (section 5) keeps raw input out of the main process. This is a deliberate exception: the helper process
/// runs only while the AutoClicker or a pattern is ready, but F9 has to work without them, and raw input is a passive subscription -
/// not the hook that rule was made for.
/// </para>
/// <para>
/// One press must stay one action although it usually arrives twice. The two signals are paired by key and not by action: they come
/// close together but in either order (Windows hands out posted messages such as WM_HOTKEY before input), and a modifier the two sides
/// judge differently must not run a second action. "Close together" is measured with the time Windows stamps on both messages: the
/// action itself may keep the UI thread busy before it gets to read the key record. UI thread only; the timer goes through <c>post</c>.
/// </para>
/// <para>
/// A WM_HOTKEY that comes after its press has run from here is swallowed. It may as well be a new press whose key record is still to
/// come; then that record runs the action, <see cref="WaitMs"/> late, but neither twice nor not at all.
/// </para>
/// </summary>
internal sealed class HotkeyFallback : IDisposable
{
    /// <summary>
    /// How long a press waits for WM_HOTKEY before it runs from here: usually both signals leave Windows in the same moment. WM_HOTKEY
    /// is not stamped earlier than this before its key record either.
    /// </summary>
    internal const int WaitMs = 150;

    /// <summary>
    /// How much later than its key record WM_HOTKEY may be stamped and still mean the same press. Another program's keyboard hook can
    /// hold a key up, and Windows allows it a second at most (LowLevelHooksTimeout).
    /// </summary>
    internal const int LateMs = 1000;

    /// <summary>
    /// A held key repeats, at the latest after the longest delay Windows offers (1 s). A key-down after a longer silence is a new press:
    /// the key-up in between went to a window that shares nothing (lock screen, administrator prompt).
    /// </summary>
    internal const int RepeatGapMs = 1500;

    /// <summary>
    /// When the missing signal of a press is given up. By age and generously: while the UI thread hangs, several presses pile up and all
    /// their WM_HOTKEY are read before the first key record.
    /// </summary>
    internal const int ForgetMs = 60_000;

    private const HotkeyModifier AllModifiers = HotkeyModifier.Alt | HotkeyModifier.Control | HotkeyModifier.Shift | HotkeyModifier.Win;

    private sealed class Press
    {
        public required uint Key;
        public required string Action;
        public required int At;
        public ITimer? Timer;
        public bool Ran;   // from here, after the wait
    }

    private readonly Action<string> _fire;
    private readonly Func<uint, bool> _isKeyDown;
    private readonly Func<bool> _isNumLockOn;
    private readonly Action<Action> _post;
    private readonly TimeProvider _time;

    private readonly Dictionary<(uint Key, HotkeyModifier Modifiers), string> _bindings = new();
    private readonly HashSet<uint> _boundKeys = new();
    private readonly Dictionary<(uint Vk, uint MakeCode, bool Extended), HotkeyModifier> _heldModifiers = new();   // left and right count separately
    private readonly Dictionary<uint, int> _heldKeys = new();        // registered keys only; when the last key-down came
    private readonly List<Press> _presses = new();                   // key record seen, WM_HOTKEY not (yet)
    private readonly List<(uint Key, int At)> _answered = new();     // WM_HOTKEY seen, key record not (yet)

    /// <param name="fire">Runs an action. UI thread.</param>
    /// <param name="isKeyDown">Windows' own key state (GetAsyncKeyState).</param>
    /// <param name="post">Brings the timer back to the UI thread, behind everything already queued there.</param>
    public HotkeyFallback(Action<string> fire, Func<uint, bool> isKeyDown, Func<bool> isNumLockOn, Action<Action> post, TimeProvider? time = null)
    {
        _fire = fire;
        _isKeyDown = isKeyDown;
        _isNumLockOn = isNumLockOn;
        _post = post;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How many registered keys are down (tests: other keys must leave no trace).</summary>
    internal int HeldKeyCount => _heldKeys.Count;

    /// <summary>How many presses still lack one of their signals (tests: this must not become a history).</summary>
    internal int UnpairedCount => _answered.Count + _presses.Count;

    // All times are milliseconds of GetTickCount, the clock of GetMessageTime. It wraps around, so only differences mean anything.

    /// <summary>A combination RegisterHotKey accepted. One it refused belongs to another program and must stay silent here as well.</summary>
    public void Add(string action, HotkeyModifier modifiers, uint key, int now)
    {
        _bindings[(key, modifiers & AllModifiers)] = action;
        // Still held from being recorded as the new hotkey: its repeats are not a press.
        if (_boundKeys.Add(key) && _isKeyDown(key)) _heldKeys[key] = now;
    }

    /// <summary>
    /// The hotkeys went off, and a press that still waits goes with them. One that has already run, by WM_HOTKEY or from here, is
    /// remembered: registering again right away must not run it twice when its other signal comes.
    /// </summary>
    public void Clear()
    {
        _bindings.Clear();
        _boundKeys.Clear();
        _heldKeys.Clear();
        foreach (var press in _presses) press.Timer?.Dispose();
        _presses.RemoveAll(p => !p.Ran);
    }

    /// <summary>One keyboard record. Injected keys count like any other, because RegisterHotKey does not tell them apart either.</summary>
    /// <param name="at">The time of its message.</param>
    public void OnKey(uint vk, uint makeCode, bool extended, bool up, int at)
    {
        var modifier = ModifierOf(vk);
        if (modifier != HotkeyModifier.None)
        {
            if (up) _heldModifiers.Remove((vk, makeCode, extended));
            else _heldModifiers[(vk, makeCode, extended)] = modifier;
            return;
        }

        uint key = extended ? vk : NumpadKey(vk);
        if (!_boundKeys.Contains(key)) return;
        if (up)
        {
            _heldKeys.Remove(key);
            return;
        }

        bool repeat = _heldKeys.TryGetValue(key, out int last) && unchecked(at - last) < RepeatGapMs;
        _heldKeys[key] = at;
        if (repeat || !_bindings.TryGetValue((key, ModifiersFor(key)), out var action)) return;
        if (TakeAnswer(key, at)) return;   // only now: a typed G must not use up the answer to the Ctrl+Alt+G after it

        Forget(at);
        var press = new Press { Key = key, Action = action, At = at };
        _presses.Add(press);
        press.Timer = _time.CreateTimer(_ => _post(() => OnWaitOver(press)), null, TimeSpan.FromMilliseconds(WaitMs), Timeout.InfiniteTimeSpan);
    }

    /// <summary>WM_HOTKEY arrived for this key: Windows handles the press, whether its key record was here already or is still to come.</summary>
    /// <param name="at">The time of its message.</param>
    /// <returns>False when the press has already run from here: WM_HOTKEY is only late, and its action must not run again.</returns>
    public bool OnHotkey(uint key, int at)
    {
        var candidates = _presses.FindAll(p => p.Key == key && SamePress(p.At, at));
        if (candidates.Count == 0)
        {
            Forget(at);
            _answered.Add((key, at));
            return true;
        }

        var press = candidates.MinBy(p => Distance(p.At, at))!;
        // WM_HOTKEYs come in the order of the presses, so one still to come belongs to the later press: an older entry that stays open
        // goes on with the later time. With its own, the second of two quick presses reported 900 ms late would find nothing and run again.
        candidates.MinBy(p => unchecked(p.At - at))!.At = press.At;
        press.Timer?.Dispose();
        _presses.Remove(press);
        return !press.Ran;
    }

    private static bool SamePress(int keyAt, int hotkeyAt) => unchecked(hotkeyAt - keyAt) is > -WaitMs and <= LateMs;

    /// <summary>Across the wrap-around, and in either direction: messages are not always read in the order of their times.</summary>
    private static long Distance(int a, int b) => Math.Abs((long)unchecked(a - b));

    /// <summary>Their other signal never came: a game that owns the keyboard keeps WM_HOTKEY, an elevated window the key record.</summary>
    private void Forget(int now)
    {
        _answered.RemoveAll(a => Distance(a.At, now) > ForgetMs);
        _presses.RemoveAll(p => p.Ran && Distance(p.At, now) > ForgetMs);
    }

    private void OnWaitOver(Press press)
    {
        press.Timer?.Dispose();
        if (!_presses.Contains(press)) return;   // answered or switched off meanwhile
        press.Ran = true;                        // before the action: a dialog it opens may already read the late WM_HOTKEY
        _fire(press.Action);
    }

    private bool TakeAnswer(uint key, int at)
    {
        int i = _answered.FindIndex(a => a.Key == key && SamePress(at, a.At));   // the oldest one, for the same reason as in OnHotkey
        if (i < 0) return false;
        _answered.RemoveAt(i);
        return true;
    }

    /// <summary>
    /// The modifiers of this key-down. Windows' key state is the better source - it is what RegisterHotKey compares with, knows the
    /// control key behind AltGr and never misses a key-up - but nothing documents that it follows a keyboard a game owns exclusively.
    /// Showing the key that was just pressed proves that it does; otherwise the modifiers from the key records count.
    /// </summary>
    private HotkeyModifier ModifiersFor(uint key)
    {
        var held = HotkeyModifier.None;
        if (_isKeyDown(key))
        {
            if (_isKeyDown(0x10)) held |= HotkeyModifier.Shift;
            if (_isKeyDown(0x11)) held |= HotkeyModifier.Control;
            if (_isKeyDown(0x12)) held |= HotkeyModifier.Alt;
            if (_isKeyDown(0x5B) || _isKeyDown(0x5C)) held |= HotkeyModifier.Win;
        }
        else
        {
            foreach (var modifier in _heldModifiers.Values) held |= modifier;
        }
        return held;
    }

    private static HotkeyModifier ModifierOf(uint vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => HotkeyModifier.Shift,
        0x11 or 0xA2 or 0xA3 => HotkeyModifier.Control,
        0x12 or 0xA4 or 0xA5 => HotkeyModifier.Alt,
        0x5B or 0x5C => HotkeyModifier.Win,
        _ => HotkeyModifier.None
    };

    /// <summary>
    /// The numpad shares its virtual keys with End, Home and so on; a record without the extended flag is the numpad. Microsoft does not
    /// say whether the record already has Num Lock applied, so both forms lead to the key a hotkey is bound to.
    /// </summary>
    private uint NumpadKey(uint vk)
    {
        uint digit = vk switch
        {
            0x2D => 0x60, 0x23 => 0x61, 0x28 => 0x62, 0x22 => 0x63, 0x25 => 0x64,
            0x0C => 0x65, 0x27 => 0x66, 0x24 => 0x67, 0x26 => 0x68, 0x21 => 0x69,
            0x2E => 0x6E,
            _ => 0u
        };
        if (digit == 0 || !_isNumLockOn()) return vk;
        return _heldModifiers.ContainsValue(HotkeyModifier.Shift) ? vk : digit;   // Shift undoes Num Lock
    }

    public void Dispose() => Clear();
}
