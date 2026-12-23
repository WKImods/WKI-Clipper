using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WKI_Clipper.ClickerHost;
using WKI_Clipper.Models;
using WKI_Clipper.Native;

namespace WKI_Clipper.Services;

/// <summary>
/// Global Windows hotkey service. Owns a hidden HwndSource and processes WM_HOTKEY; where a game switches that off, the raw key
/// records the same window receives step in (<see cref="HotkeyFallback"/>).
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private readonly SettingsService _settings;
    private HwndSource? _hwndSource;
    private readonly Dictionary<int, string> _idToAction = new();
    private int _nextId = 0x9000;
    private int _suspended;
    private bool _changedWhileSuspended;
    private List<HotkeyConflict> _conflicts = new();   // of the last registration
    private HotkeyFallback? _fallback;   // null: raw input is not available, WM_HOTKEY alone has to do
    private readonly HashSet<string> _fallbackPrograms = new(StringComparer.OrdinalIgnoreCase);   // already in the log

    public event EventHandler<string>? HotkeyPressed;
    /// <summary>All hotkeys the last registration could not get, together. UI thread, posted.</summary>
    public event EventHandler<IReadOnlyList<HotkeyConflict>>? HotkeyRegistrationFailed;

    public HotkeyService(SettingsService settings)
    {
        _settings = settings;
    }

    public void Initialize()
    {
        // NOT message-only: a real (invisible) HwndSource. WM_HOTKEY arrives reliably.
        var parameters = new HwndSourceParameters("WKI_Clipper_HotkeySink")
        {
            Width = 1,
            Height = 1,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP
            ExtendedWindowStyle = 0x80 | 0x8 // WS_EX_TOOLWINDOW | WS_EX_TOPMOST (we keep it off-screen anyway)
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        Logger.Info($"HotkeyService HwndSource created. HWND=0x{_hwndSource.Handle.ToInt64():X}");
        StartFallback(_hwndSource);
        RegisterAll();
    }

    private void StartFallback(HwndSource window)
    {
        if (!RegisterKeyboard(User32.RIDEV_INPUTSINK, window.Handle))
        {
            Logger.Warn($"Raw keyboard input is not available (Win32 error {Marshal.GetLastWin32Error()}): hotkeys will not work in games that own the keyboard exclusively.");
            return;
        }
        _fallback = new HotkeyFallback(OnFallbackHotkey,
            vk => (User32.GetAsyncKeyState((int)vk) & 0x8000) != 0,
            () => (User32.GetKeyState(User32.VK_NUMLOCK) & 1) != 0,
            // Background: a WM_HOTKEY that is already queued has to be read before the wait is judged to be over.
            run => window.Dispatcher.BeginInvoke(DispatcherPriority.Background, run));
    }

    private static bool RegisterKeyboard(uint flags, IntPtr target)
        => User32.RegisterRawInputDevices(new[]
        {
            new User32.RAWINPUTDEVICE
            {
                usUsagePage = User32.HID_USAGE_PAGE_GENERIC, usUsage = User32.HID_USAGE_GENERIC_KEYBOARD, dwFlags = flags, hwndTarget = target
            }
        }, 1, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>());

    /// <summary>Action prefix for stream-deck tile hotkeys: "StreamButton:{slot}".</summary>
    public const string StreamButtonPrefix = "StreamButton:";

    /// <summary>
    /// Central collision check across ALL hotkey worlds (clipper actions, stream-deck
    /// tiles, shortcut-bar entries). Returns a human-readable owner of the conflicting
    /// binding, or null when the combo is free. Exclusions let the caller skip the entry
    /// being edited.
    /// </summary>
    public static string? FindCollision(AppSettings settings, HotkeyBinding candidate,
        string? excludeAction = null, int? excludeSlot = null, string? excludeShortcutId = null)
    {
        if (candidate.Key == 0) return null;

        foreach (var (action, b) in settings.Hotkeys)
        {
            if (action == excludeAction || b.Key == 0) continue;
            if (b.Key == candidate.Key && b.Modifiers == candidate.Modifiers)
                return ActionLabel(HotkeyNames.Of(action) ?? action);
        }
        foreach (var btn in settings.Streaming.Buttons)
        {
            if (btn.Slot == excludeSlot || btn.Hotkey is not { Key: not 0 } hb) continue;
            if (hb.Key == candidate.Key && hb.Modifiers == candidate.Modifiers)
                return L.T($"Streaming-Button \"{btn.Label}\"", $"streaming button \"{btn.Label}\"");
        }
        foreach (var entry in settings.Shortcuts.Items)
        {
            if (string.Equals(entry.Id, excludeShortcutId, StringComparison.OrdinalIgnoreCase) || entry.Hotkey is not { Key: not 0 } hk) continue;
            if (hk.Key == candidate.Key && hk.Modifiers == candidate.Modifiers)
                return ShortcutLabel(entry);
        }
        return null;
    }

    /// <summary>
    /// Turns an internal action id into something a user can recognize in a toast —
    /// "StreamButton:2" becomes the tile's label, "SaveReplay" the name on the hotkey page.
    /// </summary>
    public static string DescribeAction(AppSettings settings, string action)
    {
        if (action.StartsWith(StreamButtonPrefix, StringComparison.Ordinal)
            && int.TryParse(action.AsSpan(StreamButtonPrefix.Length), out int slot))
        {
            var btn = settings.Streaming.Buttons.Find(b => b.Slot == slot);
            if (btn != null)
                return L.T($"Streaming-Button \"{btn.Label}\"", $"streaming button \"{btn.Label}\"");
        }
        if (ShortcutHotkeys.TryParse(action, out var shortcutId))
        {
            var entry = settings.Shortcuts.Items.Find(e => string.Equals(e.Id, shortcutId, StringComparison.OrdinalIgnoreCase));
            if (entry != null)
                return ShortcutLabel(entry);
        }
        return HotkeyNames.Of(action) is { } name ? ActionLabel(name) : action;
    }

    private static string ActionLabel(string name) => L.T($"Clipper-Aktion \"{name}\"", $"clipper action \"{name}\"");

    /// <summary>A shortcut-bar entry as a message names it - with the name the user sees on the bar and in the editor (the standard browser localized).</summary>
    private static string ShortcutLabel(ShortcutEntry entry)
    {
        var name = ShortcutReconciler.DisplayNameOf(entry);
        return L.T($"Verknüpfung \"{name}\"", $"shortcut \"{name}\"");
    }

    /// <summary>
    /// Takes every binding off until the matching <see cref="Resume"/> (calls nest; UI thread). A hotkey recorder needs this: Windows
    /// hands a registered key-down to WM_HOTKEY, never to the recording window, and the action would fire as well.
    /// </summary>
    public void Suspend()
    {
        if (_suspended++ == 0) UnregisterAll();
    }

    /// <summary>Ends one <see cref="Suspend"/>; the last one registers everything again.</summary>
    public void Resume()
    {
        if (_suspended == 0 || --_suspended > 0) return;
        Register(settingsChanged: _changedWhileSuspended);
        _changedWhileSuspended = false;
    }

    /// <summary>Registers what the settings say now; call it after changing a hotkey.</summary>
    public void RegisterAll()
    {
        if (_suspended > 0) _changedWhileSuspended = true;   // takes effect at Resume
        else Register(settingsChanged: true);
    }

    private void Register(bool settingsChanged)
    {
        UnregisterAll();
        if (_hwndSource is null) return;
        var before = _conflicts;
        _conflicts = new List<HotkeyConflict>();

        foreach (var (action, binding) in _settings.Current.Hotkeys)
            RegisterOne(action, binding);

        // Stream-deck tile hotkeys ride the same mechanism: collision detection
        // (ERROR_HOTKEY_ALREADY_REGISTERED) and WM_HOTKEY routing come for free.
        foreach (var btn in _settings.Current.Streaming.Buttons)
        {
            if (btn.Hotkey is { Key: not 0 } hk)
                RegisterOne(StreamButtonPrefix + btn.Slot, hk);
        }

        // Shortcut-bar entries with a hotkey ("App:<id>"): same mechanism again. Unbound entries (the default) register nothing.
        foreach (var (action, binding) in ShortcutHotkeys.Bindings(_settings.Current))
            RegisterOne(action, binding);

        if (!HotkeyConflicts.IsNews(before, _conflicts, settingsChanged)) return;
        var conflicts = _conflicts;
        // Posted: the first registration runs before anyone could subscribe, and the conflicts at startup used to go unheard.
        _hwndSource.Dispatcher.BeginInvoke(() => HotkeyRegistrationFailed?.Invoke(this, conflicts));
    }

    /// <summary>
    /// Modifier flags passed to RegisterHotKey. Without MOD_NOREPEAT, Windows keeps firing
    /// WM_HOTKEY while the key is held (or stuck) — F9 would save a clip after clip.
    /// Added here only: the stored binding stays free of it (collision checks compare
    /// stored modifiers and the UI displays them).
    /// </summary>
    internal static uint RegistrationModifiers(HotkeyBinding binding)
        => (uint)(binding.Modifiers | HotkeyModifier.NoRepeat);

    private void RegisterOne(string action, HotkeyBinding binding)
    {
        if (binding.Key == 0 || _hwndSource is null) return;
        int id = _nextId++;
        bool ok = User32.RegisterHotKey(_hwndSource.Handle, id, RegistrationModifiers(binding), binding.Key);
        if (ok)
        {
            _idToAction[id] = action;
            _fallback?.Add(action, binding.Modifiers, binding.Key, Environment.TickCount);
            Logger.Info($"Hotkey registered: {action} = {DescribeBinding(binding)} (id 0x{id:X})");
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            Logger.Error($"Hotkey FAILED: {action} = {DescribeBinding(binding)} | Win32 error {err} ({(err == 1409 ? "ERROR_HOTKEY_ALREADY_REGISTERED" : "see Win32 docs")})");
            _conflicts.Add(new HotkeyConflict(action, binding.Modifiers, binding.Key));
        }
    }

    private void UnregisterAll()
    {
        if (_hwndSource is null) return;
        foreach (var id in _idToAction.Keys)
        {
            User32.UnregisterHotKey(_hwndSource.Handle, id);
        }
        _idToAction.Clear();
        _fallback?.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == User32.WM_HOTKEY)
        {
            uint key = (uint)(lParam.ToInt64() >> 16) & 0xFFFF;   // the high word is the virtual key
            bool alreadyRan = _fallback?.OnHotkey(key, User32.GetMessageTime()) == false;
            int id = wParam.ToInt32();
            if (_idToAction.TryGetValue(id, out var action))
            {
                handled = true;
                if (alreadyRan) return IntPtr.Zero;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    HotkeyPressed?.Invoke(this, action);
                });
            }
        }
        else if (msg == User32.WM_INPUT && _fallback is not null)
        {
            ReadKey(lParam, User32.GetMessageTime());   // not handled: DefWindowProc has to free the raw input
        }
        return IntPtr.Zero;
    }

    private void ReadKey(IntPtr rawInput, int time)
    {
        uint headerSize = (uint)Marshal.SizeOf<User32.RAWINPUTHEADER>();
        uint size = (uint)Marshal.SizeOf<User32.RAWINPUT>();
        uint copied = User32.GetRawInputData(rawInput, User32.RID_INPUT, out var input, ref size, headerSize);
        if (copied == uint.MaxValue || copied < headerSize || input.header.dwType != User32.RIM_TYPEKEYBOARD) return;

        var key = input.data.keyboard;
        if (!RawInputEvents.IsKeyboardEvent(key)) return;
        _fallback?.OnKey(key.VKey, key.MakeCode, extended: (key.Flags & User32.RI_KEY_E0) != 0, up: (key.Flags & User32.RI_KEY_BREAK) != 0, time);
    }

    private void OnFallbackHotkey(string action)
    {
        var program = ForegroundProgram();
        if (_fallbackPrograms.Add(program))
            Logger.Info($"Hotkey {action} came from raw keyboard input: Windows reported no hotkey while {program} was in front (a game that owns the keyboard exclusively switches them off). Logged once per program.");
        HotkeyPressed?.Invoke(this, action);
    }

    private static string ForegroundProgram()
    {
        try
        {
            User32.GetWindowThreadProcessId(User32.GetForegroundWindow(), out uint pid);
            if (pid == 0) return "(no window)";
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "(unknown program)";
        }
    }

    /// <summary>For the log only; what the user reads comes from <see cref="ViewModels.HotkeyEntryViewModel.Describe"/>.</summary>
    public static string DescribeBinding(HotkeyBinding b)
    {
        var mods = b.Modifiers == HotkeyModifier.None ? "" : (b.Modifiers + "+");
        var vk = b.Key;
        var keyName = vk switch
        {
            >= 0x70 and <= 0x7B => "F" + (vk - 0x6F),     // F1..F12
            >= 0x30 and <= 0x39 => ((char)vk).ToString(), // 0..9
            >= 0x41 and <= 0x5A => ((char)vk).ToString(), // A..Z
            _ => $"VK_0x{vk:X}"
        };
        return mods + keyName;
    }

    public void Dispose()
    {
        UnregisterAll();
        if (_fallback is not null)
        {
            RegisterKeyboard(User32.RIDEV_REMOVE, IntPtr.Zero);   // before the window goes, so nothing is addressed to a dead one
            _fallback.Dispose();
            _fallback = null;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource?.Dispose();
        _hwndSource = null;
    }
}
