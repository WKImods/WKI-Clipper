using System;
using System.Windows;
using System.Windows.Input;
using WKI_Clipper.Models;
using WKI_Clipper.Services;

namespace WKI_Clipper.Views;

/// <summary>
/// One press-to-bind capture on a button, for every place that binds a clipper hotkey. While it runs, the clipper's own hotkeys are off
/// (<see cref="HotkeyService.Suspend"/>): otherwise pressing F9 here saves a clip and the button never sees the key.
/// <para>
/// It ends exactly once - by a combination, Esc, a click elsewhere, or the button leaving the screen (page changed, dialog closed) - and
/// a second click while it runs does nothing. A leftover handler would bind the next plain key press as a global hotkey unseen, and a
/// missed end would leave the hotkeys off. UI thread only.
/// </para>
/// </summary>
internal sealed class HotkeyCapture
{
    private readonly Action<bool> _suspendHotkeys;
    private Button? _button;
    private Action<HotkeyBinding?>? _ended;
    private Func<Key, bool>? _ignored;

    /// <param name="suspendHotkeys">true: the clipper's hotkeys go off, false: back on. Default: the running clipper's.</param>
    public HotkeyCapture(Action<bool>? suspendHotkeys = null) => _suspendHotkeys = suspendHotkeys ?? SuspendClipperHotkeys;

    public bool IsActive => _button is not null;

    /// <summary>Starts capturing on <paramref name="button"/>; false when it is capturing already. A capture on another button ends.</summary>
    /// <param name="ended">The pressed combination, or null when nothing is to be bound. The hotkeys come back on right after it.</param>
    /// <param name="ignored">Keys to wait past, besides the modifiers.</param>
    public bool Start(Button button, Action<HotkeyBinding?> ended, Func<Key, bool>? ignored = null)
    {
        if (_button == button) return false;
        Cancel();

        _button = button;
        _ended = ended;
        _ignored = ignored;
        _suspendHotkeys(true);
        button.Focus();
        Keyboard.Focus(button);
        button.PreviewKeyDown += OnKeyDown;
        button.LostKeyboardFocus += OnLostFocus;
        button.Unloaded += OnUnloaded;
        return true;
    }

    public void Cancel() => End(null);

    private void End(HotkeyBinding? binding)
    {
        if (_button is not { } button) return;
        var ended = _ended;
        _button = null;
        _ended = null;
        button.PreviewKeyDown -= OnKeyDown;
        button.LostKeyboardFocus -= OnLostFocus;
        button.Unloaded -= OnUnloaded;
        try { ended?.Invoke(binding); }
        finally { _suspendHotkeys(false); }
    }

    private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e) => Cancel();

    private void OnUnloaded(object sender, RoutedEventArgs e) => Cancel();

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;
        if (key == Key.Escape) { Cancel(); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            || _ignored?.Invoke(key) == true)
            return;   // wait for the real key

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        var modifiers = HotkeyModifier.None;
        var held = Keyboard.Modifiers;
        if ((held & ModifierKeys.Control) != 0) modifiers |= HotkeyModifier.Control;
        if ((held & ModifierKeys.Alt) != 0) modifiers |= HotkeyModifier.Alt;
        if ((held & ModifierKeys.Shift) != 0) modifiers |= HotkeyModifier.Shift;
        if ((held & ModifierKeys.Windows) != 0) modifiers |= HotkeyModifier.Win;
        End(new HotkeyBinding { Modifiers = modifiers, Key = (uint)vk });
    }

    private static void SuspendClipperHotkeys(bool suspend)
    {
        if (App.Host?.Hotkeys is not { } hotkeys) return;
        if (suspend) hotkeys.Suspend();
        else hotkeys.Resume();
    }
}
